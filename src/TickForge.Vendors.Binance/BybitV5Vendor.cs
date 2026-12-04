using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using TickForge.Core.Domain;
using TickForge.Core.Extensibility;

namespace TickForge.Vendors.Binance;

/// <summary>
/// Multiplexed Bybit V5 Public Linear Perpetual vendor with instruments-info precision sync,
/// 24h ticker/kline streams, connect/read watchdogs, and api.bytick.com failover.
/// </summary>
public sealed class BybitV5Vendor : IVendor
{
    private const int MaxFrameBytes = 1_048_576;
    private const int MaxHttpBytes = 4_194_304;
    private static readonly byte[] PingPayload = "{\"op\":\"ping\"}"u8.ToArray();

    private sealed class SubscribedEntry(SymbolInfo info)
    {
        public SymbolInfo Info { get; set; } = info;
    }

    private readonly HttpClient _http;
    private readonly IWebProxy? _proxy;
    private readonly ConcurrentDictionary<string, SubscribedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _wsControlLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private string _restBase = "https://api.bybit.com";
    private string _wsUriStr = "wss://stream.bybit.com/v5/public/linear";
    private ClientWebSocket? _activeWs;
    private Task? _wsLoopTask;
    private List<SymbolInfo>? _cachedSymbols;

    public BybitV5Vendor(string? proxyUrl = null)
    {
        _proxy = VendorUtils.ValidateProxy(proxyUrl, msg => Logger?.Invoke(msg));
        _http = VendorUtils.CreateHttpClient(_proxy, TimeSpan.FromSeconds(8), MaxHttpBytes);
    }

    public string Name => "Bybit V5 Linear (Public WS)";
    public Action<string>? Logger { get; set; }
    public Action<int, double, long, long, long>? Ticker24hCallback { get; set; }
    public Action<int, BarRecord>? KlineCallback { get; set; }
    public TimeSpan CurrentTimeframe { get; set; } = TimeSpan.FromMinutes(1);

    public async Task ConnectAsync(CancellationToken ct)
    {
        try
        {
            using var pCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pCts.CancelAfter(2500);
            await VendorUtils.ReadBoundedHttpAsync(_http, "https://api.bybit.com/v5/market/time", 4096, null, pCts.Token).ConfigureAwait(false);
            _restBase = "https://api.bybit.com";
            _wsUriStr = "wss://stream.bybit.com/v5/public/linear";
        }
        catch
        {
            _restBase = "https://api.bytick.com";
            _wsUriStr = "wss://stream.bytick.com/v5/public/linear";
        }
    }

    public async Task<IReadOnlyList<SymbolInfo>> ResolveSymbolsAsync(IReadOnlyList<string> tickers, CancellationToken ct)
    {
        var valid = tickers.Where(BinanceVendor.IsValidTicker).Select(t => t.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();
        if (valid.Count == 0) return [];

        try
        {
            var resolved = new List<SymbolInfo>(valid.Count);
            byte[] json = await VendorUtils.ReadBoundedHttpAsync(_http, $"{_restBase}/v5/market/instruments-info?category=linear&limit=1000", MaxHttpBytes, null, ct).ConfigureAwait(false);
            var all = ParseInstrumentsInfo(json);
            _cachedSymbols = all;

            var byName = all.ToDictionary(s => s.Ticker, StringComparer.Ordinal);
            for (int i = 0; i < valid.Count; i++)
            {
                if (byName.TryGetValue(valid[i], out var sym))
                {
                    var numbered = sym.WithId(i + 1);
                    resolved.Add(numbered);
                    if (_entries.TryGetValue(valid[i], out var entry))
                        entry.Info = numbered;
                }
            }

            _ = FetchInitialTickersAsync(resolved, ct);
            return resolved;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.Invoke($"Bybit instruments-info note: {ex.Message}");
            return [];
        }
    }

    public async Task<IReadOnlyList<SymbolInfo>> SearchSymbolsAsync(string query, CancellationToken ct)
    {
        string q = (query ?? "").Trim().ToUpperInvariant();
        if (_cachedSymbols is null)
        {
            try
            {
                byte[] json = await VendorUtils.ReadBoundedHttpAsync(_http, $"{_restBase}/v5/market/instruments-info?category=linear&limit=1000", MaxHttpBytes, null, ct).ConfigureAwait(false);
                _cachedSymbols = ParseInstrumentsInfo(json);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger?.Invoke($"Bybit symbol search error: {ex.Message}");
                return [];
            }
        }

        return _cachedSymbols
            .Where(s => s.Ticker.Contains(q, StringComparison.Ordinal))
            .OrderByDescending(s => s.Ticker.StartsWith(q, StringComparison.Ordinal))
            .ThenBy(s => s.Ticker, StringComparer.Ordinal)
            .Take(40)
            .ToList();
    }

    private async Task FetchInitialTickersAsync(IReadOnlyList<SymbolInfo> symbols, CancellationToken ct)
    {
        if (symbols.Count == 0 || Ticker24hCallback is null) return;
        try
        {
            byte[] json = await VendorUtils.ReadBoundedHttpAsync(_http, $"{_restBase}/v5/market/tickers?category=linear", MaxHttpBytes, null, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            if (!doc.RootElement.TryGetProperty("result", out var res) || !res.TryGetProperty("list", out var list)) return;

            var byName = symbols.ToDictionary(s => s.Ticker, StringComparer.Ordinal);
            foreach (var item in list.EnumerateArray())
            {
                string? sym = item.TryGetProperty("symbol", out var sp) ? sp.GetString() : null;
                if (sym is null || !byName.TryGetValue(sym, out var info)) continue;

                double pcnt = item.TryGetProperty("price24hPcnt", out var pc) &&
                              double.TryParse(pc.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pv) ? pv * 100.0 : 0;
                long hi = item.TryGetProperty("highPrice24h", out var hp) && FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(hp.GetString() ?? "0"), info, out long ht) ? ht : 0;
                long lo = item.TryGetProperty("lowPrice24h", out var lp) && FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(lp.GetString() ?? "0"), info, out long lt) ? lt : 0;
                long vol = item.TryGetProperty("volume24h", out var vp) && FixedPointParser.TryParseSizeLots(Encoding.UTF8.GetBytes(vp.GetString() ?? "0"), info, out long vl) ? vl : 0;

                Ticker24hCallback(info.SymbolId, pcnt, vol, hi, lo);
            }
        }
        catch { }
    }

    public async Task<BarRecord[]> LoadHistoryAsync(SymbolInfo symbol, TimeSpan timeframe, int limit, CancellationToken ct)
    {
        if (!BinanceVendor.IsValidTicker(symbol.Ticker))
            throw new ArgumentException($"Invalid ticker '{symbol.Ticker}'.", nameof(symbol));

        string interval = ToBybitInterval(timeframe);
        string url = $"{_restBase}/v5/market/kline?category=linear&symbol={symbol.Ticker}&interval={interval}&limit={Math.Clamp(limit, 10, 1000)}";
        byte[] json = await VendorUtils.ReadBoundedHttpAsync(_http, url, MaxHttpBytes, null, ct).ConfigureAwait(false);
        return ParseKlinesJson(json, symbol);
    }

    public async Task SubscribeSymbolAsync(SymbolInfo symbol, ChannelWriter<TickEvent> writer, CancellationToken ct)
    {
        if (!BinanceVendor.IsValidTicker(symbol.Ticker))
            throw new ArgumentException($"Invalid ticker '{symbol.Ticker}'.", nameof(symbol));

        string ticker = symbol.Ticker.ToUpperInvariant();
        bool isNew = !_entries.ContainsKey(ticker);
        _entries[ticker] = new SubscribedEntry(symbol);

        await _wsControlLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_wsLoopTask is null || _wsLoopTask.IsCompleted)
            {
                var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
                _wsLoopTask = RunWebSocketLoopAsync(writer, linked.Token, linked);
            }
            else if (isNew && _activeWs is { State: WebSocketState.Open } ws)
            {
                string iv = ToBybitInterval(CurrentTimeframe);
                await VendorUtils.SendTextAsync(ws, BuildSubscribePayload([ticker], iv), ct).ConfigureAwait(false);
                Logger?.Invoke($"Bybit V5 WS added {ticker}");
            }
        }
        finally
        {
            _wsControlLock.Release();
        }
    }

    private static string ToBybitInterval(TimeSpan tf) => tf.TotalMinutes switch
    {
        <= 1 => "1",
        <= 5 => "5",
        <= 15 => "15",
        <= 60 => "60",
        <= 240 => "240",
        _ => "1"
    };

    private static string BuildSubscribePayload(IEnumerable<string> tickers, string interval)
    {
        var args = new List<string>();
        foreach (string t in tickers)
        {
            args.Add($"\"publicTrade.{t}\"");
            args.Add($"\"orderbook.50.{t}\"");
            args.Add($"\"tickers.{t}\"");
            args.Add($"\"kline.{interval}.{t}\"");
        }
        return $"{{\"op\":\"subscribe\",\"args\":[{string.Join(',', args)}]}}";
    }

    private async Task RunWebSocketLoopAsync(ChannelWriter<TickEvent> writer, CancellationToken ct, CancellationTokenSource ownedCts)
    {
        int attempt = 0;
        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                string[] tickers = _entries.Keys.ToArray();
                if (tickers.Length == 0)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    continue;
                }

                var uri = new Uri(_wsUriStr);
                using var ws = new ClientWebSocket();
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);

                try
                {
                    Logger?.Invoke($"Bybit V5 WS connecting ({tickers.Length} symbols) -> {uri.Host}...");
                    await VendorUtils.ConnectWithTimeoutAsync(ws, uri, TimeSpan.FromSeconds(6), _proxy, ct).ConfigureAwait(false);
                    await VendorUtils.SendTextAsync(ws, BuildSubscribePayload(tickers, ToBybitInterval(CurrentTimeframe)), ct).ConfigureAwait(false);
                    _activeWs = ws;
                    attempt = 0;
                    Logger?.Invoke($"Bybit V5 WS streaming ({string.Join(", ", tickers)})");

                    using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    Task pingTask = Task.Run(async () =>
                    {
                        try
                        {
                            while (!pingCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                            {
                                await Task.Delay(20_000, pingCts.Token).ConfigureAwait(false);
                                if (ws.State == WebSocketState.Open && !pingCts.IsCancellationRequested)
                                    await ws.SendAsync(PingPayload, WebSocketMessageType.Text, true, pingCts.Token).ConfigureAwait(false);
                            }
                        }
                        catch { }
                    }, CancellationToken.None);

                    try
                    {
                        int totalRead = 0;
                        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                        {
                            if (totalRead == buffer.Length)
                            {
                                if (buffer.Length >= MaxFrameBytes)
                                    throw new InvalidDataException($"Bybit WS frame exceeded {MaxFrameBytes} byte limit.");
                                int nextLen = Math.Min(MaxFrameBytes, buffer.Length * 2);
                                byte[] bigger = ArrayPool<byte>.Shared.Rent(nextLen);
                                Buffer.BlockCopy(buffer, 0, bigger, 0, totalRead);
                                ArrayPool<byte>.Shared.Return(buffer);
                                buffer = bigger;
                            }

                            var res = await VendorUtils.ReceiveWithWatchdogAsync(ws, buffer.AsMemory(totalRead), watchdogCts, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                            if (res.MessageType == WebSocketMessageType.Close)
                                break;

                            totalRead += res.Count;
                            if (!res.EndOfMessage)
                                continue;

                            RoutePublicFrame(buffer.AsSpan(0, totalRead), writer);
                            totalRead = 0;
                        }
                    }
                    finally
                    {
                        pingCts.Cancel();
                        try { await pingTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _activeWs = null;
                    attempt++;
                    _wsUriStr = attempt % 2 == 1 ? "wss://stream.bytick.com/v5/public/linear" : "wss://stream.bybit.com/v5/public/linear";
                    int backoffMs = Math.Min(15_000, (800 << Math.Min(4, attempt - 1))) + Random.Shared.Next(0, 400);
                    Logger?.Invoke($"Bybit V5 WS error: {ex.Message}. Retry in {backoffMs}ms");
                    try { await Task.Delay(backoffMs, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                }
                finally
                {
                    _activeWs = null;
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
        finally
        {
            ownedCts.Dispose();
        }
    }

    private void RoutePublicFrame(ReadOnlySpan<byte> utf8Json, ChannelWriter<TickEvent> writer)
    {
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        string? topic = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("topic"u8) && reader.Read())
            {
                topic = reader.GetString();
                break;
            }
        }
        if (string.IsNullOrEmpty(topic)) return;

        int lastDot = topic.LastIndexOf('.');
        if (lastDot < 0 || lastDot + 1 >= topic.Length) return;
        string ticker = topic[(lastDot + 1)..];
        if (!_entries.TryGetValue(ticker, out var entry)) return;

        if (topic.StartsWith("publicTrade.", StringComparison.Ordinal) || topic.StartsWith("orderbook.", StringComparison.Ordinal))
            ParsePublicFrame(utf8Json, entry.Info, writer);
        else if (topic.StartsWith("tickers.", StringComparison.Ordinal) && Ticker24hCallback is not null)
            ParseWsTicker(utf8Json, entry.Info, Ticker24hCallback);
        else if (topic.StartsWith("kline.", StringComparison.Ordinal) && KlineCallback is not null)
            ParseWsKline(utf8Json, entry.Info, KlineCallback);
    }

    public static int ParsePublicFrame(ReadOnlySpan<byte> utf8Json, SymbolInfo symbol, ChannelWriter<TickEvent> writer)
    {
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        int emitted = 0;
        bool isTrade = false, isBook = false, isSnapshot = false;
        long tsMs = 0;

        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;

            if (reader.ValueTextEquals("topic"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    ReadOnlySpan<byte> t = reader.ValueSpan;
                    isTrade = t.StartsWith("publicTrade."u8);
                    isBook = t.StartsWith("orderbook."u8);
                }
            }
            else if (reader.ValueTextEquals("type"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                    isSnapshot = reader.ValueSpan.SequenceEqual("snapshot"u8);
            }
            else if (reader.ValueTextEquals("ts"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.Number)
                    tsMs = reader.GetInt64();
            }
            else if (reader.ValueTextEquals("data"u8) && reader.Read())
            {
                if (isTrade && reader.TokenType == JsonTokenType.StartArray)
                {
                    emitted += ParseTradesArray(ref reader, symbol, writer);
                }
                else if (isBook && reader.TokenType == JsonTokenType.StartObject)
                {
                    if (isSnapshot)
                    {
                        writer.TryWrite(new TickEvent(tsMs * 1_000_000L, 0, 0, symbol.SymbolId, TickKind.ResetBook, Side.None));
                        emitted++;
                    }
                    emitted += ParseOrderBookObject(ref reader, symbol, tsMs * 1_000_000L, writer);
                    writer.TryWrite(new TickEvent(tsMs * 1_000_000L, 0, 0, symbol.SymbolId, TickKind.BatchEnd, Side.None));
                }
            }
        }

        return emitted;
    }

    private static void ParseWsTicker(ReadOnlySpan<byte> utf8Json, SymbolInfo sym, Action<int, double, long, long, long> cb)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            if (!doc.RootElement.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object) return;
            if (!d.TryGetProperty("price24hPcnt", out var pc)) return;
            double pcnt = double.TryParse(pc.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double pv) ? pv * 100.0 : 0;
            long hi = d.TryGetProperty("highPrice24h", out var hp) && FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(hp.GetString() ?? "0"), sym, out long ht) ? ht : 0;
            long lo = d.TryGetProperty("lowPrice24h", out var lp) && FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(lp.GetString() ?? "0"), sym, out long lt) ? lt : 0;
            long vol = d.TryGetProperty("volume24h", out var vp) && FixedPointParser.TryParseSizeLots(Encoding.UTF8.GetBytes(vp.GetString() ?? "0"), sym, out long vl) ? vl : 0;
            cb(sym.SymbolId, pcnt, vol, hi, lo);
        }
        catch { }
    }

    private static void ParseWsKline(ReadOnlySpan<byte> utf8Json, SymbolInfo sym, Action<int, BarRecord> cb)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray(), new JsonDocumentOptions { MaxDepth = 16 });
            if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var k in arr.EnumerateArray())
            {
                long startMs = k.TryGetProperty("start", out var sp) ? sp.GetInt64() : 0;
                if (startMs <= 0) continue;
                FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(k.GetProperty("open").GetString() ?? "0"), sym, out long o);
                FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(k.GetProperty("high").GetString() ?? "0"), sym, out long h);
                FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(k.GetProperty("low").GetString() ?? "0"), sym, out long l);
                FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(k.GetProperty("close").GetString() ?? "0"), sym, out long c);
                FixedPointParser.TryParseSizeLots(Encoding.UTF8.GetBytes(k.GetProperty("volume").GetString() ?? "0"), sym, out long v);
                if (c > 0)
                    cb(sym.SymbolId, new BarRecord { OpenTimeNs = startMs * 1_000_000L, OpenTicks = o, HighTicks = h, LowTicks = l, CloseTicks = c, VolumeLots = v, DeltaLots = c >= o ? v / 5 : -(v / 5) });
            }
        }
        catch { }
    }

    private static int ParseTradesArray(ref Utf8JsonReader reader, SymbolInfo symbol, ChannelWriter<TickEvent> writer)
    {
        int count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject) continue;
            long tMs = 0, p = 0, v = 0;
            Side side = Side.None;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.ValueTextEquals("T"u8) && reader.Read()) tMs = reader.GetInt64();
                else if (reader.ValueTextEquals("p"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out p);
                else if (reader.ValueTextEquals("v"u8) && reader.Read()) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out v);
                else if (reader.ValueTextEquals("S"u8) && reader.Read()) side = reader.ValueSpan.SequenceEqual("Buy"u8) ? Side.Buy : Side.Sell;
                else { reader.Read(); if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip(); }
            }

            if (p > 0 && v > 0)
            {
                writer.TryWrite(new TickEvent(tMs * 1_000_000L, p, v, symbol.SymbolId, TickKind.Trade, side));
                count++;
            }
        }
        return count;
    }

    private static int ParseOrderBookObject(ref Utf8JsonReader reader, SymbolInfo symbol, long tsNs, ChannelWriter<TickEvent> writer)
    {
        int count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            if (reader.ValueTextEquals("b"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                count += EmitSide(ref reader, symbol, tsNs, TickKind.BidDepth, writer);
            else if (reader.ValueTextEquals("a"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                count += EmitSide(ref reader, symbol, tsNs, TickKind.AskDepth, writer);
            else { reader.Read(); if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip(); }
        }
        return count;
    }

    private static int EmitSide(ref Utf8JsonReader reader, SymbolInfo symbol, long tsNs, TickKind kind, ChannelWriter<TickEvent> writer)
    {
        int count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartArray) continue;
            long p = 0, q = 0;
            if (reader.Read() && reader.TokenType == JsonTokenType.String) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out p);
            if (reader.Read() && reader.TokenType == JsonTokenType.String) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out q);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) { }

            if (p > 0)
            {
                writer.TryWrite(new TickEvent(tsNs, p, q, symbol.SymbolId, kind, Side.None));
                count++;
            }
        }
        return count;
    }

    public static BarRecord[] ParseKlinesJson(ReadOnlySpan<byte> utf8Json, SymbolInfo symbol)
    {
        var list = new List<BarRecord>(512);
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("list"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartArray) continue;
                        long startMs = 0, o = 0, h = 0, l = 0, c = 0, v = 0;
                        if (reader.Read() && FixedPointParser.TryParseFixed(reader.ValueSpan, 0, out long ms)) startMs = ms;
                        if (reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out o);
                        if (reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out h);
                        if (reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out l);
                        if (reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out c);
                        if (reader.Read()) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out v);
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) { }

                        if (startMs > 0 && o > 0 && c > 0)
                        {
                            list.Add(new BarRecord
                            {
                                OpenTimeNs = startMs * 1_000_000L,
                                OpenTicks = o,
                                HighTicks = h,
                                LowTicks = l,
                                CloseTicks = c,
                                VolumeLots = v,
                                DeltaLots = c >= o ? v / 5 : -(v / 5)
                            });
                        }
                    }
                }
            }
        }

        list.Sort(static (a, b) => a.OpenTimeNs.CompareTo(b.OpenTimeNs));
        return list.ToArray();
    }

    private static List<SymbolInfo> ParseInstrumentsInfo(byte[] utf8Json)
    {
        var list = new List<SymbolInfo>();
        using var doc = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 16 });
        if (!doc.RootElement.TryGetProperty("result", out var res) || !res.TryGetProperty("list", out var arr))
            return list;

        int id = 100;
        foreach (var item in arr.EnumerateArray())
        {
            string? sym = item.TryGetProperty("symbol", out var sp) ? sp.GetString() : null;
            if (string.IsNullOrEmpty(sym) || !BinanceVendor.IsValidTicker(sym)) continue;
            if (item.TryGetProperty("status", out var st) && !string.Equals(st.GetString(), "Trading", StringComparison.Ordinal))
                continue;

            string tickStr = "0.01", stepStr = "0.01";
            if (item.TryGetProperty("priceFilter", out var pf) && pf.TryGetProperty("tickSize", out var ts))
                tickStr = ts.GetString() ?? tickStr;
            if (item.TryGetProperty("lotSizeFilter", out var lf) && lf.TryGetProperty("qtyStep", out var qs))
                stepStr = qs.GetString() ?? stepStr;

            var (tick, step, pDec, sDec) = VendorUtils.ParsePrecision(tickStr, stepStr);
            list.Add(new SymbolInfo(id++, sym, tick, step, pDec, sDec));
        }
        return list;
    }

    public async ValueTask DisposeAsync()
    {
        _disposeCts.Cancel();
        if (_wsLoopTask is not null)
        {
            try { await _wsLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }
        _wsControlLock.Dispose();
        _disposeCts.Dispose();
        _http.Dispose();
    }
}
