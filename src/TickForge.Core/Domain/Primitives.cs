using System.Runtime.InteropServices;

namespace TickForge.Core.Domain;

public static class UnixClock
{
    public static long NowNs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
}

public enum TickKind : byte
{
    Trade = 0,
    BidDepth = 1,
    AskDepth = 2,
    ResetBook = 3,
    BatchEnd = 4
}

public enum ChartStyle : byte
{
    Candles = 0,
    Bars = 1,
    Footprint = 2
}

public readonly record struct PriceAlert(long AlertId, int SymbolId, long TargetPriceTicks, bool TriggerAbove);

public enum Side : byte
{
    Buy = 0,
    Sell = 1,
    None = 2
}

public enum OrderType : byte
{
    Market = 0,
    Limit = 1,
    Stop = 2
}

public enum OrderStatus : byte
{
    New = 0,
    Working = 1,
    PartiallyFilled = 2,
    Filled = 3,
    Canceled = 4,
    Rejected = 5
}

public enum UpdateReason : byte
{
    NewTick = 0,
    NewBar = 1,
    HistoricalLoaded = 2
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public readonly record struct TickEvent(
    long TimestampNs,
    long PriceTicks,
    long SizeLots,
    int SymbolId,
    TickKind Kind,
    Side Aggressor);

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct BarRecord
{
    public long OpenTimeNs;
    public long OpenTicks;
    public long HighTicks;
    public long LowTicks;
    public long CloseTicks;
    public long VolumeLots;
    public long DeltaLots;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct DomRow
{
    public long PriceTicks;
    public long BidLots;
    public long AskLots;
    public long CumulativeLots;
    public long AskCumulativeLots;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct VolumeProfileBin
{
    public long PriceTicks;
    public long VolumeLots;
    public long DeltaLots;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct FootprintCell
{
    public long PriceTicks;
    public long BidLots;
    public long AskLots;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct TapePrint
{
    public long TimestampNs;
    public long PriceTicks;
    public long SizeLots;
    public Side Aggressor;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct OrderSnapshot
{
    public long OrderId;
    public int SymbolId;
    public Side Side;
    public OrderType Type;
    public long PriceTicks;
    public long QuantityLots;
    public OrderStatus Status;
    public long OcoGroupId;
}

[StructLayout(LayoutKind.Sequential, Pack = 8)]
public struct PositionSnapshot
{
    public int SymbolId;
    public long NetLots;
    public long AvgEntryTicks;
    public double RealizedPnl;
    public double UnrealizedPnl;
}

public readonly record struct BracketConfig(long StopLossTicksOffset, long TakeProfitTicksOffset);

public readonly record struct RiskSettings(long MaxPositionLots, double MaxDailyLoss);

public sealed record SymbolInfo
{
    public int SymbolId { get; }
    public string Ticker { get; }
    public double TickSize { get; }
    public double LotStep { get; }
    public int PriceDecimals { get; }
    public int SizeDecimals { get; }
    public long PriceScaleUnit { get; }
    public long SizeScaleUnit { get; }

    public SymbolInfo(int symbolId, string ticker, double tickSize, double lotStep, int priceDecimals, int sizeDecimals)
    {
        if (string.IsNullOrWhiteSpace(ticker)) throw new ArgumentException("Ticker cannot be empty.", nameof(ticker));
        if (tickSize <= 0) throw new ArgumentOutOfRangeException(nameof(tickSize));
        if (lotStep <= 0) throw new ArgumentOutOfRangeException(nameof(lotStep));
        if ((uint)priceDecimals > 9) throw new ArgumentOutOfRangeException(nameof(priceDecimals));
        if ((uint)sizeDecimals > 9) throw new ArgumentOutOfRangeException(nameof(sizeDecimals));

        SymbolId = symbolId;
        Ticker = ticker;
        TickSize = tickSize;
        LotStep = lotStep;
        PriceDecimals = priceDecimals;
        SizeDecimals = sizeDecimals;
        PriceScaleUnit = Math.Max(1L, (long)Math.Round(tickSize * Math.Pow(10, priceDecimals), MidpointRounding.AwayFromZero));
        SizeScaleUnit = Math.Max(1L, (long)Math.Round(lotStep * Math.Pow(10, sizeDecimals), MidpointRounding.AwayFromZero));
    }

    public double TicksToPrice(long ticks) => ticks * TickSize;
    public double LotsToSize(long lots) => lots * LotStep;
    public long PriceToTicks(double price) => (long)Math.Round(price / TickSize, MidpointRounding.AwayFromZero);
    public long SizeToLots(double size) => (long)Math.Round(size / LotStep, MidpointRounding.AwayFromZero);
    public SymbolInfo WithId(int symbolId) => new(symbolId, Ticker, TickSize, LotStep, PriceDecimals, SizeDecimals);
}

public sealed class Order
{
    public long OrderId { get; init; }
    public int SymbolId { get; init; }
    public Side Side { get; init; }
    public OrderType Type { get; init; }
    public long PriceTicks { get; set; }
    public long QuantityLots { get; init; }
    public long FilledLots { get; set; }
    public long AvgFillPriceTicks { get; set; }
    public OrderStatus Status { get; set; }
    public long CreatedNs { get; init; }
    public long OcoGroupId { get; init; }
    public string RejectReason { get; set; } = "";
}

public sealed class Position
{
    public int SymbolId { get; init; }
    public long NetLots { get; set; }
    public long AvgEntryTicks { get; set; }
    public double RealizedPnl { get; set; }
    public double UnrealizedPnl { get; set; }
}
