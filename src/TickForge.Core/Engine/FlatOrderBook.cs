using System.Runtime.CompilerServices;
using TickForge.Core.Domain;

namespace TickForge.Core.Engine;

/// <summary>
/// O(1) flat price-indexed L2 orderbook with optimistic SeqLock snapshot reads.
/// Ignores out-of-window deep resting levels and recenters only on trade prices.
/// </summary>
public sealed class FlatOrderBook
{
    public const int WindowCapacity = 32768; // +/- 16384 ticks around anchor
    private const int HalfWindow = WindowCapacity / 2;

    private readonly long[] _bids = new long[WindowCapacity];
    private readonly long[] _asks = new long[WindowCapacity];

    private long _anchorTicks;
    private long _bestBidTicks;
    private long _bestAskTicks = long.MaxValue;
    private int _seqVersion;

    public long BestBidTicks => Volatile.Read(ref _bestBidTicks);
    public long BestAskTicks => Volatile.Read(ref _bestAskTicks);

    public void Reset()
    {
        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);
        Array.Clear(_bids);
        Array.Clear(_asks);
        _anchorTicks = 0;
        _bestBidTicks = 0;
        _bestAskTicks = long.MaxValue;
        Volatile.Write(ref _seqVersion, v + 2);
    }

    /// <summary>
    /// Recenters the flat price window around active market trade price when it drifts beyond half of HalfWindow.
    /// </summary>
    public void RecenterIfNeeded(long tradePriceTicks)
    {
        if (tradePriceTicks <= 0)
            return;

        long anchor = _anchorTicks;
        if (anchor == 0)
        {
            int v0 = _seqVersion;
            Volatile.Write(ref _seqVersion, v0 + 1);
            _anchorTicks = tradePriceTicks;
            Volatile.Write(ref _seqVersion, v0 + 2);
            return;
        }

        long diff = tradePriceTicks >= anchor ? tradePriceTicks - anchor : anchor - tradePriceTicks;
        if (diff <= HalfWindow / 2)
            return;

        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);
        Reanchor(tradePriceTicks);
        _bestBidTicks = ScanBestBidDown(WindowCapacity - 1);
        _bestAskTicks = ScanBestAskUp(0);
        Volatile.Write(ref _seqVersion, v + 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ApplyDepth(long priceTicks, long sizeLots, bool isBid)
    {
        if (priceTicks <= 0 || sizeLots < 0)
            return;

        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);

        if (_anchorTicks == 0)
            _anchorTicks = priceTicks;

        long offset = priceTicks - _anchorTicks;
        if (offset < -HalfWindow || offset >= HalfWindow)
        {
            // Ignore far out-of-the-money depth levels instead of wiping the active DOM
            Volatile.Write(ref _seqVersion, v + 2);
            return;
        }

        int idx = (int)(offset + HalfWindow);
        if (isBid)
        {
            _bids[idx] = sizeLots;
            if (sizeLots > 0)
            {
                if (priceTicks > _bestBidTicks)
                    _bestBidTicks = priceTicks;
            }
            else if (priceTicks == _bestBidTicks)
            {
                _bestBidTicks = ScanBestBidDown(idx);
            }
        }
        else
        {
            _asks[idx] = sizeLots;
            if (sizeLots > 0)
            {
                if (priceTicks < _bestAskTicks)
                    _bestAskTicks = priceTicks;
            }
            else if (priceTicks == _bestAskTicks)
            {
                _bestAskTicks = ScanBestAskUp(idx);
            }
        }

        Volatile.Write(ref _seqVersion, v + 2);
    }

    /// <summary>
    /// Reads a symmetric DOM ladder centered on <paramref name="centerTicks"/> into <paramref name="dest"/>
    /// ordered from highest price (index 0) to lowest price (index dest.Length - 1).
    /// </summary>
    public bool TryReadLadder(
        long centerTicks,
        Span<DomRow> dest,
        out long bestBid,
        out long bestAsk) =>
        TryReadLadder(centerTicks, 1, dest, out bestBid, out bestAsk);

    public bool TryReadLadder(
        long centerTicks,
        int tickGrouping,
        Span<DomRow> dest,
        out long bestBid,
        out long bestAsk)
    {
        bestBid = 0;
        bestAsk = long.MaxValue;
        if (dest.IsEmpty)
            return true;

        int step = Math.Clamp(tickGrouping, 1, 10_000);
        long alignedCenter = step == 1 ? centerTicks : (centerTicks / step) * step;
        int halfLevels = dest.Length / 2;
        long topTicks = alignedCenter + (long)halfLevels * step;

        for (int attempt = 0; attempt < 256; attempt++)
        {
            int v1 = Volatile.Read(ref _seqVersion);
            if ((v1 & 1) != 0)
            {
                if (attempt > 16) Thread.Yield(); else Thread.SpinWait(4);
                continue;
            }

            long anchor = _anchorTicks;
            bestBid = _bestBidTicks;
            bestAsk = _bestAskTicks;

            for (int r = 0; r < dest.Length; r++)
            {
                long p = topTicks - (long)r * step;
                long b = 0;
                long a = 0;
                if (anchor != 0)
                {
                    long baseOff = p - anchor + HalfWindow;
                    if (step == 1)
                    {
                        if ((ulong)baseOff < WindowCapacity)
                        {
                            int idx = (int)baseOff;
                            b = _bids[idx];
                            a = _asks[idx];
                        }
                    }
                    else
                    {
                        int kStart = baseOff < 0 ? (int)(-baseOff) : 0;
                        int kEnd = (int)Math.Min(step, WindowCapacity - baseOff);
                        for (int k = kStart; k < kEnd; k++)
                        {
                            int idx = (int)(baseOff + k);
                            b += _bids[idx];
                            a += _asks[idx];
                        }
                    }
                }

                dest[r] = new DomRow
                {
                    PriceTicks = p,
                    BidLots = b,
                    AskLots = a,
                    CumulativeLots = 0,
                    AskCumulativeLots = 0
                };
            }

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _seqVersion) == v1)
            {
                ComputeCumulative(dest, bestBid, bestAsk, step);
                return true;
            }
            if (attempt > 16) Thread.Yield();
        }

        return false;
    }

    private static void ComputeCumulative(Span<DomRow> rows, long bestBid, long bestAsk, int step)
    {
        long bestBidBucket = bestBid > 0 ? (step == 1 ? bestBid : (bestBid / step) * step) : 0;
        long bestAskBucket = bestAsk != long.MaxValue ? (step == 1 ? bestAsk : (bestAsk / step) * step) : long.MaxValue;

        long cumAsk = 0;
        for (int i = rows.Length - 1; i >= 0; i--)
        {
            if (rows[i].AskLots > 0 && rows[i].PriceTicks >= bestAskBucket)
            {
                cumAsk += rows[i].AskLots;
                rows[i].AskCumulativeLots = cumAsk;
                if (rows[i].BidLots == 0)
                    rows[i].CumulativeLots = cumAsk;
            }
        }

        long cumBid = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            if (rows[i].BidLots > 0 && (bestBidBucket == 0 || rows[i].PriceTicks <= bestBidBucket))
            {
                cumBid += rows[i].BidLots;
                rows[i].CumulativeLots = cumBid;
            }
        }
    }

    private long ScanBestBidDown(int fromIdx)
    {
        for (int i = Math.Min(fromIdx, WindowCapacity - 1); i >= 0; i--)
        {
            if (_bids[i] > 0)
                return _anchorTicks + (i - HalfWindow);
        }
        return 0;
    }

    private long ScanBestAskUp(int fromIdx)
    {
        for (int i = Math.Max(0, fromIdx); i < WindowCapacity; i++)
        {
            if (_asks[i] > 0)
                return _anchorTicks + (i - HalfWindow);
        }
        return long.MaxValue;
    }

    private void Reanchor(long newAnchor)
    {
        long shift = newAnchor - _anchorTicks;
        if (shift >= WindowCapacity || shift <= -WindowCapacity)
        {
            Array.Clear(_bids);
            Array.Clear(_asks);
            _anchorTicks = newAnchor;
            _bestBidTicks = 0;
            _bestAskTicks = long.MaxValue;
            return;
        }

        int s = (int)shift;
        if (s > 0)
        {
            int keep = WindowCapacity - s;
            Array.Copy(_bids, s, _bids, 0, keep);
            Array.Copy(_asks, s, _asks, 0, keep);
            Array.Clear(_bids, keep, s);
            Array.Clear(_asks, keep, s);
        }
        else
        {
            int abs = -s;
            int keep = WindowCapacity - abs;
            Array.Copy(_bids, 0, _bids, abs, keep);
            Array.Copy(_asks, 0, _asks, abs, keep);
            Array.Clear(_bids, 0, abs);
            Array.Clear(_asks, 0, abs);
        }

        _anchorTicks = newAnchor;
    }
}
