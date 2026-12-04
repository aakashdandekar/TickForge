using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;
using TickForge.Core.Domain;
using TickForge.Core.Engine;
using TickForge.Core.Extensibility;
using TickForge.Core.Trading;
using TickForge.Vendors.Binance;

namespace TickForge.Cli;

internal static class Program
{
    private static readonly SymbolInfo BtcSpot = new(1, "BTCUSDT", 0.01, 0.00001, 2, 5);
    private static readonly SymbolInfo Btc = new(1, "BTCUSDT", 0.10, 0.001, 1, 3);
    private static readonly SymbolInfo Eth = new(2, "ETHUSDT", 0.01, 0.01, 2, 2);

    public static async Task<int> Main(string[] args)
    {
        if (args.Contains("--self-test"))
            return await RunSelfTestsAsync();

        if (args.Contains("--benchmark"))
            return RunBenchmark();

        if (args.Contains("--live-probe"))
            return await RunLiveFeedSmokeTestAsync();

        Console.WriteLine("Usage: TickForge.Cli [--self-test | --benchmark | --live-probe]");
        return 0;
    }

    private static async Task<int> RunLiveFeedSmokeTestAsync()
    {
        Console.WriteLine("=== Live Binance Vision End-to-End Smoke Test (5s) ===");
        var emu = new TradingEmulator();
        await using var engine = new MarketEngine(emu);
        var initial = new SymbolInfo(1, "ETHUSDT", 0.01, 0.0001, 2, 4);
        engine.RegisterSymbol(initial, TimeSpan.FromMinutes(1));
        engine.Start();

        await using var vendor = new BinanceVendor();
        vendor.Logger = m => Console.WriteLine("  [LOG] " + m);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await vendor.ConnectAsync(cts.Token);
        var resolved = await vendor.ResolveSymbolsAsync(["BTCUSDT", "ETHUSDT"], cts.Token);
        Console.WriteLine($"Resolved symbols: {string.Join(", ", resolved.Select(s => $"{s.Ticker}({s.TickSize}/{s.LotStep})"))}");
        Assert(resolved.Count >= 1, "Resolved exchange precision from Binance");

        var eth = resolved.First(s => s.Ticker == "ETHUSDT").WithId(1);
        engine.RegisterSymbol(eth, TimeSpan.FromMinutes(1));
        var bars = await vendor.LoadHistoryAsync(eth, TimeSpan.FromMinutes(1), 500, cts.Token);
        Console.WriteLine($"Loaded bars: {bars.Length} (last={bars[^1].CloseTicks}, delta={bars[^1].DeltaLots})");
        Assert(bars.Length >= 100, "Loaded >= 100 Spot klines");

        await engine.ResetAndLoadHistoryAsync(eth.SymbolId, TimeSpan.FromMinutes(1), bars, clearBookAndTape: true, cts.Token);
        await vendor.SubscribeSymbolAsync(eth, engine.Writer, cts.Token);

        await Task.Delay(5000, cts.Token);
        engine.TryGetSymbol(eth.SymbolId, out var ctx);
        Span<DomRow> rows = stackalloc DomRow[21];
        bool okBook = ctx!.OrderBook.TryReadLadder(ctx.LastPriceTicks > 0 ? ctx.LastPriceTicks : ctx.OrderBook.BestBidTicks, 1, rows, out long bid, out long ask);
        int nonEmptyRows = 0;
        for (int i = 0; i < rows.Length; i++)
            if (rows[i].BidLots > 0 || rows[i].AskLots > 0) nonEmptyRows++;

        Console.WriteLine($"After 5s: Ticks={engine.ProcessedTicks:N0}, Trades={ctx.TotalTrades}, BestBid={bid}, BestAsk={ask}, NonEmptyDomRows={nonEmptyRows}/21, Route={vendor.Name}");
        Assert(engine.ProcessedTicks > 0, "Received live ticks");
        Assert(okBook && nonEmptyRows >= 4 && bid > 0 && ask > bid, "Live DOM populated and non-crossed");
        Console.WriteLine("LIVE BINANCE VISION SMOKE TEST PASSED.");
        return 0;
    }

    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new InvalidOperationException($"ASSERTION FAILED: {message}");
    }

    private static async Task<int> RunSelfTestsAsync()
    {
        Console.WriteLine("[1/8] Testing FixedPointParser overflow rejection & SymbolInfo scaling...");
        Assert(FixedPointParser.TryParseFixed("96420.5"u8, 1, out long p1) && p1 == 964_205, "96420.5 -> 964205");
        Assert(!FixedPointParser.TryParseFixed("99999999999999999999"u8, 1, out _), "Reject integer overflow");
        Assert(!FixedPointParser.TryParseFixed(""u8, 1, out _), "Reject empty");
        Assert(!FixedPointParser.TryParseFixed("."u8, 1, out _), "Reject bare dot");
        Assert(!FixedPointParser.TryParseFixed("12.3.4"u8, 1, out _), "Reject double dot");
        Assert(FixedPointParser.TryParsePriceTicks("3650.05"u8, Eth, out long ethTicks) && ethTicks == 365_005, "ETHUSDT 0.01 ticks");
        Assert(FixedPointParser.FormatPrice(ethTicks, Eth) == "3650.05", "ETHUSDT format exact");
        var tick05 = new SymbolInfo(99, "TEST05", 0.05, 0.01, 2, 2);
        Assert(FixedPointParser.TryParsePriceTicks("3650.05"u8, tick05, out long t05) && t05 == 73_001, "0.05 tick scale exact");
        Assert(FixedPointParser.TryParseSizeLots("0.00045"u8, BtcSpot, out long btcMicro) && btcMicro == 45, "BTCUSDT 0.00001 lot precision preserves small trades");
        Assert(FixedPointParser.FormatSize(-25, Eth) == "-0.25", "Negative delta formats accurately");
        Span<char> minBuf = stackalloc char[32];
        Assert(FixedPointParser.TryFormatFixed(long.MinValue + 1, 2, minBuf, out int minLen) && minLen > 0, "TryFormatFixed handles extreme negatives safely");

        Console.WriteLine("[2/8] Testing FlatOrderBook far-depth protection, RecenterIfNeeded, Grouping & SeqLock...");
        var book = new FlatOrderBook();
        book.ApplyDepth(1000, 50, isBid: true);
        book.ApplyDepth(999, 75, isBid: true);
        book.ApplyDepth(1002, 40, isBid: false);
        book.ApplyDepth(1003, 60, isBid: false);
        // Far out-of-window level must NOT wipe active DOM
        book.ApplyDepth(200_000, 999, isBid: false);
        Assert(book.BestBidTicks == 1000 && book.BestAskTicks == 1002, "Far depth ignored without wiping book");

        book.RecenterIfNeeded(5_500);
        Assert(book.BestBidTicks == 1000 && book.BestAskTicks == 1002, "Partial recenter preserves in-window levels");
        book.RecenterIfNeeded(25_000);
        book.ApplyDepth(24_999, 25, isBid: true);
        book.ApplyDepth(25_001, 30, isBid: false);
        Assert(book.BestBidTicks == 24_999 && book.BestAskTicks == 25_001, "Full recenterIfNeeded shifted cleanly");

        book.Reset();
        book.ApplyDepth(1000, 50, isBid: true);
        book.ApplyDepth(1002, 40, isBid: false);
        var writerTask = Task.Run(() =>
        {
            for (int i = 0; i < 100_000; i++)
                book.ApplyDepth(1000 - (i % 5), 10 + (i % 100), isBid: true);
        });
        int okCount = 0;
        var snap = new DomRow[15];
        for (int i = 0; i < 20_000; i++)
        {
            if (book.TryReadLadder(1001, snap, out _, out _))
            {
                okCount++;
                for (int r = 0; r < snap.Length; r++)
                    Assert(snap[r].BidLots >= 0 && snap[r].AskLots >= 0, "Consistent non-negative DOM row");
            }
        }
        await writerTask;
        Assert(okCount > 0, "Optimistic SeqLock read succeeded under tight-loop writer");
        Assert(book.TryReadLadder(1001, snap, out _, out _), "Quiescent TryReadLadder succeeded");

        book.Reset();
        book.ApplyDepth(1000, 10, isBid: true);
        book.ApplyDepth(1002, 15, isBid: true);
        book.ApplyDepth(1010, 25, isBid: false);
        Span<DomRow> grouped = stackalloc DomRow[5];
        Assert(book.TryReadLadder(1005, tickGrouping: 10, grouped, out _, out _), "Grouped ladder succeeded");
        bool sawGroupedBid = false, sawGroupedAsk = false;
        for (int g = 0; g < grouped.Length; g++)
        {
            if (grouped[g].PriceTicks == 1000 && grouped[g].BidLots == 25) sawGroupedBid = true;
            if (grouped[g].PriceTicks == 1010 && grouped[g].AskLots == 25) sawGroupedAsk = true;
        }
        Assert(sawGroupedBid && sawGroupedAsk, "DOM 10x tick grouping summed BidLots and AskLots cleanly");

        Console.WriteLine("[3/8] Testing UnixClock, BarSeriesBuffer Footprint & TapeRingBuffer...");
        long nowNs = UnixClock.NowNs();
        Assert(nowNs > 1_700_000_000_000_000_000L, "UnixClock positive & non-overflowing");
        var bars = new BarSeriesBuffer(TimeSpan.FromMinutes(1));
        long t0 = 60_000_000_000L;
        Assert(bars.ApplyTrade(t0, 1000, 10, Side.Buy), "First bar created");
        Assert(!bars.ApplyTrade(t0 + 1_000_000_000L, 1001, 5, Side.Sell), "Same bar updated");
        Span<FootprintCell> fp = stackalloc FootprintCell[16];
        int fpCount = bars.CopyBarFootprint(0, fp);
        Assert(fpCount == 2 && fp[0].PriceTicks == 1000 && fp[0].AskLots == 10 && fp[1].BidLots == 5, "Footprint Bid x Ask exact");

        var tape = new TapeRingBuffer();
        tape.Push(new TapePrint { TimestampNs = nowNs, PriceTicks = 1000, SizeLots = 10, Aggressor = Side.Buy });
        tape.Push(new TapePrint { TimestampNs = nowNs + 1, PriceTicks = 1001, SizeLots = 25, Aggressor = Side.Sell });
        Span<TapePrint> prints = stackalloc TapePrint[4];
        Assert(tape.CopyLatest(prints) == 2 && prints[0].PriceTicks == 1001 && prints[1].PriceTicks == 1000, "TapeRingBuffer newest-first");

        Console.WriteLine("[4/8] Testing TradingEmulator rejections, Stop orders, Int128 avg & multi-symbol FlattenAll...");
        var emu = new TradingEmulator { Risk = new RiskSettings(MaxPositionLots: 2_000_000_000L, MaxDailyLoss: 1_000_000.0) };
        emu.RegisterSymbol(Btc);
        emu.RegisterSymbol(Eth);
        var zeroMkt = emu.PlaceOrder(Btc.SymbolId, Side.Buy, OrderType.Market, 10);
        Assert(zeroMkt.Status == OrderStatus.Rejected, "Reject $0 Market order before first tick");
        var badLmt = emu.PlaceOrder(Btc.SymbolId, Side.Buy, OrderType.Limit, 10, priceTicks: 0);
        Assert(badLmt.Status == OrderStatus.Rejected, "Reject <= 0 Limit order");

        // Large-lot Int128 weighted average check (no overflow)
        var big1 = emu.PlaceOrder(Btc.SymbolId, Side.Buy, OrderType.Market, 500_000_000L, 1_000_000L, bestBid: 999_999L, bestAsk: 1_000_000L);
        var big2 = emu.PlaceOrder(Btc.SymbolId, Side.Buy, OrderType.Market, 500_000_000L, 1_000_010L, bestBid: 1_000_009L, bestAsk: 1_000_010L);
        Assert(big1.Status == OrderStatus.Filled && big2.Status == OrderStatus.Filled, "Large lots filled");
        Assert(emu.TryGetPositionSnapshot(Btc.SymbolId, out var bigPos) && bigPos.AvgEntryTicks == 1_000_005L, "Int128 avg entry exact");

        // Multi-symbol FlattenAll with per-symbol book lookup
        emu.PlaceOrder(Eth.SymbolId, Side.Buy, OrderType.Market, 10, 365_000, bestBid: 364_999, bestAsk: 365_000);
        emu.FlattenAll(null, bookLookup: id => id == Btc.SymbolId ? (1_000_010L, 1_000_011L) : (365_020L, 365_021L));
        Assert(!emu.HasOpenPosition(Btc.SymbolId) && !emu.HasOpenPosition(Eth.SymbolId), "Multi-symbol FlattenAll zeroed both");

        Console.WriteLine("[5/8] Testing OCO Bracket orders (SL/TP) & Risk Guard...");
        var emu2 = new TradingEmulator { Risk = new RiskSettings(MaxPositionLots: 100, MaxDailyLoss: 50.0) };
        emu2.RegisterSymbol(Btc);
        var overRisk = emu2.PlaceOrder(Btc.SymbolId, Side.Buy, OrderType.Market, 150, 900_000, bestBid: 899_999, bestAsk: 900_000);
        Assert(overRisk.Status == OrderStatus.Rejected, "Risk Guard blocks order > MaxPositionLots");

        var bracketEntry = emu2.PlaceOrder(Btc.SymbolId, Side.Buy, OrderType.Market, 50, 900_000, bestBid: 899_999, bestAsk: 900_000, bracket: new BracketConfig(10, 20));
        Assert(bracketEntry.Status == OrderStatus.Filled, "Bracket entry filled");
        Span<OrderSnapshot> wBuf = stackalloc OrderSnapshot[8];
        Assert(emu2.CopyWorkingOrders(Btc.SymbolId, wBuf) == 2, "Spawned SL Stop + TP Limit");
        // Trigger TP at 900_020 -> should automatically cancel sibling SL
        emu2.OnMarketUpdate(Btc.SymbolId, bestBid: 900_020, bestAsk: 900_021, lastTrade: 900_020);
        Assert(emu2.CopyWorkingOrders(Btc.SymbolId, wBuf) == 0 && !emu2.HasOpenPosition(Btc.SymbolId), "TP fill canceled OCO SL sibling");

        // OCO sibling cancellation + MoveStopToBreakeven + PriceAlert + ReversePosition check
        var emuOco = new TradingEmulator { Risk = new RiskSettings(1000, 1000) };
        emuOco.RegisterSymbol(Btc);
        emuOco.PlaceOrder(Btc.SymbolId, Side.Buy, OrderType.Limit, 1, 898_000, 899_999, 900_000);
        emuOco.PlaceOrder(Btc.SymbolId, Side.Buy, OrderType.Market, 2, 900_000, 899_999, 900_000, new BracketConfig(50, 100));
        emuOco.PlaceOrder(Btc.SymbolId, Side.Sell, OrderType.Limit, 1, 900_200, 899_999, 900_000);
        Assert(emuOco.MoveStopToBreakeven(Btc.SymbolId, 900_020), "SL moved to breakeven in profit");
        var alert = emuOco.AddPriceAlert(Btc.SymbolId, 900_030, 900_020);
        var trig = new List<PriceAlert>();
        emuOco.EvaluateAlerts(Btc.SymbolId, 900_035, trig);
        Assert(trig.Count == 1 && trig[0].AlertId == alert.AlertId, "PriceAlert triggered upward cross");
        Assert(emuOco.ReversePosition(Btc.SymbolId, 900_030, 900_031, 900_030) is { } rev && rev.Status == OrderStatus.Filled, "ReversePosition flipped net");
        Assert(emuOco.TryGetPositionSnapshot(Btc.SymbolId, out var rPos) && rPos.NetLots == -2, "ReversePosition resulting net == -2");

        Console.WriteLine("[6/8] Testing Binance snapshot+diff sync & Bybit V5 snapshot/delta parsing...");
        var sync = new BinanceDepthSynchronizer();
        var outTicks = new List<TickEvent>();
        byte[] bufferedDiff = """{"stream":"btcusdt@depth@100ms","data":{"e":"depthUpdate","E":1700000000200,"U":101,"u":105,"pu":100,"b":[["96420.0","1.500"]],"a":[]}}"""u8.ToArray();
        byte[] staleDiff = """{"stream":"btcusdt@depth@100ms","data":{"e":"depthUpdate","E":1700000000150,"U":95,"u":99,"pu":94,"b":[["96410.0","9.000"]],"a":[]}}"""u8.ToArray();
        BinanceVendor.ParseCombinedFrameWithSync(staleDiff, Btc, sync, outTicks, out _);
        BinanceVendor.ParseCombinedFrameWithSync(bufferedDiff, Btc, sync, outTicks, out _);
        Assert(outTicks.Count == 0, "Diffs buffered until snapshot");

        byte[] snapJson = """{"lastUpdateId":100,"bids":[["96419.9","2.000"]],"asks":[["96420.1","3.000"]]}"""u8.ToArray();
        Assert(BinanceDepthSynchronizer.ParseSnapshotJson(snapJson, Btc, out long lastId, outTicks) && lastId == 100, "Snapshot parsed");
        Assert(outTicks[0].Kind == TickKind.ResetBook, "ResetBook emitted first");
        outTicks.Clear();
        sync.ApplySnapshot(lastId, outTicks);
        Assert(outTicks.Count == 1 && outTicks[0].PriceTicks == 964_200, "Stale diff discarded, valid diff applied");

        // Verify Spot kline taker-buy delta [9] & bookTicker parsing
        byte[] spotKline = """[[1700000000000,"1500.00","1510.00","1490.00","1505.00","100.00",1700000059999,"150000",50,"75.00","112500","0"]]"""u8.ToArray();
        var kBars = BinanceVendor.ParseKlinesJson(spotKline, Eth);
        Assert(kBars.Length == 1 && kBars[0].DeltaLots == 5_000, "Spot kline parsed exact taker-buy delta (2*75 - 100 = +50.00 -> 5000 lots)");

        var ch = Channel.CreateUnbounded<TickEvent>();
        byte[] bookTick = """{"stream":"ethusdt@bookTicker","data":{"u":10,"s":"ETHUSDT","b":"1587.50","B":"12.00","a":"1587.51","A":"5.00"}}"""u8.ToArray();
        BinanceVendor.ParseBookTicker(bookTick, Eth, ch.Writer);
        Assert(ch.Reader.TryRead(out var bt1) && bt1.Kind == TickKind.BidDepth && ch.Reader.TryRead(out var bt2) && bt2.Kind == TickKind.AskDepth && ch.Reader.TryRead(out var btEnd) && btEnd.Kind == TickKind.BatchEnd, "bookTicker emitted Bid+Ask+BatchEnd");
        byte[] bybitSnap = """{"topic":"orderbook.50.BTCUSDT","type":"snapshot","ts":1700000000500,"data":{"b":[["96420.0","1.250"]],"a":[["96420.5","2.500"]]}}"""u8.ToArray();
        byte[] bybitTrade = """{"topic":"publicTrade.BTCUSDT","type":"snapshot","ts":1700000000600,"data":[{"T":1700000000600,"p":"96420.5","v":"0.100","S":"Buy"}]}"""u8.ToArray();
        Assert(BybitV5Vendor.ParsePublicFrame(bybitSnap, Btc, ch.Writer) == 3, "Bybit snapshot emitted ResetBook + Bid + Ask");
        Assert(BybitV5Vendor.ParsePublicFrame(bybitTrade, Btc, ch.Writer) == 1, "Bybit trade parsed");
        Assert(ch.Reader.TryRead(out var b1) && b1.Kind == TickKind.ResetBook, "Bybit ResetBook first");
        Assert(ch.Reader.TryRead(out var b2) && b2.Kind == TickKind.BidDepth && b2.PriceTicks == 964_200, "Bybit bid match");
        Assert(ch.Reader.TryRead(out var b3) && b3.Kind == TickKind.AskDepth && b3.PriceTicks == 964_205, "Bybit ask match");
        Assert(ch.Reader.TryRead(out var bEnd) && bEnd.Kind == TickKind.BatchEnd, "Bybit snapshot BatchEnd");
        Assert(ch.Reader.TryRead(out var b4) && b4.Kind == TickKind.Trade && b4.Aggressor == Side.Buy, "Bybit trade match");

        Console.WriteLine("[7/8] Testing EMA/VWAP/CVD indicators & ExecuteOnEngineAsync...");
        var eng = new MarketEngine(new TradingEmulator());
        eng.RegisterSymbol(Btc, TimeSpan.FromMinutes(1));
        eng.AddIndicator(Btc.SymbolId, new EmaIndicator(10));
        eng.AddIndicator(Btc.SymbolId, new VwapIndicator());
        eng.AddIndicator(Btc.SymbolId, new CvdIndicator());
        eng.Start();
        await eng.ResetAndLoadHistoryAsync(Btc.SymbolId, TimeSpan.FromMinutes(1),
        [
            new BarRecord { OpenTimeNs = 60_000_000_000L, OpenTicks = 1000, HighTicks = 1010, LowTicks = 995, CloseTicks = 1005, VolumeLots = 100, DeltaLots = 20 },
            new BarRecord { OpenTimeNs = 120_000_000_000L, OpenTicks = 1005, HighTicks = 1020, LowTicks = 1000, CloseTicks = 1015, VolumeLots = 150, DeltaLots = 40 }
        ]);
        Assert(eng.TryGetSymbol(Btc.SymbolId, out var bCtx) && bCtx!.Bars.Count == 2, "Engine single-writer history load");

        // Verify BatchEnd prevents premature crossed-book fill when Bid moves up before Ask removal in same packet
        eng.Emulator.PlaceOrder(Btc.SymbolId, Side.Sell, OrderType.Limit, 1, priceTicks: 1005, bestBid: 1002, bestAsk: 1006);
        eng.Writer.TryWrite(new TickEvent(180_000_000_000L, 1005, 50, Btc.SymbolId, TickKind.BidDepth, Side.None));
        eng.Writer.TryWrite(new TickEvent(180_000_000_000L, 1006, 0, Btc.SymbolId, TickKind.AskDepth, Side.None));
        eng.Writer.TryWrite(new TickEvent(180_000_000_000L, 1007, 40, Btc.SymbolId, TickKind.AskDepth, Side.None));
        eng.Writer.TryWrite(new TickEvent(180_000_000_000L, 0, 0, Btc.SymbolId, TickKind.BatchEnd, Side.None));
        await eng.ExecuteOnEngineAsync(() => { });
        Assert(!eng.Emulator.HasWorkingOrders && eng.Emulator.TryGetPositionSnapshot(Btc.SymbolId, out var mktPos) && mktPos.NetLots == -1, "Atomic BatchEnd matched Sell Limit cleanly");
        await eng.DisposeAsync();

        Console.WriteLine("[8/8] Testing PluginLoader SHA-256 security gate...");
        string coreDir = Path.GetDirectoryName(typeof(Indicator).Assembly.Location)!;
        Assert(PluginLoader.LoadFromDirectory<Indicator>(coreDir, new HashSet<string>()).Count == 0, "Empty allowlist rejects all plugins");
        Assert(PluginLoader.LoadFromDirectory<Indicator>(coreDir, new HashSet<string> { new string('0', 64) }).Count == 0, "Mismatched hash rejects plugins");

        Console.WriteLine("ALL 8/8 SELF-TESTS PASSED.");
        return 0;
    }

    private static int RunBenchmark()
    {
        const int WarmupTicks = 100_000;
        const int BenchTicks = 5_000_000;

        var emu = new TradingEmulator { Risk = new RiskSettings(MaxPositionLots: 2_000_000_000L, MaxDailyLoss: 1_000_000.0) };
        var engine = new MarketEngine(emu);
        var ctx = engine.RegisterSymbol(Btc, TimeSpan.FromMinutes(1));
        engine.AddIndicator(Btc.SymbolId, new EmaIndicator(20));
        engine.AddIndicator(Btc.SymbolId, new VwapIndicator());
        engine.AddIndicator(Btc.SymbolId, new CvdIndicator());

        long baseTs = 1_700_000_000_000_000_000L;
        long mid = 965_000;

        // Warmup JIT + TieredPGO
        for (int i = 0; i < WarmupTicks; i++)
        {
            var t = MakeBenchTick(i, baseTs + (long)i * 100_000L, mid);
            engine.ProcessTick(in t);
        }

        // Measure 5,000,000 ticks (100 us/tick -> ~9 bars) + GC allocations on hot path
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();

        for (int i = 0; i < BenchTicks; i++)
        {
            var t = MakeBenchTick(i, baseTs + (long)(WarmupTicks + i) * 100_000L, mid);
            engine.ProcessTick(in t);
        }

        sw.Stop();
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        long totalBytes = Math.Max(0, allocAfter - allocBefore);

        // Measure FlatOrderBook.TryReadLadder p99 latency
        const int Reads = 10_000;
        long[] latenciesNs = new long[Reads];
        Span<DomRow> rows = stackalloc DomRow[41];
        double tickToNs = 1_000_000_000.0 / Stopwatch.Frequency;

        for (int i = 0; i < Reads; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            ctx.OrderBook.TryReadLadder(mid, rows, out _, out _);
            long t1 = Stopwatch.GetTimestamp();
            latenciesNs[i] = (long)((t1 - t0) * tickToNs);
        }

        Array.Sort(latenciesNs);
        double p99Us = latenciesNs[(int)(Reads * 0.99)] / 1000.0;
        double secs = sw.Elapsed.TotalSeconds;
        double ticksPerSec = BenchTicks / secs;
        double bytesPerTick = (double)totalBytes / BenchTicks;

        Console.WriteLine($"=== TickForge Hot-Path Benchmark ({BenchTicks:N0} ticks, EMA+VWAP+CVD+Footprint+Tape) ===");
        Console.WriteLine($"Elapsed         : {secs:F3} s");
        Console.WriteLine($"Throughput      : {ticksPerSec:N0} ticks/sec");
        Console.WriteLine($"GC Alloc (total): {totalBytes:N0} bytes ({bytesPerTick:F4} B/tick)");
        Console.WriteLine($"DOM Read p99    : {p99Us:F3} us");
        Console.WriteLine($"Bars Aggregated : {ctx.Bars.Count:N0}");

        Assert(ticksPerSec >= 1_000_000, $"Throughput {ticksPerSec:N0} < 1,000,000 ticks/sec");
        Assert(bytesPerTick < 0.01, $"Hot-loop allocated {bytesPerTick:F4} B/tick");
        Assert(p99Us < 5.0, $"DOM Read p99 {p99Us:F3} us >= 5.0 us");

        Console.WriteLine("BENCHMARK TARGETS PASSED.");
        return 0;
    }

    private static TickEvent MakeBenchTick(int i, long ts, long mid)
    {
        int m = i & 3;
        return m switch
        {
            0 => new TickEvent(ts, mid + (i & 7) - 3, 12, 1, TickKind.Trade, (i & 1) == 0 ? Side.Buy : Side.Sell),
            1 => new TickEvent(ts, mid - 1 - (i & 15), 50 + (i & 31), 1, TickKind.BidDepth, Side.None),
            2 => new TickEvent(ts, mid + 1 + (i & 15), 50 + (i & 31), 1, TickKind.AskDepth, Side.None),
            _ => new TickEvent(ts, mid, 5, 1, TickKind.Trade, Side.Buy)
        };
    }
}
