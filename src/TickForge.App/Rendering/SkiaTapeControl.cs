using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using TickForge.Core.Domain;
using TickForge.Core.Engine;
using SkiaSharp;

namespace TickForge.App.Rendering;

/// <summary>
/// GPU-accelerated Time &amp; Sales tape control with min-size filter and real-time Buy/Sell delta flow meter.
/// </summary>
public sealed class SkiaTapeControl : Control
{
    private const int BufferScan = 180;
    private readonly MarketEngine _engine;
    private readonly SKPaint _paint = new() { IsAntialias = true };
    private readonly SKFont _font = new(SKTypeface.Default, 10.5f);
    private int _symbolId;

    public double MinFilterQty { get; set; }

    public SkiaTapeControl(MarketEngine engine, int initialSymbolId)
    {
        _engine = engine;
        _symbolId = initialSymbolId;
        ClipToBounds = true;
    }

    public void SetSymbol(int symbolId)
    {
        _symbolId = symbolId;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _paint.Dispose();
        _font.Dispose();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!_engine.TryGetSymbol(_symbolId, out var ctx) || ctx is null)
            return;

        context.Custom(new TapeDrawOp(new Rect(0, 0, Bounds.Width, Bounds.Height), ctx, _paint, _font, MinFilterQty));
    }

    private sealed class TapeDrawOp(Rect bounds, SymbolContext ctx, SKPaint paint, SKFont font, double minFilterQty) : ICustomDrawOperation
    {
        private static readonly SKColor BgColor = new(0xFF0D131D);
        private static readonly SKColor HeaderColor = new(0xFF161F30);
        private static readonly SKColor BuyColor = new(0xFF4ADE80);
        private static readonly SKColor SellColor = new(0xFFF87171);
        private static readonly SKColor TimeColor = new(0xFF64748B);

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
            if (w < 60 || h < 60) return;

            canvas.Clear(BgColor);

            float headerH = 26f;
            float flowBarH = 4f;
            paint.Color = HeaderColor;
            paint.Style = SKPaintStyle.Fill;
            canvas.DrawRect(0, 0, w, headerH, paint);

            paint.Color = new SKColor(0xFFCBD5E1);
            paint.TextAlign = SKTextAlign.Left;
            canvas.DrawText("TIME", 6, 17, font, paint);
            paint.TextAlign = SKTextAlign.Center;
            canvas.DrawText("PRICE", w * 0.5f, 17, font, paint);
            paint.TextAlign = SKTextAlign.Right;
            canvas.DrawText("QTY", w - 6, 17, font, paint);

            Span<TapePrint> prints = stackalloc TapePrint[BufferScan];
            int count = ctx.Tape.CopyLatest(prints);
            SymbolInfo sym = ctx.Info;
            long minLots = minFilterQty > 0 ? Math.Max(1, sym.SizeToLots(minFilterQty)) : 0;

            long buyVol = 0, sellVol = 0;
            for (int i = 0; i < count; i++)
            {
                if (prints[i].Aggressor == Side.Buy) buyVol += prints[i].SizeLots;
                else if (prints[i].Aggressor == Side.Sell) sellVol += prints[i].SizeLots;
            }
            long totalFlow = buyVol + sellVol;
            if (totalFlow > 0)
            {
                float buyW = (float)((double)buyVol / totalFlow * w);
                paint.Color = new SKColor(0xFF22C55E);
                canvas.DrawRect(0, headerH - flowBarH, buyW, flowBarH, paint);
                paint.Color = new SKColor(0xFFEF4444);
                canvas.DrawRect(buyW, headerH - flowBarH, w - buyW, flowBarH, paint);
            }

            double lastPx = Math.Max(1.0, sym.TicksToPrice(Math.Max(1L, ctx.LastPriceTicks)));
            long largeLots = Math.Max(minLots * 4, Math.Max(1L, sym.SizeToLots(10_000.0 / lastPx)));
            float rowH = 15.5f;
            int maxRows = Math.Max(1, (int)((h - headerH) / rowH));
            int rowIdx = 0;

            for (int i = 0; i < count && rowIdx < maxRows; i++)
            {
                ref readonly TapePrint p = ref prints[i];
                if (minLots > 0 && p.SizeLots < minLots) continue;

                float y = headerH + rowIdx * rowH;
                float ty = y + rowH * 0.76f;
                rowIdx++;

                if (p.SizeLots >= largeLots)
                {
                    paint.Color = p.Aggressor == Side.Buy ? new SKColor(0x2822C55E) : new SKColor(0x28EF4444);
                    canvas.DrawRect(0, y, w, rowH, paint);
                }

                long ms = p.TimestampNs / 1_000_000L;
                if (ms > 0)
                {
                    var dt = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
                    paint.Color = TimeColor;
                    paint.TextAlign = SKTextAlign.Left;
                    canvas.DrawText(dt.ToString("HH:mm:ss"), 6, ty, font, paint);
                }

                paint.Color = p.Aggressor == Side.Buy ? BuyColor : SellColor;
                paint.TextAlign = SKTextAlign.Center;
                canvas.DrawText(FixedPointParser.FormatPrice(p.PriceTicks, sym), w * 0.52f, ty, font, paint);
                paint.TextAlign = SKTextAlign.Right;
                canvas.DrawText(FixedPointParser.FormatSize(p.SizeLots, sym), w - 6, ty, font, paint);
            }

            if (rowIdx == 0)
            {
                paint.Color = TimeColor;
                paint.TextAlign = SKTextAlign.Center;
                canvas.DrawText(count == 0 ? "Waiting for trades..." : $"Filtered (< {minFilterQty:0.##})", w * 0.5f, headerH + 24, font, paint);
            }
        }
    }
}
