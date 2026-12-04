using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using TickForge.Core.Domain;
using TickForge.Core.Engine;
using TickForge.Core.Extensibility;
using TickForge.Core.Trading;
using SkiaSharp;

namespace TickForge.App.Rendering;

/// <summary>
/// GPU-accelerated Skia chart: Candlestick / OHLC Bar / Footprint, Volume Profile + POC,
/// live Bid/Ask lines, bar countdown, OHLCV+Delta HUD, Price Alerts, and Shift+Drag Crosshair Ruler.
/// </summary>
public sealed class SkiaChartControl : Control
{
    private readonly MarketEngine _engine;
    private readonly SKPaint _paint = new() { IsAntialias = true };
    private readonly SKFont _font = new(SKTypeface.Default, 11f);
    private readonly SKFont _smallFont = new(SKTypeface.Default, 9.5f);
    private readonly SkiaChartCanvas _indicatorCanvas = new();

    private int _symbolId;
    private int _visibleCount = 96;
    private int _rightOffsetBars;
    private Point? _pointerPos;
    private Point? _dragStart;
    private Point? _rulerStart;
    private int _dragStartOffset;

    public ChartStyle Style { get; set; } = ChartStyle.Candles;
    public bool ShowFootprint
    {
        get => Style == ChartStyle.Footprint;
        set => Style = value ? ChartStyle.Footprint : ChartStyle.Candles;
    }

    public SkiaChartControl(MarketEngine engine, int initialSymbolId)
    {
        _engine = engine;
        _symbolId = initialSymbolId;
        ClipToBounds = true;
    }

    public void SetSymbol(int symbolId)
    {
        _symbolId = symbolId;
        _rightOffsetBars = 0;
        _rulerStart = null;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _paint.Dispose();
        _font.Dispose();
        _smallFont.Dispose();
        _indicatorCanvas.Dispose();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        int step = Math.Max(2, _visibleCount / 10);
        _visibleCount = Math.Clamp(_visibleCount + (e.Delta.Y > 0 ? -step : step), 14, 400);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!_engine.TryGetSymbol(_symbolId, out var ctx) || ctx is null) return;

        var props = e.GetCurrentPoint(this).Properties;
        Point pt = e.GetPosition(this);

        if (props.IsRightButtonPressed && Bounds.Height > 60 && Bounds.Width > 120)
        {
            float plotW = (float)Bounds.Width - 88f;
            float plotH = (float)Bounds.Height - 22f - (float)Bounds.Height * 0.16f;
            if (pt.X <= plotW && pt.Y <= plotH && ComputePriceBounds(ctx, out long minP, out long maxP))
            {
                double priceRange = Math.Max(1, maxP - minP);
                long clickedPrice = maxP - (long)(pt.Y / plotH * priceRange);

                // Remove existing alert near click or toggle new alert cleanly
                Span<PriceAlert> existing = stackalloc PriceAlert[16];
                int aCount = _engine.Emulator.CopyPriceAlerts(_symbolId, existing);
                long tol = Math.Max(2, (long)(priceRange * 8.0 / Math.Max(1, plotH)));
                for (int i = 0; i < aCount; i++)
                {
                    if (Math.Abs(existing[i].TargetPriceTicks - clickedPrice) <= tol)
                    {
                        _engine.Emulator.RemovePriceAlert(existing[i].AlertId);
                        _engine.Log($"Removed alert @ {FixedPointParser.FormatPrice(existing[i].TargetPriceTicks, ctx.Info)}");
                        InvalidateVisual();
                        return;
                    }
                }

                var alert = _engine.Emulator.AddPriceAlert(_symbolId, clickedPrice, ctx.LastPriceTicks);
                _engine.Log($"Set Price Alert @ {FixedPointParser.FormatPrice(alert.TargetPriceTicks, ctx.Info)}");
                InvalidateVisual();
            }
            return;
        }

        if (props.IsMiddleButtonPressed || (props.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
        {
            _rulerStart = pt;
            _dragStart = null;
            InvalidateVisual();
        }
        else if (props.IsLeftButtonPressed)
        {
            _dragStart = pt;
            _dragStartOffset = _rightOffsetBars;
            _rulerStart = null;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _pointerPos = e.GetPosition(this);
        if (_dragStart is { } start && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && _rulerStart is null)
        {
            double dx = _pointerPos.Value.X - start.X;
            double plotW = Math.Max(100, Bounds.Width - 88);
            int barDelta = (int)(dx / (plotW / _visibleCount));
            int maxOffset = _engine.TryGetSymbol(_symbolId, out var ctx) && ctx is not null
                ? Math.Max(0, ctx.Bars.Count - 5)
                : 0;
            _rightOffsetBars = Math.Clamp(_dragStartOffset + barDelta, 0, maxOffset);
        }
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragStart = null;
        if (_rulerStart is not null && !e.KeyModifiers.HasFlag(KeyModifiers.Shift) && !e.GetCurrentPoint(this).Properties.IsMiddleButtonPressed)
        {
            _rulerStart = null;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _pointerPos = null;
        InvalidateVisual();
    }

    private bool ComputePriceBounds(SymbolContext ctx, out long minP, out long maxP)
    {
        minP = 0; maxP = 0;
        int rightMargin = _rightOffsetBars == 0 ? Math.Min(6, Math.Max(2, _visibleCount / 14)) : 0;
        int slotsForBars = Math.Max(1, _visibleCount - rightMargin);
        Span<BarRecord> bars = stackalloc BarRecord[Math.Min(400, slotsForBars)];
        int total = ctx.Bars.Count;
        int clampedOffset = Math.Clamp(_rightOffsetBars, 0, Math.Max(0, total - 1));
        int endIdx = Math.Max(0, total - clampedOffset);
        int startIdx = Math.Max(0, endIdx - bars.Length);
        int count = ctx.Bars.CopyVisible(startIdx, bars, out _);
        if (count <= 0) return false;

        minP = long.MaxValue;
        maxP = long.MinValue;
        for (int i = 0; i < count; i++)
        {
            if (bars[i].LowTicks < minP) minP = bars[i].LowTicks;
            if (bars[i].HighTicks > maxP) maxP = bars[i].HighTicks;
        }
        long pad = Math.Max(2, (maxP - minP) / 14);
        minP -= pad;
        maxP += pad;
        return maxP > minP;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!_engine.TryGetSymbol(_symbolId, out var ctx) || ctx is null)
            return;

        context.Custom(new ChartDrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            ctx,
            _engine.Emulator,
            _paint,
            _font,
            _smallFont,
            _indicatorCanvas,
            _visibleCount,
            _rightOffsetBars,
            Style,
            _pointerPos,
            _rulerStart));
    }

    private sealed class ChartDrawOp(
        Rect bounds,
        SymbolContext ctx,
        TradingEmulator emulator,
        SKPaint paint,
        SKFont font,
        SKFont smallFont,
        SkiaChartCanvas indicatorCanvas,
        int visibleCount,
        int rightOffsetBars,
        ChartStyle style,
        Point? pointer,
        Point? rulerStart) : ICustomDrawOperation
    {
        private static readonly SKColor BgColor = new(0xFF0B0F17);
        private static readonly SKColor GridColor = new(0xFF1A2232);
        private static readonly SKColor BullColor = new(0xFF22C55E);
        private static readonly SKColor BearColor = new(0xFFEF4444);
        private static readonly SKColor ProfileColor = new(0x5538BDF8);
        private static readonly SKColor PocColor = new(0xAA06B6D4);
        private static readonly SKColor TextColor = new(0xFF94A3B8);

        public Rect Bounds => bounds;
        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature(typeof(ISkiaSharpApiLeaseFeature)) is not ISkiaSharpApiLeaseFeature leaseFeature)
                return;

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            float w = (float)bounds.Width;
            float h = (float)bounds.Height;
            if (w < 40 || h < 40) return;

            indicatorCanvas.Bind(canvas);
            canvas.Clear(BgColor);

            float axisW = 88f;
            float footerH = 22f;
            float volH = h * 0.16f;
            float plotW = w - axisW;
            float plotH = h - footerH - volH;

            int rightMargin = rightOffsetBars == 0 ? Math.Min(6, Math.Max(2, visibleCount / 14)) : 0;
            int slotsForBars = Math.Max(1, visibleCount - rightMargin);
            Span<BarRecord> bars = stackalloc BarRecord[Math.Min(400, slotsForBars)];

            int total = ctx.Bars.Count;
            int clampedOffset = Math.Clamp(rightOffsetBars, 0, Math.Max(0, total - 1));
            int endIdx = Math.Max(0, total - clampedOffset);
            int startIdx = Math.Max(0, endIdx - bars.Length);
            int count = ctx.Bars.CopyVisible(startIdx, bars, out _);
            if (count <= 0)
            {
                paint.Color = TextColor;
                paint.Style = SKPaintStyle.Fill;
                paint.TextAlign = SKTextAlign.Left;
                canvas.DrawText($"Loading {ctx.Info.Ticker} candles...", 20, 32, font, paint);
                return;
            }

            // Anchor candles cleanly to the right near price axis even when count < slotsForBars
            int leftOffsetSlots = Math.Max(0, slotsForBars - count);

            long minP = long.MaxValue, maxP = long.MinValue, maxVol = 1;
            for (int i = 0; i < count; i++)
            {
                if (bars[i].LowTicks < minP) minP = bars[i].LowTicks;
                if (bars[i].HighTicks > maxP) maxP = bars[i].HighTicks;
                if (bars[i].VolumeLots > maxVol) maxVol = bars[i].VolumeLots;
            }

            long pad = Math.Max(2, (maxP - minP) / 14);
            minP -= pad;
            maxP += pad;
            double priceRange = Math.Max(1, maxP - minP);
            SymbolInfo sym = ctx.Info;

            // Grid & right price scale
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 1f;
            for (int g = 1; g <= 6; g++)
            {
                float y = plotH * g / 7f;
                paint.Color = GridColor;
                canvas.DrawLine(0, y, plotW, y, paint);

                long tickVal = maxP - (long)(priceRange * g / 7.0);
                paint.Color = TextColor;
                paint.Style = SKPaintStyle.Fill;
                paint.TextAlign = SKTextAlign.Left;
                canvas.DrawText(FixedPointParser.FormatPrice(tickVal, sym), plotW + 6, y + 4, font, paint);
                paint.Style = SKPaintStyle.Stroke;
            }

            // Right-margin Volume Profile + POC highlight line
            Span<VolumeProfileBin> vp = stackalloc VolumeProfileBin[56];
            int vpCount = ctx.Bars.CopyVolumeProfile(minP, maxP, vp, out long pocPrice);
            if (vpCount > 0)
            {
                long maxVp = 1;
                for (int i = 0; i < vpCount; i++)
                    if (vp[i].VolumeLots > maxVp) maxVp = vp[i].VolumeLots;

                float barH = Math.Max(2f, plotH / vpCount * 0.85f);
                paint.Style = SKPaintStyle.Fill;
                for (int i = 0; i < vpCount; i++)
                {
                    float y = plotH - (float)((vp[i].PriceTicks - minP) / priceRange * plotH);
                    float bw = (float)vp[i].VolumeLots / maxVp * (plotW * 0.16f);
                    paint.Color = vp[i].PriceTicks == pocPrice ? PocColor : ProfileColor;
                    canvas.DrawRect(plotW - bw, y - barH * 0.5f, bw, barH, paint);
                }

                if (pocPrice > minP && pocPrice < maxP)
                {
                    float pocY = plotH - (float)((pocPrice - minP) / priceRange * plotH);
                    paint.Style = SKPaintStyle.Stroke;
                    paint.Color = new SKColor(0x5506B6D4);
                    canvas.DrawLine(0, pocY, plotW, pocY, paint);
                }
            }

            // Candlesticks / OHLC Bars / Footprint clusters + volume histogram
            float slotW = plotW / Math.Max(1, visibleCount);
            float candleW = Math.Max(1.5f, slotW * 0.68f);
            bool renderFootprint = style == ChartStyle.Footprint && visibleCount <= 40 && slotW >= 22f;
            Span<FootprintCell> fpCells = stackalloc FootprintCell[64];

            int timeStep = Math.Max(1, count / 6);
            for (int i = 0; i < count; i++)
            {
                ref readonly BarRecord b = ref bars[i];
                float cx = (i + leftOffsetSlots + 0.5f) * slotW;
                float yO = plotH - (float)((b.OpenTicks - minP) / priceRange * plotH);
                float yC = plotH - (float)((b.CloseTicks - minP) / priceRange * plotH);
                float yH = plotH - (float)((b.HighTicks - minP) / priceRange * plotH);
                float yL = plotH - (float)((b.LowTicks - minP) / priceRange * plotH);

                SKColor col = b.CloseTicks >= b.OpenTicks ? BullColor : BearColor;
                paint.Color = col;
                paint.Style = SKPaintStyle.Stroke;
                paint.StrokeWidth = 1f;
                canvas.DrawLine(cx, yH, cx, yL, paint);

                float top = Math.Min(yO, yC);
                float bodyH = Math.Max(1.5f, Math.Abs(yC - yO));

                if (renderFootprint)
                {
                    paint.Style = SKPaintStyle.Stroke;
                    canvas.DrawRect(cx - candleW * 0.5f, top, candleW, bodyH, paint);

                    int fpCount = ctx.Bars.CopyBarFootprint(startIdx + i, fpCells);
                    paint.Style = SKPaintStyle.Fill;
                    for (int f = 0; f < fpCount; f++)
                    {
                        ref readonly FootprintCell cell = ref fpCells[f];
                        float cy = plotH - (float)((cell.PriceTicks - minP) / priceRange * plotH);
                        if (cy < 18 || cy > plotH - 6) continue;

                        bool askImb = cell.AskLots >= cell.BidLots * 3 && cell.AskLots > 0;
                        bool bidImb = cell.BidLots >= cell.AskLots * 3 && cell.BidLots > 0;
                        paint.Color = askImb ? BullColor : bidImb ? BearColor : TextColor;
                        paint.TextAlign = SKTextAlign.Center;
                        canvas.DrawText($"{FixedPointParser.FormatSize(cell.BidLots, sym)}x{FixedPointParser.FormatSize(cell.AskLots, sym)}", cx, cy, smallFont, paint);
                    }
                }
                else if (style == ChartStyle.Bars)
                {
                    float tickW = Math.Max(2f, candleW * 0.45f);
                    paint.StrokeWidth = 1.4f;
                    canvas.DrawLine(cx - tickW, yO, cx, yO, paint);
                    canvas.DrawLine(cx, yC, cx + tickW, yC, paint);
                    paint.StrokeWidth = 1f;
                }
                else
                {
                    paint.Style = SKPaintStyle.Fill;
                    canvas.DrawRect(cx - candleW * 0.5f, top, candleW, bodyH, paint);
                }

                // Volume histogram
                paint.Style = SKPaintStyle.Fill;
                float vh = (float)b.VolumeLots / maxVol * (volH - 6f);
                paint.Color = col.WithAlpha(140);
                canvas.DrawRect(cx - candleW * 0.5f, plotH + volH - vh, candleW, vh, paint);

                if (i % timeStep == 0 && b.OpenTimeNs > 0)
                {
                    long ms = b.OpenTimeNs / 1_000_000L;
                    if (ms > 0)
                    {
                        var dt = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
                        paint.Color = TextColor;
                        paint.TextAlign = SKTextAlign.Center;
                        canvas.DrawText(dt.ToString("HH:mm"), cx, h - 6f, font, paint);
                    }
                }
            }

            // Active Indicators (EMA, VWAP, CVD) shifted identically by leftOffsetSlots
            var viewport = new ChartViewport(startIdx, visibleCount, minP, maxP, plotW, plotH, volH, sym, leftOffsetSlots);
            for (int i = 0; i < ctx.Indicators.Count; i++)
                ctx.Indicators[i].OnPaint(indicatorCanvas, in viewport);

            // Live Best Bid / Best Ask lines
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = 1f;
            long bestBid = ctx.OrderBook.BestBidTicks;
            long bestAsk = ctx.OrderBook.BestAskTicks;
            if (bestBid > minP && bestBid < maxP)
            {
                float by = plotH - (float)((bestBid - minP) / priceRange * plotH);
                paint.Color = new SKColor(0x5522C55E);
                canvas.DrawLine(0, by, plotW, by, paint);
            }
            if (bestAsk != long.MaxValue && bestAsk > minP && bestAsk < maxP)
            {
                float ay = plotH - (float)((bestAsk - minP) / priceRange * plotH);
                paint.Color = new SKColor(0x55EF4444);
                canvas.DrawLine(0, ay, plotW, ay, paint);
            }

            // Working orders & position lines
            Span<OrderSnapshot> working = stackalloc OrderSnapshot[32];
            int wCount = emulator.CopyWorkingOrders(sym.SymbolId, working);
            paint.StrokeWidth = 1.2f;
            for (int i = 0; i < wCount; i++)
            {
                ref readonly OrderSnapshot o = ref working[i];
                float y = plotH - (float)((o.PriceTicks - minP) / priceRange * plotH);
                if (y < 0 || y > plotH) continue;
                paint.Color = o.Side == Side.Buy ? BullColor : BearColor;
                canvas.DrawLine(0, y, plotW, y, paint);
                paint.Style = SKPaintStyle.Fill;
                paint.TextAlign = SKTextAlign.Left;
                string tag = o.Type == OrderType.Stop ? "STP" : "LMT";
                canvas.DrawText($"{o.Side} {tag} {FixedPointParser.FormatSize(o.QuantityLots, sym)}", 8, y - 3, font, paint);
                paint.Style = SKPaintStyle.Stroke;
            }

            if (emulator.TryGetPositionSnapshot(sym.SymbolId, out var pos) && pos.NetLots != 0)
            {
                float y = plotH - (float)((pos.AvgEntryTicks - minP) / priceRange * plotH);
                if (y >= 0 && y <= plotH)
                {
                    paint.Color = new SKColor(0xFFFACC15);
                    canvas.DrawLine(0, y, plotW, y, paint);
                    paint.Style = SKPaintStyle.Fill;
                    paint.TextAlign = SKTextAlign.Left;
                    canvas.DrawText($"POS {FixedPointParser.FormatSize(pos.NetLots, sym)} @ {FixedPointParser.FormatPrice(pos.AvgEntryTicks, sym)} ({pos.UnrealizedPnl:+0.00;-0.00;0.00})", 8, y - 3, font, paint);
                }
            }

            // Price Alerts
            Span<PriceAlert> alerts = stackalloc PriceAlert[16];
            int alertCount = emulator.CopyPriceAlerts(sym.SymbolId, alerts);
            for (int i = 0; i < alertCount; i++)
            {
                float y = plotH - (float)((alerts[i].TargetPriceTicks - minP) / priceRange * plotH);
                if (y < 0 || y > plotH) continue;
                paint.Style = SKPaintStyle.Stroke;
                paint.Color = new SKColor(0xFFF59E0B);
                canvas.DrawLine(0, y, plotW, y, paint);
                paint.Style = SKPaintStyle.Fill;
                paint.TextAlign = SKTextAlign.Right;
                canvas.DrawText($"ALERT @ {FixedPointParser.FormatPrice(alerts[i].TargetPriceTicks, sym)}", plotW - 6, y - 3, smallFont, paint);
            }

            // Right & bottom axis separators + last price badge + bar countdown timer
            paint.Color = GridColor;
            paint.Style = SKPaintStyle.Stroke;
            canvas.DrawLine(plotW, 0, plotW, h, paint);
            canvas.DrawLine(0, plotH, plotW, plotH, paint);
            canvas.DrawLine(0, plotH + volH, plotW, plotH + volH, paint);

            ref readonly BarRecord lastBar = ref bars[count - 1];
            float lastY = Math.Clamp(plotH - (float)((lastBar.CloseTicks - minP) / priceRange * plotH), 10f, plotH - 28f);
            paint.Style = SKPaintStyle.Fill;
            paint.Color = lastBar.CloseTicks >= lastBar.OpenTicks ? BullColor : BearColor;
            canvas.DrawRect(plotW + 2, lastY - 9, axisW - 4, 18, paint);
            paint.Color = SKColors.Black;
            paint.TextAlign = SKTextAlign.Left;
            canvas.DrawText(FixedPointParser.FormatPrice(lastBar.CloseTicks, sym), plotW + 6, lastY + 4, font, paint);

            if (lastBar.OpenTimeNs > 0 && ctx.Bars.TimeframeNs > 0)
            {
                long barCloseMs = (lastBar.OpenTimeNs + ctx.Bars.TimeframeNs) / 1_000_000L;
                long remSec = Math.Max(0, (barCloseMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000L);
                paint.Color = new SKColor(0xFF1E293B);
                canvas.DrawRect(plotW + 2, lastY + 10, axisW - 4, 15, paint);
                paint.Color = TextColor;
                canvas.DrawText($"{remSec / 60:00}:{remSec % 60:00}", plotW + 6, lastY + 21, smallFont, paint);
            }

            // OHLCV + Delta HUD Bar
            int hudIdx = count - 1;
            if (pointer is { } hp && hp.X <= plotW && hp.Y <= plotH)
            {
                int slot = (int)(hp.X / slotW);
                int candidate = slot - leftOffsetSlots;
                if (candidate >= 0 && candidate < count) hudIdx = candidate;
            }
            ref readonly BarRecord hudBar = ref bars[hudIdx];
            double barPct = hudBar.OpenTicks > 0 ? (double)(hudBar.CloseTicks - hudBar.OpenTicks) / hudBar.OpenTicks * 100.0 : 0.0;
            paint.Color = new SKColor(0xCC0B0F17);
            canvas.DrawRect(4, 4, Math.Min(plotW - 8, 560), 18, paint);
            paint.Color = hudBar.CloseTicks >= hudBar.OpenTicks ? new SKColor(0xFF86EFAC) : new SKColor(0xFFFCA5A5);
            paint.TextAlign = SKTextAlign.Left;
            canvas.DrawText(
                $"{sym.Ticker}  O:{FixedPointParser.FormatPrice(hudBar.OpenTicks, sym)}  H:{FixedPointParser.FormatPrice(hudBar.HighTicks, sym)}  L:{FixedPointParser.FormatPrice(hudBar.LowTicks, sym)}  C:{FixedPointParser.FormatPrice(hudBar.CloseTicks, sym)} ({barPct:+0.00;-0.00;0.00}%)  V:{FixedPointParser.FormatSize(hudBar.VolumeLots, sym)}  Δ:{FixedPointParser.FormatSize(hudBar.DeltaLots, sym)}",
                8, 16, smallFont, paint);

            // Crosshair + Ruler measurement box
            if (pointer is { } pt && pt.X <= plotW && pt.Y <= plotH)
            {
                paint.Color = new SKColor(0x8894A3B8);
                paint.Style = SKPaintStyle.Stroke;
                canvas.DrawLine((float)pt.X, 0, (float)pt.X, plotH, paint);
                canvas.DrawLine(0, (float)pt.Y, plotW, (float)pt.Y, paint);

                long hoverPrice = maxP - (long)(pt.Y / plotH * priceRange);
                paint.Style = SKPaintStyle.Fill;
                paint.Color = new SKColor(0xFF334155);
                canvas.DrawRect(plotW + 2, (float)pt.Y - 9, axisW - 4, 18, paint);
                paint.Color = SKColors.White;
                paint.TextAlign = SKTextAlign.Left;
                canvas.DrawText(FixedPointParser.FormatPrice(hoverPrice, sym), plotW + 6, (float)pt.Y + 4, font, paint);

                int barIdx = Math.Clamp((int)(pt.X / slotW) - leftOffsetSlots, 0, count - 1);
                long ms = bars[barIdx].OpenTimeNs / 1_000_000L;
                if (ms > 0)
                {
                    var dt = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
                    paint.Color = new SKColor(0xFF334155);
                    canvas.DrawRect((float)pt.X - 24, h - footerH + 2, 48, 18, paint);
                    paint.Color = SKColors.White;
                    paint.TextAlign = SKTextAlign.Center;
                    canvas.DrawText(dt.ToString("HH:mm"), (float)pt.X, h - 6f, font, paint);
                }

                if (rulerStart is { } rs)
                {
                    long startPrice = maxP - (long)(rs.Y / plotH * priceRange);
                    long dTicks = hoverPrice - startPrice;
                    double pct = startPrice > 0 ? (double)dTicks / startPrice * 100.0 : 0.0;
                    int dBars = Math.Abs((int)(pt.X / slotW) - (int)(rs.X / slotW));

                    paint.Color = new SKColor(0x3338BDF8);
                    paint.Style = SKPaintStyle.Fill;
                    float rx = Math.Min((float)rs.X, (float)pt.X);
                    float ry = Math.Min((float)rs.Y, (float)pt.Y);
                    canvas.DrawRect(rx, ry, Math.Abs((float)pt.X - (float)rs.X), Math.Abs((float)pt.Y - (float)rs.Y), paint);
                    paint.Style = SKPaintStyle.Stroke;
                    paint.Color = new SKColor(0xFF38BDF8);
                    canvas.DrawLine((float)rs.X, (float)rs.Y, (float)pt.X, (float)pt.Y, paint);

                    string measure = $"{FixedPointParser.FormatPrice(dTicks, sym)} ({pct:+0.00;-0.00;0.00}%) | {dBars} bars";
                    paint.Style = SKPaintStyle.Fill;
                    paint.Color = new SKColor(0xE00F172A);
                    canvas.DrawRect((float)pt.X + 8, (float)pt.Y - 22, 195, 18, paint);
                    paint.Color = SKColors.White;
                    paint.TextAlign = SKTextAlign.Left;
                    canvas.DrawText(measure, (float)pt.X + 12, (float)pt.Y - 9, smallFont, paint);
                }
            }
        }
    }
}
