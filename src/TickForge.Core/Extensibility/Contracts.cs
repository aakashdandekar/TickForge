using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Threading.Channels;
using TickForge.Core.Domain;
using TickForge.Core.Trading;

namespace TickForge.Core.Extensibility;

public readonly record struct ChartViewport(
    int StartIndex,
    int VisibleCount,
    long MinPriceTicks,
    long MaxPriceTicks,
    float WidthPx,
    float HeightPx,
    float VolumeAreaHeightPx,
    SymbolInfo Symbol,
    int LeftOffsetSlots = 0);

public interface IChartCanvas
{
    void DrawLine(float x1, float y1, float x2, float y2, uint argbColor, float strokeWidth = 1f);
    void DrawRect(float x, float y, float width, float height, uint argbColor, bool fill = true);
    void DrawText(string text, float x, float y, uint argbColor, float size = 11f);
}

public interface IVendor : IAsyncDisposable
{
    string Name { get; }
    Action<string>? Logger { get; set; }
    Action<int, double, long, long, long>? Ticker24hCallback { get => null; set { } }
    Action<int, BarRecord>? KlineCallback { get => null; set { } }
    TimeSpan CurrentTimeframe { get => TimeSpan.FromMinutes(1); set { } }
    Task ConnectAsync(CancellationToken ct);
    Task<BarRecord[]> LoadHistoryAsync(SymbolInfo symbol, TimeSpan timeframe, int limit, CancellationToken ct);
    Task SubscribeSymbolAsync(SymbolInfo symbol, ChannelWriter<TickEvent> writer, CancellationToken ct);
    Task<IReadOnlyList<SymbolInfo>> ResolveSymbolsAsync(IReadOnlyList<string> tickers, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SymbolInfo>>([]);
    Task<IReadOnlyList<SymbolInfo>> SearchSymbolsAsync(string query, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SymbolInfo>>([]);
}

public abstract class Indicator
{
    public bool Enabled { get; set; } = true;
    public abstract string Name { get; }
    protected SymbolInfo Symbol { get; private set; } = default!;

    public virtual void OnInit(SymbolInfo symbol) => Symbol = symbol;
    public abstract void OnUpdate(UpdateReason reason, ReadOnlySpan<BarRecord> bars);
    public abstract void OnPaint(IChartCanvas canvas, in ChartViewport viewport);
}

public abstract class Strategy
{
    public abstract string Name { get; }
    protected TradingEmulator Emulator { get; private set; } = default!;

    public virtual void OnInit(TradingEmulator emulator) => Emulator = emulator;
    public abstract void OnTick(in TickEvent tick, ReadOnlySpan<BarRecord> bars);
}

public sealed class EmaIndicator : Indicator
{
    private readonly int _period;
    private readonly uint _color;
    private double[] _values = new double[4096];
    private int _count;
    private int _seqVersion;

    public EmaIndicator(int period = 20, uint argbColor = 0xFF38BDF8)
    {
        _period = Math.Max(1, period);
        _color = argbColor;
    }

    public override string Name => $"EMA({_period})";

    public override void OnUpdate(UpdateReason reason, ReadOnlySpan<BarRecord> bars)
    {
        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);

        if (bars.IsEmpty)
        {
            _count = 0;
            Volatile.Write(ref _seqVersion, v + 2);
            return;
        }

        if (bars.Length > _values.Length)
        {
            var next = new double[Math.Max(bars.Length, _values.Length * 2)];
            Array.Copy(_values, next, _count);
            Volatile.Write(ref _values, next);
        }

        double k = 2.0 / (_period + 1);
        if (reason == UpdateReason.HistoricalLoaded || _count == 0)
        {
            _values[0] = bars[0].CloseTicks;
            for (int i = 1; i < bars.Length; i++)
                _values[i] = bars[i].CloseTicks * k + _values[i - 1] * (1.0 - k);
            _count = bars.Length;
        }
        else
        {
            int idx = bars.Length - 1;
            double prev = idx > 0 ? _values[idx - 1] : bars[0].CloseTicks;
            _values[idx] = bars[idx].CloseTicks * k + prev * (1.0 - k);
            _count = bars.Length;
        }

        Volatile.Write(ref _seqVersion, v + 2);
    }

    public override void OnPaint(IChartCanvas canvas, in ChartViewport viewport)
    {
        if (!Enabled || viewport.VisibleCount < 2 || viewport.MaxPriceTicks <= viewport.MinPriceTicks)
            return;

        Span<double> local = stackalloc double[400];
        int count = CopyRange(viewport.StartIndex, Math.Min(local.Length, viewport.VisibleCount), local, out _);
        if (count < 2) return;

        float slotW = viewport.WidthPx / Math.Max(1, viewport.VisibleCount);
        double priceRange = viewport.MaxPriceTicks - viewport.MinPriceTicks;

        for (int i = 1; i < count; i++)
        {
            float x1 = (i - 1 + viewport.LeftOffsetSlots + 0.5f) * slotW;
            float x2 = (i + viewport.LeftOffsetSlots + 0.5f) * slotW;
            float y1 = viewport.HeightPx - (float)((local[i - 1] - viewport.MinPriceTicks) / priceRange * viewport.HeightPx);
            float y2 = viewport.HeightPx - (float)((local[i] - viewport.MinPriceTicks) / priceRange * viewport.HeightPx);
            canvas.DrawLine(x1, y1, x2, y2, _color, 1.5f);
        }
    }

    private int CopyRange(int startIndex, int maxLen, Span<double> dest, out int totalCount)
    {
        totalCount = 0;
        for (int attempt = 0; attempt < 64; attempt++)
        {
            int v1 = Volatile.Read(ref _seqVersion);
            if ((v1 & 1) != 0)
            {
                Thread.SpinWait(4);
                continue;
            }
            double[] arr = Volatile.Read(ref _values);
            int c = _count;
            totalCount = c;
            int s = Math.Clamp(startIndex, 0, c);
            int avail = Math.Min(Math.Min(maxLen, dest.Length), c - s);
            if (avail > 0)
                arr.AsSpan(s, avail).CopyTo(dest);

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _seqVersion) == v1)
                return avail;
        }
        return 0;
    }
}

public sealed class VwapIndicator : Indicator
{
    private readonly uint _color;
    private double[] _values = new double[4096];
    private double _cumPv;
    private double _cumVol;
    private int _count;
    private int _seqVersion;

    public VwapIndicator(uint argbColor = 0xFFF59E0B) => _color = argbColor;
    public override string Name => "VWAP";

    public override void OnUpdate(UpdateReason reason, ReadOnlySpan<BarRecord> bars)
    {
        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);

        if (bars.IsEmpty)
        {
            _count = 0;
            _cumPv = 0;
            _cumVol = 0;
            Volatile.Write(ref _seqVersion, v + 2);
            return;
        }

        if (bars.Length > _values.Length)
        {
            var next = new double[Math.Max(bars.Length, _values.Length * 2)];
            Array.Copy(_values, next, _count);
            Volatile.Write(ref _values, next);
        }

        if (reason == UpdateReason.HistoricalLoaded || _count == 0)
        {
            _cumPv = 0;
            _cumVol = 0;
            for (int i = 0; i < bars.Length; i++)
            {
                double typical = (bars[i].HighTicks + bars[i].LowTicks + bars[i].CloseTicks) / 3.0;
                double vol = Math.Max(1.0, bars[i].VolumeLots);
                _cumPv += typical * vol;
                _cumVol += vol;
                _values[i] = _cumPv / _cumVol;
            }
            _count = bars.Length;
        }
        else
        {
            // Recompute cumulative prefix up to bars.Length - 1 only on new bar, then add current bar
            int last = bars.Length - 1;
            if (reason == UpdateReason.NewBar && last > 0)
            {
                double prevTyp = (bars[last - 1].HighTicks + bars[last - 1].LowTicks + bars[last - 1].CloseTicks) / 3.0;
                double prevVol = Math.Max(1.0, bars[last - 1].VolumeLots);
                _cumPv += prevTyp * prevVol;
                _cumVol += prevVol;
            }

            double curTyp = (bars[last].HighTicks + bars[last].LowTicks + bars[last].CloseTicks) / 3.0;
            double curVol = Math.Max(1.0, bars[last].VolumeLots);
            _values[last] = (_cumPv + curTyp * curVol) / Math.Max(1.0, _cumVol + curVol);
            _count = bars.Length;
        }

        Volatile.Write(ref _seqVersion, v + 2);
    }

    public override void OnPaint(IChartCanvas canvas, in ChartViewport viewport)
    {
        if (!Enabled || viewport.VisibleCount < 2 || viewport.MaxPriceTicks <= viewport.MinPriceTicks)
            return;

        Span<double> local = stackalloc double[400];
        int count = CopyRange(viewport.StartIndex, Math.Min(local.Length, viewport.VisibleCount), local);
        if (count < 2) return;

        float slotW = viewport.WidthPx / Math.Max(1, viewport.VisibleCount);
        double priceRange = viewport.MaxPriceTicks - viewport.MinPriceTicks;

        for (int i = 1; i < count; i++)
        {
            float x1 = (i - 1 + viewport.LeftOffsetSlots + 0.5f) * slotW;
            float x2 = (i + viewport.LeftOffsetSlots + 0.5f) * slotW;
            float y1 = viewport.HeightPx - (float)((local[i - 1] - viewport.MinPriceTicks) / priceRange * viewport.HeightPx);
            float y2 = viewport.HeightPx - (float)((local[i] - viewport.MinPriceTicks) / priceRange * viewport.HeightPx);
            canvas.DrawLine(x1, y1, x2, y2, _color, 1.4f);
        }
    }

    private int CopyRange(int startIndex, int maxLen, Span<double> dest)
    {
        for (int attempt = 0; attempt < 64; attempt++)
        {
            int v1 = Volatile.Read(ref _seqVersion);
            if ((v1 & 1) != 0)
            {
                Thread.SpinWait(4);
                continue;
            }
            double[] arr = Volatile.Read(ref _values);
            int c = _count;
            int s = Math.Clamp(startIndex, 0, c);
            int avail = Math.Min(Math.Min(maxLen, dest.Length), c - s);
            if (avail > 0) arr.AsSpan(s, avail).CopyTo(dest);

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _seqVersion) == v1)
                return avail;
        }
        return 0;
    }
}

public sealed class CvdIndicator : Indicator
{
    private readonly uint _color;
    private long[] _values = new long[4096];
    private long _baseCvd;
    private int _count;
    private int _seqVersion;

    public CvdIndicator(uint argbColor = 0xFFA855F7) => _color = argbColor;
    public override string Name => "CVD";

    public override void OnUpdate(UpdateReason reason, ReadOnlySpan<BarRecord> bars)
    {
        int v = _seqVersion;
        Volatile.Write(ref _seqVersion, v + 1);

        if (bars.IsEmpty)
        {
            _count = 0;
            _baseCvd = 0;
            Volatile.Write(ref _seqVersion, v + 2);
            return;
        }

        if (bars.Length > _values.Length)
        {
            var next = new long[Math.Max(bars.Length, _values.Length * 2)];
            Array.Copy(_values, next, _count);
            Volatile.Write(ref _values, next);
        }

        if (reason == UpdateReason.HistoricalLoaded || _count == 0)
        {
            long acc = 0;
            for (int i = 0; i < bars.Length; i++)
            {
                acc += bars[i].DeltaLots;
                _values[i] = acc;
            }
            _baseCvd = bars.Length > 1 ? _values[bars.Length - 2] : 0;
            _count = bars.Length;
        }
        else
        {
            int last = bars.Length - 1;
            if (reason == UpdateReason.NewBar && last > 0)
                _baseCvd = _values[last - 1];
            _values[last] = _baseCvd + bars[last].DeltaLots;
            _count = bars.Length;
        }

        Volatile.Write(ref _seqVersion, v + 2);
    }

    public override void OnPaint(IChartCanvas canvas, in ChartViewport viewport)
    {
        if (!Enabled || viewport.VisibleCount < 2 || viewport.VolumeAreaHeightPx < 10f)
            return;

        Span<long> local = stackalloc long[400];
        int count = CopyRange(viewport.StartIndex, Math.Min(local.Length, viewport.VisibleCount), local);
        if (count < 2) return;

        long minV = long.MaxValue, maxV = long.MinValue;
        for (int i = 0; i < count; i++)
        {
            if (local[i] < minV) minV = local[i];
            if (local[i] > maxV) maxV = local[i];
        }
        double range = Math.Max(1.0, maxV - minV);
        float topY = viewport.HeightPx + 4f;
        float bandH = viewport.VolumeAreaHeightPx - 8f;
        float slotW = viewport.WidthPx / Math.Max(1, viewport.VisibleCount);

        for (int i = 1; i < count; i++)
        {
            float x1 = (i - 1 + viewport.LeftOffsetSlots + 0.5f) * slotW;
            float x2 = (i + viewport.LeftOffsetSlots + 0.5f) * slotW;
            float y1 = topY + bandH - (float)((local[i - 1] - minV) / range * bandH);
            float y2 = topY + bandH - (float)((local[i] - minV) / range * bandH);
            canvas.DrawLine(x1, y1, x2, y2, _color, 1.4f);
        }
    }

    private int CopyRange(int startIndex, int maxLen, Span<long> dest)
    {
        for (int attempt = 0; attempt < 64; attempt++)
        {
            int v1 = Volatile.Read(ref _seqVersion);
            if ((v1 & 1) != 0)
            {
                Thread.SpinWait(4);
                continue;
            }
            long[] arr = Volatile.Read(ref _values);
            int c = _count;
            int s = Math.Clamp(startIndex, 0, c);
            int avail = Math.Min(Math.Min(maxLen, dest.Length), c - s);
            if (avail > 0) arr.AsSpan(s, avail).CopyTo(dest);

            Thread.MemoryBarrier();
            if (Volatile.Read(ref _seqVersion) == v1)
                return avail;
        }
        return 0;
    }
}

/// <summary>
/// Security-gated AssemblyLoadContext plugin scanner: requires explicit SHA-256 allowlist,
/// scans top-level directory only, and rejects symlinks.
/// </summary>
public static class PluginLoader
{
    public static IReadOnlyList<T> LoadFromDirectory<T>(string directoryPath, IReadOnlySet<string> sha256Allowlist) where T : class
    {
        var results = new List<T>();
        if (sha256Allowlist.Count == 0)
            return results;

        var dirInfo = new DirectoryInfo(directoryPath);
        if (!dirInfo.Exists || dirInfo.LinkTarget is not null)
            return results;

        string rootFull = Path.GetFullPath(directoryPath);
        foreach (string dll in Directory.EnumerateFiles(rootFull, "*.dll", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var fi = new FileInfo(dll);
                if (fi.LinkTarget is not null)
                    continue;

                byte[] bytes;
                using (var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length > 16 * 1024 * 1024)
                        continue;
                    bytes = new byte[fs.Length];
                    fs.ReadExactly(bytes);
                }

                string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (!sha256Allowlist.Contains(hash))
                    continue;

                // Load directly from verified in-memory bytes to eliminate disk TOCTOU swaps
                var alc = new PluginLoadContext(fi.FullName);
                using var ms = new MemoryStream(bytes, writable: false);
                Assembly asm = alc.LoadFromStream(ms);
                foreach (Type t in asm.GetExportedTypes())
                {
                    if (!t.IsAbstract && typeof(T).IsAssignableFrom(t) &&
                        Activator.CreateInstance(t) is T instance)
                    {
                        results.Add(instance);
                    }
                }
            }
            catch
            {
                // Skip invalid plugin DLLs
            }
        }

        return results;
    }

    private sealed class PluginLoadContext(string pluginPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _resolver = new(pluginPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is not null ? LoadFromAssemblyPath(path) : null;
        }
    }
}
