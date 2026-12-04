using System.Runtime.CompilerServices;
using TickForge.Core.Domain;

namespace TickForge.Core.Engine;

/// <summary>
/// Contiguous cache-aligned OHLCV + Delta bar buffer, session volume profile, and zero-alloc Footprint cluster ring.
/// </summary>
public sealed class BarSeriesBuffer
{
    private const int ProfileBuckets = 16384;
    private const int ProfileHalf = ProfileBuckets / 2;

    public const int MaxFootprintBars = 128;
    public const int MaxFootprintLevels = 128;
    private const int FpHalf = MaxFootprintLevels / 2;

    private BarRecord[] _bars;
    private int _count;
    private long _timeframeNs;

    // Flat session volume profile around _profileAnchorTicks
    private readonly long[] _profileVolume = new long[ProfileBuckets];
    private readonly long[] _profileDelta = new long[ProfileBuckets];
    private long _profileAnchorTicks;
    private long _profileMinTicks = long.MaxValue;
    private long _profileMaxTicks = long.MinValue;

    // Pre-allocated ring of recent bar footprints (Bid x Ask per price level)
    private readonly long[] _fpAnchors = new long[MaxFootprintBars];
    private readonly long[] _fpBids = new long[MaxFootprintBars * MaxFootprintLevels];
    private readonly long[] _fpAsks = new long[MaxFootprintBars * MaxFootprintLevels];

    private int _seqVersion;

    public BarSeriesBuffer(TimeSpan timeframe, int initialCapacity = 4096)
    {
        _timeframeNs = timeframe.Ticks * 100L;
        _bars = new BarRecord[initialCapacity];
    }

    public int Count => Volatile.Read(ref _count);
    public long TimeframeNs => _timeframeNs;

    public void SetTimeframe(TimeSpan timeframe)
    {
        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);
        _timeframeNs = timeframe.Ticks * 100L;
        _count = 0;
        Array.Clear(_fpAnchors);
        Volatile.Write(ref _seqVersion, v + 2);
    }

    public void LoadHistorical(ReadOnlySpan<BarRecord> bars)
    {
        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);

        if (bars.Length > _bars.Length)
        {
            int cap = Math.Max(bars.Length, _bars.Length * 2);
            _bars = new BarRecord[cap];
        }

        bars.CopyTo(_bars);
        _count = bars.Length;
        Array.Clear(_profileVolume);
        Array.Clear(_profileDelta);
        Array.Clear(_fpAnchors);
        _profileAnchorTicks = bars.Length > 0 ? bars[^1].CloseTicks : 0;
        _profileMinTicks = long.MaxValue;
        _profileMaxTicks = long.MinValue;

        for (int i = 0; i < bars.Length; i++)
            AccumulateProfile(bars[i].CloseTicks, bars[i].VolumeLots, bars[i].DeltaLots);

        Volatile.Write(ref _seqVersion, v + 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool ApplyTrade(long timestampNs, long priceTicks, long sizeLots, Side aggressor)
    {
        long bucketTime = timestampNs >= 0
            ? timestampNs - (timestampNs % _timeframeNs)
            : 0;
        long signedDelta = aggressor == Side.Buy ? sizeLots : aggressor == Side.Sell ? -sizeLots : 0;

        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);

        bool newBar = false;
        int c = _count;
        int barIdx;
        if (c == 0 || _bars[c - 1].OpenTimeNs < bucketTime)
        {
            if (c == _bars.Length)
            {
                var next = new BarRecord[_bars.Length * 2];
                Array.Copy(_bars, next, c);
                Volatile.Write(ref _bars, next);
            }

            _bars[c] = new BarRecord
            {
                OpenTimeNs = bucketTime,
                OpenTicks = priceTicks,
                HighTicks = priceTicks,
                LowTicks = priceTicks,
                CloseTicks = priceTicks,
                VolumeLots = sizeLots,
                DeltaLots = signedDelta
            };
            barIdx = c;
            _count = c + 1;
            newBar = true;

            int slot = barIdx & (MaxFootprintBars - 1);
            int baseOff = slot * MaxFootprintLevels;
            Array.Clear(_fpBids, baseOff, MaxFootprintLevels);
            Array.Clear(_fpAsks, baseOff, MaxFootprintLevels);
            _fpAnchors[slot] = priceTicks;
        }
        else
        {
            barIdx = c - 1;
            ref BarRecord bar = ref _bars[barIdx];
            if (priceTicks > bar.HighTicks) bar.HighTicks = priceTicks;
            if (priceTicks < bar.LowTicks) bar.LowTicks = priceTicks;
            bar.CloseTicks = priceTicks;
            bar.VolumeLots += sizeLots;
            bar.DeltaLots += signedDelta;
        }

        AccumulateFootprint(barIdx, priceTicks, sizeLots, aggressor);
        AccumulateProfile(priceTicks, sizeLots, signedDelta);

        Volatile.Write(ref _seqVersion, v + 2);
        return newBar;
    }

    /// <summary>
    /// Reconciles the current exchange kline OHLCV + taker-buy delta without disturbing live trade price progression.
    /// </summary>
    public bool ApplyKline(long openTimeNs, long openTicks, long highTicks, long lowTicks, long closeTicks, long volumeLots, long deltaLots)
    {
        if (openTimeNs <= 0 || closeTicks <= 0) return false;
        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);

        bool newBar = false;
        int c = _count;
        if (c == 0 || _bars[c - 1].OpenTimeNs < openTimeNs)
        {
            if (c == _bars.Length)
            {
                var next = new BarRecord[_bars.Length * 2];
                Array.Copy(_bars, next, c);
                Volatile.Write(ref _bars, next);
            }
            _bars[c] = new BarRecord
            {
                OpenTimeNs = openTimeNs,
                OpenTicks = openTicks,
                HighTicks = highTicks,
                LowTicks = lowTicks,
                CloseTicks = closeTicks,
                VolumeLots = volumeLots,
                DeltaLots = deltaLots
            };
            _count = c + 1;
            newBar = true;
            int slot = c & (MaxFootprintBars - 1);
            int baseOff = slot * MaxFootprintLevels;
            Array.Clear(_fpBids, baseOff, MaxFootprintLevels);
            Array.Clear(_fpAsks, baseOff, MaxFootprintLevels);
            _fpAnchors[slot] = closeTicks;
        }
        else if (_bars[c - 1].OpenTimeNs == openTimeNs)
        {
            ref BarRecord bar = ref _bars[c - 1];
            if (openTicks > 0) bar.OpenTicks = openTicks;
            if (highTicks > bar.HighTicks) bar.HighTicks = highTicks;
            if (lowTicks > 0 && lowTicks < bar.LowTicks) bar.LowTicks = lowTicks;
            if (volumeLots > bar.VolumeLots)
            {
                bar.CloseTicks = closeTicks;
                bar.VolumeLots = volumeLots;
                bar.DeltaLots = deltaLots;
            }
        }

        Volatile.Write(ref _seqVersion, v + 2);
        return newBar;
    }

    /// <summary>
    /// Direct ReadOnlySpan access for single-writer callers (indicators/strategies on MarketEngine thread).
    /// </summary>
    public ReadOnlySpan<BarRecord> UnsafeSpan => _bars.AsSpan(0, _count);

    public int CopyVisible(int startIndex, Span<BarRecord> dest, out int totalCount)
    {
        totalCount = 0;
        for (int attempt = 0; attempt < 256; attempt++)
        {
            int v1 = Volatile.Read(ref _seqVersion);
            if ((v1 & 1) != 0)
            {
                if (attempt > 16) Thread.Yield(); else Thread.SpinWait(4);
                continue;
            }

            BarRecord[] arr = Volatile.Read(ref _bars);
            int c = _count;
            totalCount = c;

            int s = Math.Clamp(startIndex, 0, c);
            int avail = Math.Min(dest.Length, c - s);
            if (avail > 0)
                arr.AsSpan(s, avail).CopyTo(dest);

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _seqVersion) == v1)
                return avail;
            if (attempt > 16) Thread.Yield();
        }

        return 0;
    }

    public int CopyBarFootprint(int globalBarIndex, Span<FootprintCell> dest)
    {
        if (dest.IsEmpty || globalBarIndex < 0)
            return 0;

        for (int attempt = 0; attempt < 256; attempt++)
        {
            int v1 = Volatile.Read(ref _seqVersion);
            if ((v1 & 1) != 0)
            {
                if (attempt > 16) Thread.Yield(); else Thread.SpinWait(4);
                continue;
            }

            int written = 0;
            int c = _count;
            if (globalBarIndex < c && globalBarIndex >= c - MaxFootprintBars)
            {
                int slot = globalBarIndex & (MaxFootprintBars - 1);
                long anchor = _fpAnchors[slot];
                if (anchor != 0)
                {
                    int baseOff = slot * MaxFootprintLevels;
                    for (int i = 0; i < MaxFootprintLevels && written < dest.Length; i++)
                    {
                        long b = _fpBids[baseOff + i];
                        long a = _fpAsks[baseOff + i];
                        if (b > 0 || a > 0)
                        {
                            dest[written++] = new FootprintCell
                            {
                                PriceTicks = anchor + (i - FpHalf),
                                BidLots = b,
                                AskLots = a
                            };
                        }
                    }
                }
            }

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _seqVersion) == v1)
                return written;
            if (attempt > 16) Thread.Yield();
        }

        return 0;
    }

    public int CopyVolumeProfile(long minTicks, long maxTicks, Span<VolumeProfileBin> dest) =>
        CopyVolumeProfile(minTicks, maxTicks, dest, out _);

    public int CopyVolumeProfile(long minTicks, long maxTicks, Span<VolumeProfileBin> dest, out long pocPriceTicks)
    {
        pocPriceTicks = 0;
        if (dest.IsEmpty || maxTicks <= minTicks) return 0;

        Span<long> binVol = stackalloc long[128];
        Span<long> binDel = stackalloc long[128];

        for (int attempt = 0; attempt < 256; attempt++)
        {
            int v1 = Volatile.Read(ref _seqVersion);
            if ((v1 & 1) != 0)
            {
                if (attempt > 16) Thread.Yield(); else Thread.SpinWait(4);
                continue;
            }

            int written = 0;
            long bestVol = -1;
            long bestPoc = 0;
            long span = Math.Max(1, maxTicks - minTicks + 1);
            bool fitsFlatWindow = _profileAnchorTicks != 0
                && _profileMaxTicks >= _profileMinTicks
                && minTicks >= _profileAnchorTicks - ProfileHalf
                && maxTicks < _profileAnchorTicks + ProfileHalf;

            if (fitsFlatWindow)
            {
                long lo = Math.Max(minTicks, _profileMinTicks);
                long hi = Math.Min(maxTicks, _profileMaxTicks);
                long activeSpan = Math.Max(1, hi - lo + 1);
                long step = Math.Max(1, (activeSpan + dest.Length - 1) / dest.Length);

                for (long p = lo; p <= hi && written < dest.Length; p += step)
                {
                    long vol = 0, del = 0;
                    long end = Math.Min(hi, p + step - 1);
                    for (long q = p; q <= end; q++)
                    {
                        long off = q - _profileAnchorTicks + ProfileHalf;
                        if ((ulong)off < ProfileBuckets)
                        {
                            int idx = (int)off;
                            vol += _profileVolume[idx];
                            del += _profileDelta[idx];
                        }
                    }

                    if (vol > 0)
                    {
                        long binPrice = p + step / 2;
                        dest[written++] = new VolumeProfileBin { PriceTicks = binPrice, VolumeLots = vol, DeltaLots = del };
                        if (vol > bestVol) { bestVol = vol; bestPoc = binPrice; }
                    }
                }
            }
            else if (_count > 0)
            {
                // Fallback for wide price spans (> ProfileBuckets): zero-alloc bin aggregation over _bars
                int useBins = Math.Min(binVol.Length, dest.Length);
                binVol[..useBins].Clear();
                binDel[..useBins].Clear();
                long step = Math.Max(1, (span + useBins - 1) / useBins);

                BarRecord[] arr = Volatile.Read(ref _bars);
                int c = _count;
                for (int i = 0; i < c; i++)
                {
                    long typ = (arr[i].HighTicks + arr[i].LowTicks + arr[i].CloseTicks) / 3;
                    if (typ < minTicks || typ > maxTicks || arr[i].VolumeLots <= 0) continue;
                    int bi = Math.Clamp((int)((typ - minTicks) / step), 0, useBins - 1);
                    binVol[bi] += arr[i].VolumeLots;
                    binDel[bi] += arr[i].DeltaLots;
                }

                for (int bi = 0; bi < useBins; bi++)
                {
                    if (binVol[bi] <= 0) continue;
                    long binPrice = minTicks + bi * step + step / 2;
                    dest[written++] = new VolumeProfileBin { PriceTicks = binPrice, VolumeLots = binVol[bi], DeltaLots = binDel[bi] };
                    if (binVol[bi] > bestVol) { bestVol = binVol[bi]; bestPoc = binPrice; }
                }
            }

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _seqVersion) == v1)
            {
                pocPriceTicks = bestPoc;
                return written;
            }
            if (attempt > 16) Thread.Yield();
        }

        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AccumulateFootprint(int barIdx, long priceTicks, long sizeLots, Side aggressor)
    {
        int slot = barIdx & (MaxFootprintBars - 1);
        long anchor = _fpAnchors[slot];
        if (anchor == 0)
        {
            _fpAnchors[slot] = priceTicks;
            anchor = priceTicks;
        }

        long off = priceTicks - anchor + FpHalf;
        if ((ulong)off < MaxFootprintLevels)
        {
            int idx = slot * MaxFootprintLevels + (int)off;
            if (aggressor == Side.Sell)
                _fpBids[idx] += sizeLots;
            else
                _fpAsks[idx] += sizeLots;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AccumulateProfile(long priceTicks, long sizeLots, long signedDelta)
    {
        if (_profileAnchorTicks == 0)
            _profileAnchorTicks = priceTicks;

        long off = priceTicks - _profileAnchorTicks + ProfileHalf;
        if ((ulong)off < ProfileBuckets)
        {
            int idx = (int)off;
            _profileVolume[idx] += sizeLots;
            _profileDelta[idx] += signedDelta;
            if (priceTicks < _profileMinTicks) _profileMinTicks = priceTicks;
            if (priceTicks > _profileMaxTicks) _profileMaxTicks = priceTicks;
        }
    }
}
