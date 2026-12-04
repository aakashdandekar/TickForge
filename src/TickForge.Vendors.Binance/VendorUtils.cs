using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;

namespace TickForge.Vendors.Binance;

internal static class VendorUtils
{
    public static IWebProxy? ValidateProxy(string? proxyUrl, Action<string>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(proxyUrl))
            return null;

        if (!Uri.TryCreate(proxyUrl.Trim(), UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps &&
             !uri.Scheme.Equals("socks5", StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals("socks4", StringComparison.OrdinalIgnoreCase)))
        {
            logger?.Invoke($"Ignored invalid proxy URL scheme: '{proxyUrl}'. Expected http/https/socks5.");
            return null;
        }

        return new WebProxy(uri);
    }

    public static HttpClient CreateHttpClient(IWebProxy? proxy, TimeSpan timeout, int maxBufferBytes)
    {
        var handler = new HttpClientHandler
        {
            Proxy = proxy,
            UseProxy = proxy is not null,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        return new HttpClient(handler)
        {
            Timeout = timeout,
            MaxResponseContentBufferSize = maxBufferBytes
        };
    }

    public static async Task<byte[]> ReadBoundedHttpAsync(
        HttpClient http,
        string url,
        int maxBytes,
        Action<HttpResponseMessage>? inspectResponse,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "TickForge/1.0");
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        inspectResponse?.Invoke(resp);
        resp.EnsureSuccessStatusCode();

        if (resp.Content.Headers.ContentLength is long len && len > maxBytes)
            throw new InvalidDataException($"HTTP response exceeded {maxBytes} byte cap ({len} bytes).");

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream(resp.Content.Headers.ContentLength is long cl ? (int)Math.Min(maxBytes, cl) : 16384);
        byte[] chunk = new byte[16384];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"HTTP stream exceeded {maxBytes} byte cap.");
            ms.Write(chunk, 0, read);
        }
        return ms.ToArray();
    }

    public static async Task ConnectWithTimeoutAsync(
        ClientWebSocket ws,
        Uri uri,
        TimeSpan timeout,
        IWebProxy? proxy,
        CancellationToken ct)
    {
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
        if (proxy is not null)
            ws.Options.Proxy = proxy;

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(timeout);
        await ws.ConnectAsync(uri, connectCts.Token).ConfigureAwait(false);
    }

    public static async Task<ValueWebSocketReceiveResult> ReceiveWithWatchdogAsync(
        ClientWebSocket ws,
        Memory<byte> dest,
        CancellationTokenSource watchdogCts,
        TimeSpan timeout,
        CancellationToken outerCt)
    {
        watchdogCts.CancelAfter(timeout);
        try
        {
            return await ws.ReceiveAsync(dest, watchdogCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            throw new TimeoutException($"WebSocket silent stall detected ({timeout.TotalSeconds:0}s without frames).");
        }
        finally
        {
            watchdogCts.CancelAfter(Timeout.InfiniteTimeSpan);
        }
    }

    public static async Task SendTextAsync(ClientWebSocket ws, string json, CancellationToken ct)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(payload, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }

    public static int CountDecimals(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 2;
        ReadOnlySpan<char> s = raw.AsSpan().Trim();
        int dot = s.IndexOf('.');
        if (dot < 0) return 0;

        int end = s.Length - 1;
        while (end > dot && s[end] == '0')
            end--;

        return Math.Clamp(end - dot, 0, 9);
    }

    public static (double TickSize, double LotStep, int PriceDecimals, int SizeDecimals) ParsePrecision(string tickSizeStr, string stepSizeStr)
    {
        int pDec = CountDecimals(tickSizeStr);
        int sDec = CountDecimals(stepSizeStr);
        double tick = double.TryParse(tickSizeStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double tv) && tv > 0
            ? tv
            : Math.Pow(10, -pDec);
        double step = double.TryParse(stepSizeStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double sv) && sv > 0
            ? sv
            : Math.Pow(10, -sDec);
        return (tick, step, pDec, sDec);
    }

    public static string ToBinanceInterval(TimeSpan tf) => tf.TotalMinutes switch
    {
        <= 1 => "1m",
        <= 5 => "5m",
        <= 15 => "15m",
        <= 60 => "1h",
        <= 240 => "4h",
        _ => "1m"
    };
}
