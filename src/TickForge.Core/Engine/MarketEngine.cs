using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using TickForge.Core.Domain;
using TickForge.Core.Extensibility;
using TickForge.Core.Trading;

namespace TickForge.Core.Engine;

[Flags]
public enum DirtyFlags : int
{
    None = 0,
    OrderBook = 1 << 0,
    Bars = 1 << 1,
    Orders = 1 << 2,
    Tape = 1 << 3,
    Logs = 1 << 4,
    Watchlist = 1 << 5
}

public sealed class SymbolContext
{
    private SymbolInfo _info;
    public SymbolInfo Info => Volatile.Read(ref _info);
    public FlatOrderBook OrderBook { get; } = new();
    public BarSeriesBuffer Bars { get; }
    public TapeRingBuffer Tape { get; } = new();
    public List<Indicator> Indicators { get; } = new();

    private long _lastPriceTicks;
    private long _sessionOpenTicks;
    private long _sessionVolumeLots;
    private long _totalTrades;
    private long _chg24hBits;
    private long _vol24hLots;
    private long _high24hTicks;
    private long _low24hTicks;
    private int _has24hStats;
    private int _feedLatencyMs;

    public SymbolContext(SymbolInfo info, TimeSpan barTimeframe)
    {
        _info = info;
        Bars = new BarSeriesBuffer(barTimeframe);
    }

    public long LastPriceTicks => Volatile.Read(ref _lastPriceTicks);
    public long SessionOpenTicks => Volatile.Read(ref _sessionOpenTicks);
    public long SessionVolumeLots => Volatile.Read(ref _sessionVolumeLots);
    public long TotalTrades => Volatile.Read(ref _totalTrades);
    public bool Has24hStats => Volatile.Read(ref _has24hStats) != 0;
    public double Change24hPercent => BitConverter.Int64BitsToDouble(Volatile.Read(ref _chg24hBits));
    public long Volume24hLots => Volatile.Read(ref _vol24hLots);
    public long High24hTicks => Volatile.Read(ref _high24hTicks);
    public long Low24hTicks => Volatile.Read(ref _low24hTicks);
    public int FeedLatencyMs => Volatile.Read(ref _feedLatencyMs);

    internal void UpdateSymbolInfo(SymbolInfo info) => Volatile.Write(ref _info, info);

    internal void SetSessionBaseline(long openTicks, long lastCloseTicks, bool clearStats)
    {
        Volatile.Write(ref _sessionOpenTicks, openTicks);
        Volatile.Write(ref _sessionVolumeLots, 0);
        if (clearStats)
        {
            Volatile.Write(ref _lastPriceTicks, lastCloseTicks);
            Volatile.Write(ref _has24hStats, 0);
            Volatile.Write(ref _feedLatencyMs, 0);
        }
    }

    internal void Update24hStats(double changePct, long vol24hLots, long highTicks, long lowTicks)
    {
        Volatile.Write(ref _chg24hBits, BitConverter.DoubleToInt64Bits(changePct));
        Volatile.Write(ref _vol24hLots, vol24hLots);
        Volatile.Write(ref _high24hTicks, highTicks);
        Volatile.Write(ref _low24hTicks, lowTicks);
        Volatile.Write(ref _has24hStats, 1);
    }

    internal void RecordLatency(int latencyMs) => Volatile.Write(ref _feedLatencyMs, Math.Clamp(latencyMs, 0, 99_999));

    internal void RecordTrade(long priceTicks, long sizeLots)
    {
        if (Volatile.Read(ref _sessionOpenTicks) == 0)
            Volatile.Write(ref _sessionOpenTicks, priceTicks);
        Volatile.Write(ref _lastPriceTicks, priceTicks);
        Volatile.Write(ref _sessionVolumeLots, Volatile.Read(ref _sessionVolumeLots) + sizeLots);
        _totalTrades++;
    }
}

/// <summary>
/// Lock-free single-reader Channel&lt;TickEvent&gt; market engine with serialized single-writer control actions.
/// </summary>
public sealed class MarketEngine : IAsyncDisposable
{
    private readonly Channel<TickEvent> _channel;
    private readonly ConcurrentDictionary<int, SymbolContext> _symbols = new();
    private readonly ConcurrentDictionary<long, (Action Work, TaskCompletionSource? Done)> _controlItems = new();
    private readonly List<Strategy> _strategies = new();
    private readonly List<PriceAlert> _triggeredAlerts = new(8);
    private readonly TradingEmulator _emulator;
    private long _nextControlSeq;
    private long _pendingBookMatchMask;
    private int _dirtyFlags;
    private long _processedTicks;
    private Task? _loopTask;
    private CancellationTokenSource? _cts;

    public MarketEngine(TradingEmulator emulator, int channelCapacity = 65536)
    {
        _emulator = emulator;
        _channel = Channel.CreateBounded<TickEvent>(new BoundedChannelOptions(channelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    public ChannelWriter<TickEvent> Writer => _channel.Writer;
    public TradingEmulator Emulator => _emulator;
    public EventLogBuffer Logs { get; } = new();
    public long ProcessedTicks => Volatile.Read(ref _processedTicks);

    public void Log(string message)
    {
        Logs.Add(message);
        Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.Logs);
    }

    public SymbolContext RegisterSymbol(SymbolInfo info, TimeSpan? timeframe = null)
    {
        _emulator.RegisterSymbol(info);
        if (_symbols.TryGetValue(info.SymbolId, out var existing))
        {
            existing.UpdateSymbolInfo(info);
            for (int i = 0; i < existing.Indicators.Count; i++)
                existing.Indicators[i].OnInit(info);
            return existing;
        }

        var ctx = new SymbolContext(info, timeframe ?? TimeSpan.FromMinutes(1));
        _symbols[info.SymbolId] = ctx;
        return ctx;
    }

    public void Report24hTicker(int symbolId, double changePct, long vol24hLots, long highTicks, long lowTicks)
    {
        if (_symbols.TryGetValue(symbolId, out var ctx))
        {
            ctx.Update24hStats(changePct, vol24hLots, highTicks, lowTicks);
            Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.Watchlist);
        }
    }

    public void PostKlineUpdate(int symbolId, BarRecord bar)
    {
        Action work = () =>
        {
            if (!_symbols.TryGetValue(symbolId, out var ctx)) return;
            bool isNew = ctx.Bars.ApplyKline(bar.OpenTimeNs, bar.OpenTicks, bar.HighTicks, bar.LowTicks, bar.CloseTicks, bar.VolumeLots, bar.DeltaLots);
            var span = ctx.Bars.UnsafeSpan;
            var reason = isNew ? UpdateReason.NewBar : UpdateReason.NewTick;
            for (int i = 0; i < ctx.Indicators.Count; i++)
                ctx.Indicators[i].OnUpdate(reason, span);
            Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.Bars);
        };

        if (_loopTask is null)
        {
            work();
            return;
        }
        long seq = Interlocked.Increment(ref _nextControlSeq);
        _controlItems[seq] = (work, null);
        _channel.Writer.TryWrite(new TickEvent(0, seq, 0, -1, TickKind.ResetBook, Side.None));
    }

    public bool TryGetSymbol(int symbolId, out SymbolContext? context) =>
        _symbols.TryGetValue(symbolId, out context);

    public IEnumerable<SymbolContext> Symbols => _symbols.Values;

    public void AddIndicator(int symbolId, Indicator indicator)
    {
        if (_symbols.TryGetValue(symbolId, out var ctx))
        {
            indicator.OnInit(ctx.Info);
            ctx.Indicators.Add(indicator);
            if (ctx.Bars.Count > 0)
                indicator.OnUpdate(UpdateReason.HistoricalLoaded, ctx.Bars.UnsafeSpan);
        }
    }

    public void AddStrategy(Strategy strategy)
    {
        strategy.OnInit(_emulator);
        _strategies.Add(strategy);
    }

    public Task ExecuteOnEngineAsync(Action action, CancellationToken ct = default)
    {
        if (_loopTask is null)
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long seq = Interlocked.Increment(ref _nextControlSeq);
        _controlItems[seq] = (action, tcs);
        _channel.Writer.TryWrite(new TickEvent(0, seq, 0, -1, TickKind.ResetBook, Side.None));
        if (ct.CanBeCanceled)
            ct.Register(() =>
            {
                _controlItems.TryRemove(seq, out _);
                tcs.TrySetCanceled(ct);
            });
        return tcs.Task;
    }

    public Task ResetAndLoadHistoryAsync(int symbolId, TimeSpan timeframe, BarRecord[] historyBars, bool clearBookAndTape = false, CancellationToken ct = default)
    {
        return ExecuteOnEngineAsync(() =>
        {
            if (!_symbols.TryGetValue(symbolId, out var ctx)) return;
            ctx.Bars.SetTimeframe(timeframe);
            if (clearBookAndTape)
            {
                ctx.OrderBook.Reset();
                ctx.Tape.Clear();
            }
            ctx.Bars.LoadHistorical(historyBars);
            if (historyBars.Length > 0)
                ctx.SetSessionBaseline(historyBars[0].OpenTicks, historyBars[^1].CloseTicks, clearBookAndTape);
            else if (clearBookAndTape)
                ctx.SetSessionBaseline(0, 0, true);

            for (int i = 0; i < ctx.Indicators.Count; i++)
                ctx.Indicators[i].OnUpdate(UpdateReason.HistoricalLoaded, ctx.Bars.UnsafeSpan);

            Interlocked.Or(ref _dirtyFlags, (int)(DirtyFlags.Bars | DirtyFlags.OrderBook | DirtyFlags.Tape | DirtyFlags.Orders | DirtyFlags.Watchlist));
        }, ct);
    }

    public void Start(CancellationToken externalToken = default)
    {
        if (_loopTask is not null) return;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        _loopTask = Task.Factory.StartNew(
            () => RunDrainLoopAsync(_cts.Token),
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ConsumeDirtyMask() => Interlocked.Exchange(ref _dirtyFlags, 0);

    public void MarkDirty(DirtyFlags flags) => Interlocked.Or(ref _dirtyFlags, (int)flags);

    private async Task RunDrainLoopAsync(CancellationToken ct)
    {
        var reader = _channel.Reader;
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out var tick))
                {
                    if (tick.SymbolId < 0)
                    {
                        DrainPendingBookMatches();
                        ExecuteControlItem(tick.PriceTicks);
                        continue;
                    }
                    ProcessTick(in tick);
                }
                DrainPendingBookMatches();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void ExecuteControlItem(long seq)
    {
        if (!_controlItems.TryRemove(seq, out var item))
            return;

        try
        {
            item.Work();
            item.Done?.TrySetResult();
        }
        catch (Exception ex)
        {
            item.Done?.TrySetException(ex);
        }
    }

    private void DrainPendingBookMatches()
    {
        long mask = _pendingBookMatchMask;
        if (mask == 0) return;
        _pendingBookMatchMask = 0;

        if (!_emulator.HasWorkingOrders && !_emulator.HasAnyOpenPosition)
            return;

        for (int bit = 0; bit < 63 && mask != 0; bit++)
        {
            long flag = 1L << bit;
            if ((mask & flag) == 0) continue;
            mask &= ~flag;
            if (_symbols.TryGetValue(bit, out var ctx))
            {
                _emulator.OnMarketUpdate(bit, ctx.OrderBook.BestBidTicks, ctx.OrderBook.BestAskTicks, ctx.LastPriceTicks);
                Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.Orders);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ProcessTick(in TickEvent tick)
    {
        if (!_symbols.TryGetValue(tick.SymbolId, out var ctx))
            return;

        switch (tick.Kind)
        {
            case TickKind.BidDepth:
                ctx.OrderBook.ApplyDepth(tick.PriceTicks, tick.SizeLots, isBid: true);
                if ((uint)tick.SymbolId < 63) _pendingBookMatchMask |= 1L << tick.SymbolId;
                Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.OrderBook);
                break;

            case TickKind.AskDepth:
                ctx.OrderBook.ApplyDepth(tick.PriceTicks, tick.SizeLots, isBid: false);
                if ((uint)tick.SymbolId < 63) _pendingBookMatchMask |= 1L << tick.SymbolId;
                Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.OrderBook);
                break;

            case TickKind.BatchEnd:
                if ((uint)tick.SymbolId < 63) _pendingBookMatchMask &= ~(1L << tick.SymbolId);
                if (_emulator.HasWorkingOrders || _emulator.HasAnyOpenPosition)
                {
                    _emulator.OnMarketUpdate(tick.SymbolId, ctx.OrderBook.BestBidTicks, ctx.OrderBook.BestAskTicks, ctx.LastPriceTicks);
                    Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.Orders);
                }
                Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.OrderBook);
                return;

            case TickKind.Trade:
                ctx.RecordTrade(tick.PriceTicks, tick.SizeLots);
                if (tick.TimestampNs > 0)
                {
                    long latMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - tick.TimestampNs / 1_000_000L;
                    if (latMs >= 0 && latMs < 60_000) ctx.RecordLatency((int)latMs);
                }
                ctx.OrderBook.RecenterIfNeeded(tick.PriceTicks);
                ctx.Tape.Push(new TapePrint
                {
                    TimestampNs = tick.TimestampNs,
                    PriceTicks = tick.PriceTicks,
                    SizeLots = tick.SizeLots,
                    Aggressor = tick.Aggressor
                });

                bool newBar = ctx.Bars.ApplyTrade(tick.TimestampNs, tick.PriceTicks, tick.SizeLots, tick.Aggressor);

                var span = ctx.Bars.UnsafeSpan;
                var reason = newBar ? UpdateReason.NewBar : UpdateReason.NewTick;
                var indicators = ctx.Indicators;
                for (int i = 0; i < indicators.Count; i++)
                    indicators[i].OnUpdate(reason, span);

                if (_emulator.HasWorkingOrders || _emulator.HasOpenPosition(tick.SymbolId))
                {
                    _emulator.OnMarketUpdate(tick.SymbolId, ctx.OrderBook.BestBidTicks, ctx.OrderBook.BestAskTicks, tick.PriceTicks);
                    Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.Orders);
                }

                if (_emulator.HasAlerts)
                {
                    _emulator.EvaluateAlerts(tick.SymbolId, tick.PriceTicks, _triggeredAlerts);
                    if (_triggeredAlerts.Count > 0)
                    {
                        for (int a = 0; a < _triggeredAlerts.Count; a++)
                            Log($"ALERT HIT: {ctx.Info.Ticker} @ {FixedPointParser.FormatPrice(_triggeredAlerts[a].TargetPriceTicks, ctx.Info)}");
                        Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.Orders);
                    }
                }

                for (int i = 0; i < _strategies.Count; i++)
                    _strategies[i].OnTick(in tick, span);

                Interlocked.Or(ref _dirtyFlags, (int)(DirtyFlags.Bars | DirtyFlags.Tape | DirtyFlags.Watchlist));
                break;

            case TickKind.ResetBook:
                ctx.OrderBook.Reset();
                Interlocked.Or(ref _dirtyFlags, (int)DirtyFlags.OrderBook);
                break;
        }

        _processedTicks++;
    }

    public async ValueTask StopAsync()
    {
        if (_cts is null || _loopTask is null) return;
        _cts.Cancel();
        try { await _loopTask.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
        _loopTask = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
