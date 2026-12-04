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
/// Manages Binance REST depth snapshot + WebSocket diff sequence alignment (lastUpdateId / U / u / pu).
/// Supports both Spot (no pu, U <= lastUpdateId + 1 <= u) and USDT-M Futures (pu continuity).
/// </summary>
public sealed class BinanceDepthSynchronizer
{
    public readonly record struct DepthLevel(long PriceTicks, long SizeLots, bool IsBid);
    public sealed record DepthDiff(long FirstU, long LastU, long PrevU, long TimestampNs, List<DepthLevel> Levels);

    private readonly List<DepthDiff> _pending = new();
    private long _snapshotLastUpdateId;
    private long _prevU;

    public bool IsSynced { get; private set; }

    public void Reset()
    {
        _pending.Clear();
        _snapshotLastUpdateId = 0;
        _prevU = 0;
        IsSynced = false;
    }

    public static bool ParseSnapshotJson(ReadOnlySpan<byte> utf8Json, SymbolInfo symbol, out long lastUpdateId, List<TickEvent> outTicks)
    {
        lastUpdateId = 0;
        outTicks.Clear();
        long nowNs = UnixClock.NowNs();
        outTicks.Add(new TickEvent(nowNs, 0, 0, symbol.SymbolId, TickKind.ResetBook, Side.None));

        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            if (reader.ValueTextEquals("lastUpdateId"u8) && reader.Read())
                lastUpdateId = reader.GetInt64();
            else if (reader.ValueTextEquals("bids"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                ReadLevels(ref reader, symbol, nowNs, isBid: true, outTicks);
            else if (reader.ValueTextEquals("asks"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                ReadLevels(ref reader, symbol, nowNs, isBid: false, outTicks);
        }

        return lastUpdateId > 0;
    }

    public void ApplySnapshot(long lastUpdateId, List<TickEvent> output)
    {
        _snapshotLastUpdateId = lastUpdateId;
        _prevU = 0;
        IsSynced = true;

        for (int i = 0; i < _pending.Count; i++)
        {
            var d = _pending[i];
            if (d.LastU < _snapshotLastUpdateId)
                continue;
            if (_prevU == 0 && d.PrevU == 0 && d.LastU == _snapshotLastUpdateId)
                continue;

            EmitLevels(d, output);
            _prevU = d.LastU;
        }
        _pending.Clear();
    }

    public bool TryProcessDiff(DepthDiff diff, int symbolId, List<TickEvent> output, out bool needsResync)
    {
        needsResync = false;
        if (!IsSynced)
        {
            if (_pending.Count >= 256)
                _pending.RemoveAt(0);
            _pending.Add(diff);
            return false;
        }

        if (diff.LastU < _snapshotLastUpdateId)
            return false;

        if (_prevU > 0)
        {
            if (diff.PrevU > 0 && diff.PrevU != _prevU)
            {
                needsResync = true;
                Reset();
                return false;
            }
            if (diff.PrevU == 0 && diff.FirstU > _prevU + 1)
            {
                needsResync = true;
                Reset();
                return false;
            }
        }
        else if (diff.PrevU == 0 && diff.LastU <= _snapshotLastUpdateId)
        {
            return false;
        }

        EmitLevels(diff, output);
        _prevU = diff.LastU;
        return true;
    }

    private static void EmitLevels(DepthDiff diff, List<TickEvent> output)
    {
        for (int i = 0; i < diff.Levels.Count; i++)
        {
            var l = diff.Levels[i];
            output.Add(new TickEvent(diff.TimestampNs, l.PriceTicks, l.SizeLots, 0, l.IsBid ? TickKind.BidDepth : TickKind.AskDepth, Side.None));
        }
    }

    private static void ReadLevels(ref Utf8JsonReader reader, SymbolInfo symbol, long tsNs, bool isBid, List<TickEvent> outTicks)
    {
        TickKind kind = isBid ? TickKind.BidDepth : TickKind.AskDepth;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartArray) continue;
            long p = 0, q = 0;
            if (reader.Read() && reader.TokenType == JsonTokenType.String)
                FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out p);
            if (reader.Read() && reader.TokenType == JsonTokenType.String)
                FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out q);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) { }

            if (p > 0)
                outTicks.Add(new TickEvent(tsNs, p, q, symbol.SymbolId, kind, Side.None));
        }
    }
}

/// <summary>
/// Quantower-grade multiplexed Binance vendor with automatic Spot Vision / Futures endpoint health selection,
/// rate-limit backoff (x-mbx-used-weight-1m), connect/read watchdogs, dynamic SUBSCRIBE, @depth20 fallback, and @bookTicker/@kline/@miniTicker.
/// </summary>
public sealed class BinanceVendor : IVendor
{
    private sealed record EndpointProfile(
        string Key,
        string Label,
        string RestBase,
        string WsBase,
        string PingPath,
        string KlinesPath,
        string DepthPath,
        string ExchangeInfoPath,
        string Ticker24hPath,
        bool IsSpot);

    private sealed class SubscribedEntry(SymbolInfo info)
    {
        public SymbolInfo Info { get; set; } = info;
        public byte[] LowerPrefix { get; set; } = Encoding.ASCII.GetBytes(info.Ticker.ToLowerInvariant());
        public BinanceDepthSynchronizer Sync { get; } = new();
        public Task<byte[]?>? SnapshotTask { get; set; }
        public long LastSnapshotAttemptMs { get; set; }
        public long LastDepth20AppliedMs { get; set; }
    }

    private const int MaxFrameBytes = 1_048_576;
    private const int MaxHttpBytes = 12_582_912;

    private static readonly EndpointProfile SpotVision = new(
        "spot_vision", "Spot Vision", "https://data-api.binance.vision", "wss://data-stream.binance.vision:443/stream",
        "/api/v3/ping", "/api/v3/klines", "/api/v3/depth", "/api/v3/exchangeInfo", "/api/v3/ticker/24hr", true);

    private static readonly EndpointProfile SpotPrimary = new(
        "spot_com", "Spot", "https://api1.binance.com", "wss://stream.binance.com:443/stream",
        "/api/v3/ping", "/api/v3/klines", "/api/v3/depth", "/api/v3/exchangeInfo", "/api/v3/ticker/24hr", true);

    private static readonly EndpointProfile Futures = new(
        "futures", "USDT-M Futures", "https://fapi.binance.com", "wss://fstream.binance.com:443/stream",
        "/fapi/v1/ping", "/fapi/v1/klines", "/fapi/v1/depth", "/fapi/v1/exchangeInfo", "/fapi/v1/ticker/24hr", false);

    private static EndpointProfile? s_lastHealthyProfile;

    private readonly HttpClient _http;
    private readonly IWebProxy? _proxy;
    private readonly bool _allowSpotFallback;
    private readonly ConcurrentDictionary<string, SubscribedEntry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wsControlLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly JsonReaderOptions _jsonOpts = new() { MaxDepth = 16 };

    private EndpointProfile _activeProfile = SpotVision;
    private ClientWebSocket? _activeWs;
    private ChannelWriter<TickEvent>? _writer;
    private Task? _wsLoopTask;
    private long _rateLimitedUntilMs;
    private int _subMsgId = 1;
    private List<SymbolInfo>? _cachedExchangeSymbols;

    public BinanceVendor(string? proxyUrl = null, bool allowSpotFallback = true)
    {
        _allowSpotFallback = allowSpotFallback;
        _proxy = VendorUtils.ValidateProxy(proxyUrl, msg => Logger?.Invoke(msg));
        _http = VendorUtils.CreateHttpClient(_proxy, TimeSpan.FromSeconds(8), MaxHttpBytes);
        if (s_lastHealthyProfile is not null && (allowSpotFallback || !s_lastHealthyProfile.IsSpot))
            _activeProfile = s_lastHealthyProfile;
    }

    public string Name => $"Binance ({_activeProfile.Label} WS)";
    public Action<string>? Logger { get; set; }
    public Action<int, double, long, long, long>? Ticker24hCallback { get; set; }
    public Action<int, BarRecord>? KlineCallback { get; set; }
    public TimeSpan CurrentTimeframe { get; set; } = TimeSpan.FromMinutes(1);

    public static bool IsValidTicker(string ticker)
    {
        if (string.IsNullOrEmpty(ticker) || ticker.Length < 2 || ticker.Length > 20)
            return false;
        for (int i = 0; i < ticker.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(ticker[i]))
                return false;
        }
        return true;
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        if (s_lastHealthyProfile is not null && (_allowSpotFallback || !s_lastHealthyProfile.IsSpot))
        {
            _activeProfile = s_lastHealthyProfile;
            Logger?.Invoke($"Binance active route: {_activeProfile.Label} ({_activeProfile.RestBase})");
            return;
        }

        if (!_allowSpotFallback)
        {
            _activeProfile = Futures;
            return;
        }

        // Race Futures vs Spot Vision vs Spot Primary concurrently (~2.2s worst-case even when Futures is ISP-blocked)
        Task<bool> futuresOk = ProbeEndpointAsync(Futures, 2200, ct);
        Task<bool> visionOk = ProbeEndpointAsync(SpotVision, 3200, ct);
        Task<bool> spotComOk = ProbeEndpointAsync(SpotPrimary, 2200, ct);

        await Task.WhenAll(futuresOk, visionOk, spotComOk).ConfigureAwait(false);

        if (futuresOk.Result)
            _activeProfile = Futures;
        else if (visionOk.Result)
            _activeProfile = SpotVision;
        else if (spotComOk.Result)
            _activeProfile = SpotPrimary;
        else
            _activeProfile = SpotVision;

        s_lastHealthyProfile = _activeProfile;
        Logger?.Invoke($"Binance selected {_activeProfile.Label} route ({_activeProfile.WsBase})");
    }

    private async Task<bool> ProbeEndpointAsync(EndpointProfile profile, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var pCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            pCts.CancelAfter(timeoutMs);
            byte[] _ = await VendorUtils.ReadBoundedHttpAsync(_http, profile.RestBase + profile.PingPath, 4096, InspectRateHeaders, pCts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<SymbolInfo>> ResolveSymbolsAsync(IReadOnlyList<string> tickers, CancellationToken ct)
    {
        var valid = tickers.Where(IsValidTicker).Select(t => t.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();
        if (valid.Count == 0) return [];

        try
        {
            string url = _activeProfile.IsSpot
                ? $"{_activeProfile.RestBase}{_activeProfile.ExchangeInfoPath}?symbols={Uri.EscapeDataString("[" + string.Join(',', valid.Select(t => $"\"{t}\"")) + "]")}"
                : $"{_activeProfile.RestBase}{_activeProfile.ExchangeInfoPath}";

            byte[] json = await VendorUtils.ReadBoundedHttpAsync(_http, url, MaxHttpBytes, InspectRateHeaders, ct).ConfigureAwait(false);
            var parsed = ParseExchangeInfo(json, new HashSet<string>(valid, StringComparer.Ordinal), nextStartId: 1);

            // Preserve original order & assign deterministic IDs
            var result = new List<SymbolInfo>(valid.Count);
            for (int i = 0; i < valid.Count; i++)
            {
                var found = parsed.FirstOrDefault(s => s.Ticker.Equals(valid[i], StringComparison.Ordinal));
                if (found is not null)
                    result.Add(found.WithId(i + 1));
            }

            // Refresh any already-subscribed symbols in-place
            foreach (var sym in result)
            {
                if (_entries.TryGetValue(sym.Ticker.ToLowerInvariant(), out var entry))
                    entry.Info = sym;
            }

            // Fetch initial 24h ticker baseline concurrently so Watchlist starts populated
            _ = FetchInitial24hStatsAsync(result, ct);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.Invoke($"Binance exchangeInfo resolve note ({_activeProfile.Label}): {ex.Message}");
            return [];
        }
    }

    public async Task<IReadOnlyList<SymbolInfo>> SearchSymbolsAsync(string query, CancellationToken ct)
    {
        string q = (query ?? "").Trim().ToUpperInvariant();
        if (_cachedExchangeSymbols is null)
        {
            try
            {
                string url = $"{_activeProfile.RestBase}{_activeProfile.ExchangeInfoPath}";
                byte[] json = await VendorUtils.ReadBoundedHttpAsync(_http, url, MaxHttpBytes, InspectRateHeaders, ct).ConfigureAwait(false);
                _cachedExchangeSymbols = ParseExchangeInfo(json, filterSet: null, nextStartId: 100);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger?.Invoke($"Binance symbol search error: {ex.Message}");
                return [];
            }
        }

        return _cachedExchangeSymbols
            .Where(s => s.Ticker.Contains(q, StringComparison.Ordinal))
            .OrderByDescending(s => s.Ticker.StartsWith(q, StringComparison.Ordinal))
            .ThenByDescending(s => s.Ticker.EndsWith("USDT", StringComparison.Ordinal))
            .ThenBy(s => s.Ticker, StringComparer.Ordinal)
            .Take(40)
            .ToList();
    }

    private async Task FetchInitial24hStatsAsync(IReadOnlyList<SymbolInfo> symbols, CancellationToken ct)
    {
        if (symbols.Count == 0 || Ticker24hCallback is null) return;
        try
        {
            string url = _activeProfile.IsSpot
                ? $"{_activeProfile.RestBase}{_activeProfile.Ticker24hPath}?symbols={Uri.EscapeDataString("[" + string.Join(',', symbols.Select(s => $"\"{s.Ticker}\"")) + "]")}"
                : $"{_activeProfile.RestBase}{_activeProfile.Ticker24hPath}";
            byte[] json = await VendorUtils.ReadBoundedHttpAsync(_http, url, MaxHttpBytes, InspectRateHeaders, ct).ConfigureAwait(false);
            ParseTicker24hJson(json, symbols, Ticker24hCallback);
        }
        catch { }
    }

    public async Task<BarRecord[]> LoadHistoryAsync(SymbolInfo symbol, TimeSpan timeframe, int limit, CancellationToken ct)
    {
        if (!IsValidTicker(symbol.Ticker))
            throw new ArgumentException($"Invalid Binance ticker '{symbol.Ticker}'.", nameof(symbol));

        string interval = VendorUtils.ToBinanceInterval(timeframe);
        int clampedLimit = Math.Clamp(limit, 10, 1000);
        string url = $"{_activeProfile.RestBase}{_activeProfile.KlinesPath}?symbol={symbol.Ticker}&interval={interval}&limit={clampedLimit}";

        try
        {
            byte[] json = await VendorUtils.ReadBoundedHttpAsync(_http, url, MaxHttpBytes, InspectRateHeaders, ct).ConfigureAwait(false);
            return ParseKlinesJson(json, symbol);
        }
        catch (Exception ex) when (_allowSpotFallback && _activeProfile != SpotVision && ex is not OperationCanceledException)
        {
            Logger?.Invoke($"Binance {_activeProfile.Label} klines failed ({ex.Message}); switching to Spot Vision...");
            _activeProfile = SpotVision;
            s_lastHealthyProfile = SpotVision;
            string fallbackUrl = $"{SpotVision.RestBase}{SpotVision.KlinesPath}?symbol={symbol.Ticker}&interval={interval}&limit={clampedLimit}";
            byte[] json = await VendorUtils.ReadBoundedHttpAsync(_http, fallbackUrl, MaxHttpBytes, InspectRateHeaders, ct).ConfigureAwait(false);
            return ParseKlinesJson(json, symbol);
        }
    }

    public async Task SubscribeSymbolAsync(SymbolInfo symbol, ChannelWriter<TickEvent> writer, CancellationToken ct)
    {
        if (!IsValidTicker(symbol.Ticker))
            throw new ArgumentException($"Invalid Binance ticker '{symbol.Ticker}'.", nameof(symbol));

        _writer = writer;
        string lower = symbol.Ticker.ToLowerInvariant();
        bool isNew = !_entries.ContainsKey(lower);
        _entries[lower] = new SubscribedEntry(symbol);

        await _wsControlLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_wsLoopTask is null || _wsLoopTask.IsCompleted)
            {
                var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
                _wsLoopTask = RunMultiplexedWebSocketLoopAsync(writer, linked.Token, linked);
            }
            else if (isNew && _activeWs is { State: WebSocketState.Open } ws)
            {
                string interval = VendorUtils.ToBinanceInterval(CurrentTimeframe);
                int id = Interlocked.Increment(ref _subMsgId);
                string subJson =
                    $"{{\"method\":\"SUBSCRIBE\",\"params\":[\"{lower}@aggTrade\",\"{lower}@depth@100ms\",\"{lower}@depth20@100ms\",\"{lower}@bookTicker\",\"{lower}@kline_{interval}\",\"{lower}@miniTicker\"],\"id\":{id}}}";
                await VendorUtils.SendTextAsync(ws, subJson, ct).ConfigureAwait(false);
                Logger?.Invoke($"Binance multiplexed stream added {symbol.Ticker}");
            }
        }
        finally
        {
            _wsControlLock.Release();
        }
    }

    public async Task UpdateTimeframeStreamsAsync(TimeSpan prevTf, TimeSpan nextTf, CancellationToken ct)
    {
        CurrentTimeframe = nextTf;
        if (_activeWs is not { State: WebSocketState.Open } ws) return;

        string oldIv = VendorUtils.ToBinanceInterval(prevTf);
        string newIv = VendorUtils.ToBinanceInterval(nextTf);
        if (oldIv == newIv) return;

        var tickers = _entries.Keys.ToArray();
        if (tickers.Length == 0) return;

        await _wsControlLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State != WebSocketState.Open) return;
            string unsub = string.Join(',', tickers.Select(t => $"\"{t}@kline_{oldIv}\""));
            string sub = string.Join(',', tickers.Select(t => $"\"{t}@kline_{newIv}\""));
            await VendorUtils.SendTextAsync(ws, $"{{\"method\":\"UNSUBSCRIBE\",\"params\":[{unsub}],\"id\":{Interlocked.Increment(ref _subMsgId)}}}", ct).ConfigureAwait(false);
            await VendorUtils.SendTextAsync(ws, $"{{\"method\":\"SUBSCRIBE\",\"params\":[{sub}],\"id\":{Interlocked.Increment(ref _subMsgId)}}}", ct).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            _wsControlLock.Release();
        }
    }

    private async Task RunMultiplexedWebSocketLoopAsync(
        ChannelWriter<TickEvent> writer,
        CancellationToken ct,
        CancellationTokenSource ownedCts)
    {
        int attempt = 0;
        var tickScratch = new List<TickEvent>(256);
        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                string[] activeKeys = _entries.Keys.ToArray();
                if (activeKeys.Length == 0)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    continue;
                }

                string interval = VendorUtils.ToBinanceInterval(CurrentTimeframe);
                var streamNames = new List<string>(activeKeys.Length * 6);
                foreach (string lower in activeKeys)
                {
                    streamNames.Add($"{lower}@aggTrade");
                    streamNames.Add($"{lower}@depth@100ms");
                    streamNames.Add($"{lower}@depth20@100ms");
                    streamNames.Add($"{lower}@bookTicker");
                    streamNames.Add($"{lower}@kline_{interval}");
                    streamNames.Add($"{lower}@miniTicker");
                }

                Uri activeUri = new($"{_activeProfile.WsBase}?streams={string.Join('/', streamNames)}");
                using var ws = new ClientWebSocket();
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);

                foreach (var e in _entries.Values)
                {
                    e.Sync.Reset();
                    e.SnapshotTask = null;
                    e.LastSnapshotAttemptMs = 0;
                    e.LastDepth20AppliedMs = 0;
                }

                try
                {
                    Logger?.Invoke($"Binance WS connecting ({_activeProfile.Label}: {activeKeys.Length} symbols) -> {activeUri.Host}:443...");
                    await VendorUtils.ConnectWithTimeoutAsync(ws, activeUri, TimeSpan.FromSeconds(6), _proxy, ct).ConfigureAwait(false);
                    _activeWs = ws;
                    attempt = 0;
                    s_lastHealthyProfile = _activeProfile;
                    Logger?.Invoke($"Binance WS streaming ({_activeProfile.Label} @ {activeUri.Host})");

                    int totalRead = 0;
                    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                        // Trigger/collect deep L2 REST snapshots cleanly with rate-limit & cooldown protection
                        foreach (var entry in _entries.Values)
                        {
                            if (entry.Sync.IsSynced) continue;

                            if (entry.SnapshotTask is not null && entry.SnapshotTask.IsCompleted)
                            {
                                byte[]? snapBytes = await entry.SnapshotTask.ConfigureAwait(false);
                                entry.SnapshotTask = null;
                                if (snapBytes is not null && BinanceDepthSynchronizer.ParseSnapshotJson(snapBytes, entry.Info, out long lastId, tickScratch))
                                {
                                    for (int i = 0; i < tickScratch.Count; i++)
                                        await writer.WriteAsync(tickScratch[i], ct).ConfigureAwait(false);
                                    tickScratch.Clear();
                                    entry.Sync.ApplySnapshot(lastId, tickScratch);
                                    for (int i = 0; i < tickScratch.Count; i++)
                                    {
                                        var t = tickScratch[i];
                                        await writer.WriteAsync(t with { SymbolId = entry.Info.SymbolId }, ct).ConfigureAwait(false);
                                    }
                                    tickScratch.Clear();
                                    await writer.WriteAsync(new TickEvent(UnixClock.NowNs(), 0, 0, entry.Info.SymbolId, TickKind.BatchEnd, Side.None), ct).ConfigureAwait(false);
                                    Logger?.Invoke($"Binance {entry.Info.Ticker} deep L2 synced (lastUpdateId={lastId})");
                                }
                            }
                            else if (entry.SnapshotTask is null &&
                                     nowMs >= Volatile.Read(ref _rateLimitedUntilMs) &&
                                     nowMs - entry.LastSnapshotAttemptMs >= 2500)
                            {
                                entry.LastSnapshotAttemptMs = nowMs;
                                entry.SnapshotTask = FetchDepthSnapshotAsync(entry.Info.Ticker, ct);
                            }
                        }

                        if (totalRead == buffer.Length)
                        {
                            if (buffer.Length >= MaxFrameBytes)
                                throw new InvalidDataException($"Binance WS frame exceeded {MaxFrameBytes} byte limit.");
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

                        ProcessMultiplexedFrame(buffer.AsSpan(0, totalRead), tickScratch, writer);
                        totalRead = 0;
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
                    // Only rotate off Futures to Spot Vision on initial/repeated failures; never flip BACK to dead Futures!
                    if (_allowSpotFallback && _activeProfile == Futures && attempt >= 1)
                    {
                        _activeProfile = SpotVision;
                        s_lastHealthyProfile = SpotVision;
                    }
                    else if (_allowSpotFallback && _activeProfile == SpotPrimary && attempt >= 2)
                    {
                        _activeProfile = SpotVision;
                        s_lastHealthyProfile = SpotVision;
                    }

                    int backoffMs = Math.Min(15_000, (800 << Math.Min(4, attempt - 1))) + Random.Shared.Next(0, 400);
                    Logger?.Invoke($"Binance WS ({_activeProfile.Label}): {ex.Message}. Retry in {backoffMs}ms");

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

    private void ProcessMultiplexedFrame(ReadOnlySpan<byte> utf8Json, List<TickEvent> tickScratch, ChannelWriter<TickEvent> writer)
    {
        var reader = new Utf8JsonReader(utf8Json, _jsonOpts);
        SubscribedEntry? target = null;
        int kind = 0; // 1=aggTrade, 2=depthDiff, 3=depth20, 4=bookTicker, 5=kline, 6=miniTicker

        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            if (!reader.ValueTextEquals("stream"u8)) continue;
            if (!reader.Read() || reader.TokenType != JsonTokenType.String) break;

            ReadOnlySpan<byte> s = reader.ValueSpan;
            int at = s.IndexOf((byte)'@');
            if (at <= 0) return;
            ReadOnlySpan<byte> symSpan = s[..at];

            foreach (var entry in _entries.Values)
            {
                if (symSpan.SequenceEqual(entry.LowerPrefix))
                {
                    target = entry;
                    break;
                }
            }
            if (target is null) return;

            if (s.IndexOf("@aggTrade"u8) >= 0) kind = 1;
            else if (s.IndexOf("@depth20"u8) >= 0) kind = 3;
            else if (s.IndexOf("@depth"u8) >= 0) kind = 2;
            else if (s.IndexOf("@bookTicker"u8) >= 0) kind = 4;
            else if (s.IndexOf("@kline_"u8) >= 0) kind = 5;
            else if (s.IndexOf("@miniTicker"u8) >= 0) kind = 6;
            break;
        }

        if (target is null || kind == 0) return;

        SymbolInfo sym = target.Info;
        switch (kind)
        {
            case 1 or 2:
                tickScratch.Clear();
                ParseCombinedFrameWithSync(utf8Json, sym, target.Sync, tickScratch, out bool needsResync);
                for (int i = 0; i < tickScratch.Count; i++)
                {
                    var t = tickScratch[i];
                    writer.TryWrite(t.SymbolId == 0 ? t with { SymbolId = sym.SymbolId } : t);
                }
                if (kind == 2 && tickScratch.Count > 0)
                    writer.TryWrite(new TickEvent(UnixClock.NowNs(), 0, 0, sym.SymbolId, TickKind.BatchEnd, Side.None));

                if (needsResync)
                    Logger?.Invoke($"Binance {sym.Ticker} depth sequence gap; keeping @depth20 live & resyncing...");
                break;

            case 3:
                // Only use @depth20@100ms while REST 1000-level sync is pending/unsynced so we never blank DOM
                if (target.Sync.IsSynced) return;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (nowMs - target.LastDepth20AppliedMs < 150) return;
                target.LastDepth20AppliedMs = nowMs;

                tickScratch.Clear();
                if (BinanceDepthSynchronizer.ParseSnapshotJson(utf8Json, sym, out _, tickScratch) && tickScratch.Count > 1)
                {
                    for (int i = 0; i < tickScratch.Count; i++)
                        writer.TryWrite(tickScratch[i]);
                    writer.TryWrite(new TickEvent(UnixClock.NowNs(), 0, 0, sym.SymbolId, TickKind.BatchEnd, Side.None));
                }
                break;

            case 4:
                ParseBookTicker(utf8Json, sym, writer);
                break;

            case 5:
                if (KlineCallback is not null && TryParseWsKline(utf8Json, sym, out var bar))
                    KlineCallback(sym.SymbolId, bar);
                break;

            case 6:
                if (Ticker24hCallback is not null && TryParseMiniTicker(utf8Json, sym, out double chg, out long vol, out long hi, out long lo))
                    Ticker24hCallback(sym.SymbolId, chg, vol, hi, lo);
                break;
        }
    }

    private async Task<byte[]?> FetchDepthSnapshotAsync(string ticker, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < Volatile.Read(ref _rateLimitedUntilMs))
            return null;

        string url = $"{_activeProfile.RestBase}{_activeProfile.DepthPath}?symbol={ticker}&limit=1000";
        try
        {
            return await VendorUtils.ReadBoundedHttpAsync(_http, url, MaxHttpBytes, InspectRateHeaders, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.Invoke($"Binance REST depth snapshot note ({ticker}): {ex.Message}");
            return null;
        }
    }

    private void InspectRateHeaders(HttpResponseMessage resp)
    {
        if (resp.Headers.TryGetValues("x-mbx-used-weight-1m", out var vals) &&
            int.TryParse(vals.FirstOrDefault(), out int used) && used > 1800)
        {
            Volatile.Write(ref _rateLimitedUntilMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10_000);
            Logger?.Invoke($"Binance API weight high ({used}/1m); pausing snapshot polling 10s.");
        }

        if ((int)resp.StatusCode is 429 or 418)
        {
            int retrySec = resp.Headers.RetryAfter?.Delta is { } d ? (int)Math.Ceiling(d.TotalSeconds) : 30;
            Volatile.Write(ref _rateLimitedUntilMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + Math.Clamp(retrySec, 5, 120) * 1000L);
            Logger?.Invoke($"Binance rate-limited HTTP {(int)resp.StatusCode}; backing off {retrySec}s.");
        }
    }

    public static void ParseCombinedFrameWithSync(
        ReadOnlySpan<byte> utf8Json,
        SymbolInfo symbol,
        BinanceDepthSynchronizer sync,
        List<TickEvent> output,
        out bool needsResync)
    {
        needsResync = false;
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        bool isAggTrade = false;
        bool isDepth = false;

        long priceTicks = 0, sizeLots = 0, timestampMs = 0;
        bool isBuyerMaker = false;
        long firstU = 0, lastU = 0, prevU = 0;
        List<BinanceDepthSynchronizer.DepthLevel>? levels = null;

        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;

            if (reader.ValueTextEquals("stream"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    ReadOnlySpan<byte> s = reader.ValueSpan;
                    isAggTrade = s.IndexOf("@aggTrade"u8) >= 0;
                    isDepth = s.IndexOf("@depth"u8) >= 0;
                }
            }
            else if (isAggTrade)
            {
                if (reader.ValueTextEquals("p"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out priceTicks);
                else if (reader.ValueTextEquals("q"u8) && reader.Read()) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out sizeLots);
                else if (reader.ValueTextEquals("T"u8) && reader.Read()) timestampMs = reader.GetInt64();
                else if (reader.ValueTextEquals("m"u8) && reader.Read()) isBuyerMaker = reader.GetBoolean();
            }
            else if (isDepth)
            {
                if (reader.ValueTextEquals("E"u8) && reader.Read()) timestampMs = reader.GetInt64();
                else if (reader.ValueTextEquals("U"u8) && reader.Read()) firstU = reader.GetInt64();
                else if (reader.ValueTextEquals("u"u8) && reader.Read()) lastU = reader.GetInt64();
                else if (reader.ValueTextEquals("pu"u8) && reader.Read()) prevU = reader.GetInt64();
                else if (reader.ValueTextEquals("b"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                {
                    levels ??= new List<BinanceDepthSynchronizer.DepthLevel>(32);
                    CollectDepthLevels(ref reader, symbol, isBid: true, levels);
                }
                else if (reader.ValueTextEquals("a"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                {
                    levels ??= new List<BinanceDepthSynchronizer.DepthLevel>(32);
                    CollectDepthLevels(ref reader, symbol, isBid: false, levels);
                }
            }
        }

        if (isAggTrade && priceTicks > 0 && sizeLots > 0)
        {
            output.Add(new TickEvent(timestampMs * 1_000_000L, priceTicks, sizeLots, symbol.SymbolId, TickKind.Trade, isBuyerMaker ? Side.Sell : Side.Buy));
        }
        else if (isDepth && levels is not null && lastU > 0)
        {
            var diff = new BinanceDepthSynchronizer.DepthDiff(firstU, lastU, prevU, timestampMs * 1_000_000L, levels);
            sync.TryProcessDiff(diff, symbol.SymbolId, output, out needsResync);
        }
    }

    public static void ParseBookTicker(ReadOnlySpan<byte> utf8Json, SymbolInfo symbol, ChannelWriter<TickEvent> writer)
    {
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        long bPrice = 0, bQty = 0, aPrice = 0, aQty = 0;

        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            if (reader.ValueTextEquals("b"u8) && reader.Read() && reader.TokenType == JsonTokenType.String)
                FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out bPrice);
            else if (reader.ValueTextEquals("B"u8) && reader.Read() && reader.TokenType == JsonTokenType.String)
                FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out bQty);
            else if (reader.ValueTextEquals("a"u8) && reader.Read() && reader.TokenType == JsonTokenType.String)
                FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out aPrice);
            else if (reader.ValueTextEquals("A"u8) && reader.Read() && reader.TokenType == JsonTokenType.String)
                FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out aQty);
        }

        long ts = UnixClock.NowNs();
        if (bPrice > 0 && bQty > 0) writer.TryWrite(new TickEvent(ts, bPrice, bQty, symbol.SymbolId, TickKind.BidDepth, Side.None));
        if (aPrice > 0 && aQty > 0) writer.TryWrite(new TickEvent(ts, aPrice, aQty, symbol.SymbolId, TickKind.AskDepth, Side.None));
        if (bPrice > 0 || aPrice > 0) writer.TryWrite(new TickEvent(ts, 0, 0, symbol.SymbolId, TickKind.BatchEnd, Side.None));
    }

    private static bool TryParseWsKline(ReadOnlySpan<byte> utf8Json, SymbolInfo symbol, out BarRecord bar)
    {
        bar = default;
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        bool inK = false;
        long openMs = 0, o = 0, h = 0, l = 0, c = 0, v = 0, takerBuy = 0;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("k"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartObject)
            {
                inK = true;
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName) continue;
                    if (reader.ValueTextEquals("t"u8) && reader.Read()) openMs = reader.GetInt64();
                    else if (reader.ValueTextEquals("o"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out o);
                    else if (reader.ValueTextEquals("h"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out h);
                    else if (reader.ValueTextEquals("l"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out l);
                    else if (reader.ValueTextEquals("c"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out c);
                    else if (reader.ValueTextEquals("v"u8) && reader.Read()) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out v);
                    else if (reader.ValueTextEquals("V"u8) && reader.Read()) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out takerBuy);
                }
                break;
            }
        }

        if (!inK || openMs <= 0 || c <= 0) return false;
        bar = new BarRecord
        {
            OpenTimeNs = openMs * 1_000_000L,
            OpenTicks = o,
            HighTicks = h,
            LowTicks = l,
            CloseTicks = c,
            VolumeLots = v,
            DeltaLots = takerBuy > 0 ? (2 * takerBuy - v) : (c >= o ? v / 5 : -(v / 5))
        };
        return true;
    }

    private static bool TryParseMiniTicker(ReadOnlySpan<byte> utf8Json, SymbolInfo symbol, out double chgPct, out long volLots, out long highTicks, out long lowTicks)
    {
        chgPct = 0; volLots = 0; highTicks = 0; lowTicks = 0;
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        long cTicks = 0, oTicks = 0;

        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            if (reader.ValueTextEquals("c"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out cTicks);
            else if (reader.ValueTextEquals("o"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out oTicks);
            else if (reader.ValueTextEquals("h"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out highTicks);
            else if (reader.ValueTextEquals("l"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out lowTicks);
            else if (reader.ValueTextEquals("v"u8) && reader.Read()) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out volLots);
        }

        if (cTicks <= 0 || oTicks <= 0) return false;
        chgPct = (double)(cTicks - oTicks) / oTicks * 100.0;
        return true;
    }

    private static void CollectDepthLevels(
        ref Utf8JsonReader reader,
        SymbolInfo symbol,
        bool isBid,
        List<BinanceDepthSynchronizer.DepthLevel> dest)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartArray) continue;
            long p = 0, q = 0;
            if (reader.Read() && reader.TokenType == JsonTokenType.String)
                FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out p);
            if (reader.Read() && reader.TokenType == JsonTokenType.String)
                FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out q);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) { }

            if (p > 0)
                dest.Add(new BinanceDepthSynchronizer.DepthLevel(p, q, isBid));
        }
    }

    /// <summary>
    /// Zero-allocation stateless Utf8JsonReader parser for direct ChannelWriter emission (used by tests &amp; benchmarks).
    /// </summary>
    public static int ParseCombinedFrame(ReadOnlySpan<byte> utf8Json, SymbolInfo symbol, ChannelWriter<TickEvent> writer)
    {
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        int emitted = 0;
        bool isAggTrade = false;
        bool isDepth = false;
        long priceTicks = 0, sizeLots = 0, timestampMs = 0;
        bool isBuyerMaker = false;

        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;

            if (reader.ValueTextEquals("stream"u8))
            {
                if (reader.Read() && reader.TokenType == JsonTokenType.String)
                {
                    ReadOnlySpan<byte> s = reader.ValueSpan;
                    isAggTrade = s.IndexOf("@aggTrade"u8) >= 0;
                    isDepth = s.IndexOf("@depth"u8) >= 0;
                }
            }
            else if (isAggTrade)
            {
                if (reader.ValueTextEquals("p"u8) && reader.Read()) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out priceTicks);
                else if (reader.ValueTextEquals("q"u8) && reader.Read()) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out sizeLots);
                else if (reader.ValueTextEquals("T"u8) && reader.Read()) timestampMs = reader.GetInt64();
                else if (reader.ValueTextEquals("m"u8) && reader.Read()) isBuyerMaker = reader.GetBoolean();
            }
            else if (isDepth)
            {
                if (reader.ValueTextEquals("E"u8) && reader.Read()) timestampMs = reader.GetInt64();
                else if (reader.ValueTextEquals("b"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                    emitted += EmitDepthLevels(ref reader, symbol, timestampMs * 1_000_000L, isBid: true, writer);
                else if (reader.ValueTextEquals("a"u8) && reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                    emitted += EmitDepthLevels(ref reader, symbol, timestampMs * 1_000_000L, isBid: false, writer);
            }
        }

        if (isAggTrade && priceTicks > 0 && sizeLots > 0)
        {
            writer.TryWrite(new TickEvent(timestampMs * 1_000_000L, priceTicks, sizeLots, symbol.SymbolId, TickKind.Trade, isBuyerMaker ? Side.Sell : Side.Buy));
            emitted++;
        }

        return emitted;
    }

    private static int EmitDepthLevels(ref Utf8JsonReader reader, SymbolInfo symbol, long timestampNs, bool isBid, ChannelWriter<TickEvent> writer)
    {
        int count = 0;
        TickKind kind = isBid ? TickKind.BidDepth : TickKind.AskDepth;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartArray) continue;
            long p = 0, q = 0;
            if (reader.Read() && reader.TokenType == JsonTokenType.String) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out p);
            if (reader.Read() && reader.TokenType == JsonTokenType.String) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out q);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) { }

            if (p > 0)
            {
                writer.TryWrite(new TickEvent(timestampNs, p, q, symbol.SymbolId, kind, Side.None));
                count++;
            }
        }
        return count;
    }

    public static BarRecord[] ParseKlinesJson(ReadOnlySpan<byte> utf8Json, SymbolInfo symbol)
    {
        var list = new List<BarRecord>(512);
        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = 16 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            return [];

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartArray) continue;

            long openMs = 0, o = 0, h = 0, l = 0, c = 0, v = 0, takerBuy = 0;
            if (reader.Read() && reader.TokenType == JsonTokenType.Number) openMs = reader.GetInt64();
            if (reader.Read() && reader.TokenType == JsonTokenType.String) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out o);
            if (reader.Read() && reader.TokenType == JsonTokenType.String) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out h);
            if (reader.Read() && reader.TokenType == JsonTokenType.String) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out l);
            if (reader.Read() && reader.TokenType == JsonTokenType.String) FixedPointParser.TryParsePriceTicks(reader.ValueSpan, symbol, out c);
            if (reader.Read() && reader.TokenType == JsonTokenType.String) FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out v);
            // Index 6 (closeTime), 7 (quoteVol), 8 (trades), 9 (takerBuyBaseVol)
            bool has9 = reader.Read() && reader.Read() && reader.Read() && reader.Read();
            if (has9 && reader.TokenType == JsonTokenType.String)
                FixedPointParser.TryParseSizeLots(reader.ValueSpan, symbol, out takerBuy);

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) { }

            if (openMs > 0 && o > 0 && c > 0)
            {
                list.Add(new BarRecord
                {
                    OpenTimeNs = openMs * 1_000_000L,
                    OpenTicks = o,
                    HighTicks = h,
                    LowTicks = l,
                    CloseTicks = c,
                    VolumeLots = v,
                    DeltaLots = takerBuy > 0 ? (2 * takerBuy - v) : (c >= o ? v / 5 : -(v / 5))
                });
            }
        }

        return list.ToArray();
    }

    private static List<SymbolInfo> ParseExchangeInfo(byte[] utf8Json, HashSet<string>? filterSet, int nextStartId)
    {
        var results = new List<SymbolInfo>();
        using var doc = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 16 });
        if (!doc.RootElement.TryGetProperty("symbols", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return results;

        int id = nextStartId;
        foreach (var item in arr.EnumerateArray())
        {
            if (!item.TryGetProperty("symbol", out var sProp)) continue;
            string? ticker = sProp.GetString();
            if (string.IsNullOrEmpty(ticker) || !IsValidTicker(ticker)) continue;
            if (filterSet is not null && !filterSet.Contains(ticker)) continue;
            if (item.TryGetProperty("status", out var st) && !string.Equals(st.GetString(), "TRADING", StringComparison.Ordinal))
                continue;

            string tickStr = "0.01", stepStr = "0.001";
            if (item.TryGetProperty("filters", out var filters) && filters.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in filters.EnumerateArray())
                {
                    string? ft = f.TryGetProperty("filterType", out var ftp) ? ftp.GetString() : null;
                    if (ft == "PRICE_FILTER" && f.TryGetProperty("tickSize", out var ts))
                        tickStr = ts.GetString() ?? tickStr;
                    else if (ft == "LOT_SIZE" && f.TryGetProperty("stepSize", out var ss))
                        stepStr = ss.GetString() ?? stepStr;
                }
            }

            var (tick, step, pDec, sDec) = VendorUtils.ParsePrecision(tickStr, stepStr);
            results.Add(new SymbolInfo(id++, ticker, tick, step, pDec, sDec));
        }

        return results;
    }

    private static void ParseTicker24hJson(byte[] utf8Json, IReadOnlyList<SymbolInfo> symbols, Action<int, double, long, long, long> callback)
    {
        var map = symbols.ToDictionary(s => s.Ticker, StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 16 });
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            string? sym = item.TryGetProperty("symbol", out var sp) ? sp.GetString() : null;
            if (sym is null || !map.TryGetValue(sym, out var info)) continue;

            double chgPct = item.TryGetProperty("priceChangePercent", out var cp) &&
                            double.TryParse(cp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double cv) ? cv : 0;
            long high = item.TryGetProperty("highPrice", out var hp) && FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(hp.GetString() ?? "0"), info, out long ht) ? ht : 0;
            long low = item.TryGetProperty("lowPrice", out var lp) && FixedPointParser.TryParsePriceTicks(Encoding.UTF8.GetBytes(lp.GetString() ?? "0"), info, out long lt) ? lt : 0;
            long vol = item.TryGetProperty("volume", out var vp) && FixedPointParser.TryParseSizeLots(Encoding.UTF8.GetBytes(vp.GetString() ?? "0"), info, out long vl) ? vl : 0;

            callback(info.SymbolId, chgPct, vol, high, low);
        }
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
