using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using TickForge.Core.Domain;
using TickForge.Core.Engine;
using TickForge.Core.Trading;
using SkiaSharp;

namespace TickForge.App.Rendering;

/// <summary>
/// GPU-accelerated 5-column Cumulative DOM Ladder (CBID | BID | PRICE | ASK | CASK)
/// with Auto-Center, Tick Grouping (1x..100x), smart Limit/Stop placement, and live position markers.
/// </summary>
public sealed class SkiaDomLadderControl : Control
{
    private const int VisibleRows = 41;
    private readonly MarketEngine _engine;
    private readonly SKPaint _paint = new() { IsAntialias = true };
    private readonly SKFont _font = new(SKTypeface.Default, 11f);
    private readonly SKFont _smallFont = new(SKTypeface.Default, 9.5f);

    private int _symbolId;
    private long _centerTicks;
    private int _tickGrouping = 1;
    private bool _autoCenter = true;
    private long _orderQtyLots = 10;
    private Func<SymbolInfo, long>? _qtyProvider;
    private Func<BracketConfig?>? _bracketProvider;

    public event Action<bool>? AutoCenterChanged;

    public int TickGrouping
    {
        get => _tickGrouping;
        set
        {
            _tickGrouping = Math.Clamp(value, 1, 1000);
            InvalidateVisual();
        }
    }

    public bool AutoCenter
    {
        get => _autoCenter;
        set
        {
            if (_autoCenter == value) return;
            _autoCenter = value;
            if (_autoCenter) _centerTicks = 0;
            AutoCenterChanged?.Invoke(_autoCenter);
            InvalidateVisual();
        }
    }

    public SkiaDomLadderControl(MarketEngine engine, int initialSymbolId)
    {
        _engine = engine;
        _symbolId = initialSymbolId;
        ClipToBounds = true;
    }

    public void SetBracketProvider(Func<BracketConfig?> provider) => _bracketProvider = provider;
    public void SetOrderQtyProvider(Func<SymbolInfo, long> provider) => _qtyProvider = provider;
    public void SetOrderQuantityLots(long qtyLots) => _orderQtyLots = Math.Max(1, qtyLots);

    public void SetSymbol(int symbolId)
    {
        _symbolId = symbolId;
        _centerTicks = 0;
        InvalidateVisual();
    }

    public void Recenter()
    {
        _centerTicks = 0;
        if (!_autoCenter)
        {
            _autoCenter = true;
            AutoCenterChanged?.Invoke(true);
        }
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _paint.Dispose();
        _font.Dispose();
        _smallFont.Dispose();
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!_engine.TryGetSymbol(_symbolId, out var ctx) || ctx is null) return;

        if (_autoCenter || _centerTicks == 0)
        {
            long mid = ResolveMarketMid(ctx);
            if (mid <= 0) return;
            _centerTicks = mid;
            if (_autoCenter)
            {
                _autoCenter = false;
                AutoCenterChanged?.Invoke(false);
            }
        }

        _centerTicks = Math.Max(1, _centerTicks + (e.Delta.Y > 0 ? 2L : -2L) * _tickGrouping);
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!_engine.TryGetSymbol(_symbolId, out var ctx) || ctx is null || Bounds.Height <= 30)
            return;

        if (e.ClickCount == 2)
        {
            Recenter();
            return;
        }

        long center = ResolveCenterTicks(ctx);
        if (center <= 0) return;

        Point pt = e.GetPosition(this);
        float headerH = 26f;
        if (pt.Y < headerH)
        {
            Recenter();
            return;
        }

        int step = _tickGrouping;
        long alignedMid = step == 1 ? center : (center / step) * step;
        float rowH = ((float)Bounds.Height - headerH) / VisibleRows;
        int rowIdx = Math.Clamp((int)((pt.Y - headerH) / rowH), 0, VisibleRows - 1);
        long priceTicks = alignedMid + (long)(VisibleRows / 2 - rowIdx) * step;

        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed)
        {
            int canceled = 0;
            for (int k = 0; k < step; k++)
                canceled += _engine.Emulator.CancelAtPrice(_symbolId, priceTicks + k);
            if (canceled > 0)
                _engine.MarkDirty(DirtyFlags.Orders);
        }
        else if (props.IsLeftButtonPressed)
        {
            double x = pt.X;
            double w = Bounds.Width;
            bool isShift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            Side side = x < w * 0.36 ? Side.Buy : x > w * 0.64 ? Side.Sell : (priceTicks <= ctx.OrderBook.BestBidTicks ? Side.Buy : Side.Sell);
            OrderType oType = isShift ? OrderType.Stop : OrderType.Limit;
            long qtyLots = _qtyProvider?.Invoke(ctx.Info) ?? _orderQtyLots;

            var order = _engine.Emulator.PlaceOrder(
                _symbolId,
                side,
                oType,
                qtyLots,
                priceTicks,
                ctx.OrderBook.BestBidTicks,
                ctx.OrderBook.BestAskTicks,
                _bracketProvider?.Invoke());
            if (order.Status == OrderStatus.Rejected)
                _engine.Log($"Order rejected: {order.RejectReason}");
            _engine.MarkDirty(DirtyFlags.Orders);
        }

        InvalidateVisual();
    }

    private static long ResolveMarketMid(SymbolContext ctx)
    {
        long bid = ctx.OrderBook.BestBidTicks;
        long ask = ctx.OrderBook.BestAskTicks;
        if (bid > 0 && ask != long.MaxValue && ask >= bid) return (bid + ask) / 2;
        return ctx.LastPriceTicks;
    }

    private long ResolveCenterTicks(SymbolContext ctx)
    {
        if (_autoCenter || _centerTicks <= 0)
            return ResolveMarketMid(ctx);
        return _centerTicks;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!_engine.TryGetSymbol(_symbolId, out var ctx) || ctx is null)
            return;

        long center = ResolveCenterTicks(ctx);
        context.Custom(new DomDrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            ctx,
            _engine.Emulator,
            _paint,
            _font,
            _smallFont,
            center,
            _tickGrouping,
            _autoCenter));
    }

    private sealed class DomDrawOp(
        Rect bounds,
        SymbolContext ctx,
        TradingEmulator emulator,
        SKPaint paint,
        SKFont font,
        SKFont smallFont,
        long centerTicks,
        int tickGrouping,
        bool autoCenter) : ICustomDrawOperation
    {
        private static readonly SKColor BgColor = new(0xFF0F1520);
        private static readonly SKColor HeaderColor = new(0xFF161F30);
        private static readonly SKColor BidFill = new(0x4422C55E);
        private static readonly SKColor AskFill = new(0x44EF4444);
        private static readonly SKColor TextColor = new(0xFFCBD5E1);
        private static readonly SKColor MutedColor = new(0xFF64748B);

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
            paint.Color = HeaderColor;
            paint.Style = SKPaintStyle.Fill;
            canvas.DrawRect(0, 0, w, headerH, paint);

            paint.Color = TextColor;
            paint.TextAlign = SKTextAlign.Left;
            canvas.DrawText("CBID", 6, 17, smallFont, paint);
            canvas.DrawText("BID", w * 0.22f, 17, font, paint);
            paint.TextAlign = SKTextAlign.Center;
            canvas.DrawText(autoCenter ? "PRICE" : "PRICE (LOCKED)", w * 0.5f, 17, smallFont, paint);
            paint.TextAlign = SKTextAlign.Right;
            canvas.DrawText("ASK", w * 0.78f, 17, font, paint);
            canvas.DrawText("CASK", w - 6, 17, smallFont, paint);

            if (centerTicks <= 0)
            {
                paint.Color = MutedColor;
                paint.TextAlign = SKTextAlign.Center;
                canvas.DrawText("Syncing L2 book...", w * 0.5f, headerH + 30, font, paint);
                return;
            }

            Span<DomRow> rows = stackalloc DomRow[VisibleRows];
            if (!ctx.OrderBook.TryReadLadder(centerTicks, tickGrouping, rows, out long bestBid, out long bestAsk))
                return;

            long maxSize = 1;
            for (int i = 0; i < rows.Length; i++)
            {
                if (rows[i].BidLots > maxSize) maxSize = rows[i].BidLots;
                if (rows[i].AskLots > maxSize) maxSize = rows[i].AskLots;
            }

            Span<OrderSnapshot> working = stackalloc OrderSnapshot[32];
            int wCount = emulator.CopyWorkingOrders(ctx.Info.SymbolId, working);
            bool hasPos = emulator.TryGetPositionSnapshot(ctx.Info.SymbolId, out var pos) && pos.NetLots != 0;

            float rowH = (h - headerH) / VisibleRows;
            float colW = w * 0.34f;
            long lastTrade = ctx.LastPriceTicks;
            long lastBucket = lastTrade > 0 ? (tickGrouping == 1 ? lastTrade : (lastTrade / tickGrouping) * tickGrouping) : 0;
            long bidBucket = bestBid > 0 ? (tickGrouping == 1 ? bestBid : (bestBid / tickGrouping) * tickGrouping) : 0;
            long askBucket = bestAsk != long.MaxValue ? (tickGrouping == 1 ? bestAsk : (bestAsk / tickGrouping) * tickGrouping) : long.MaxValue;
            long posBucket = hasPos ? (tickGrouping == 1 ? pos.AvgEntryTicks : (pos.AvgEntryTicks / tickGrouping) * tickGrouping) : 0;

            for (int i = 0; i < rows.Length; i++)
            {
                ref readonly DomRow r = ref rows[i];
                float y = headerH + i * rowH;
                float textY = y + rowH * 0.72f;
                bool isInside = r.PriceTicks == bidBucket || r.PriceTicks == askBucket;

                if (r.PriceTicks == bidBucket)
                {
                    paint.Color = new SKColor(0x1E22C55E);
                    canvas.DrawRect(0, y, w, rowH, paint);
                }
                else if (r.PriceTicks == askBucket)
                {
                    paint.Color = new SKColor(0x1EEF4444);
                    canvas.DrawRect(0, y, w, rowH, paint);
                }

                if (r.PriceTicks == lastBucket)
                {
                    paint.Color = new SKColor(0x66FACC15);
                    paint.Style = SKPaintStyle.Stroke;
                    paint.StrokeWidth = 1f;
                    canvas.DrawRect(w * 0.36f, y + 1, w * 0.28f, rowH - 2, paint);
                    paint.Style = SKPaintStyle.Fill;
                }

                if (r.BidLots > 0)
                {
                    float bw = (float)r.BidLots / maxSize * colW;
                    paint.Color = BidFill;
                    canvas.DrawRect(colW - bw, y + 1, bw, rowH - 2, paint);
                    paint.Color = MutedColor;
                    paint.TextAlign = SKTextAlign.Left;
                    canvas.DrawText(FixedPointParser.FormatSize(r.CumulativeLots, ctx.Info), 6, textY, smallFont, paint);
                    paint.Color = new SKColor(0xFF4ADE80);
                    paint.TextAlign = SKTextAlign.Right;
                    canvas.DrawText(FixedPointParser.FormatSize(r.BidLots, ctx.Info), colW - 4, textY, font, paint);
                }

                if (r.AskLots > 0)
                {
                    float aw = (float)r.AskLots / maxSize * colW;
                    paint.Color = AskFill;
                    canvas.DrawRect(w - colW, y + 1, aw, rowH - 2, paint);
                    paint.Color = new SKColor(0xFFF87171);
                    paint.TextAlign = SKTextAlign.Left;
                    canvas.DrawText(FixedPointParser.FormatSize(r.AskLots, ctx.Info), w - colW + 4, textY, font, paint);
                    paint.Color = MutedColor;
                    paint.TextAlign = SKTextAlign.Right;
                    long cAsk = r.AskCumulativeLots > 0 ? r.AskCumulativeLots : r.CumulativeLots;
                    canvas.DrawText(FixedPointParser.FormatSize(cAsk, ctx.Info), w - 6, textY, smallFont, paint);
                }

                paint.Color = r.PriceTicks == lastBucket ? new SKColor(0xFFFDE047) : (isInside ? SKColors.White : MutedColor);
                paint.TextAlign = SKTextAlign.Center;
                canvas.DrawText(FixedPointParser.FormatPrice(r.PriceTicks, ctx.Info), w * 0.5f, textY, font, paint);

                if (hasPos && r.PriceTicks == posBucket)
                {
                    paint.Color = pos.UnrealizedPnl >= 0 ? new SKColor(0xFF22C55E) : new SKColor(0xFFEF4444);
                    canvas.DrawRect(w * 0.61f, y + 2, 14, rowH - 4, paint);
                    paint.Color = SKColors.Black;
                    canvas.DrawText(pos.NetLots > 0 ? "L" : "S", w * 0.61f + 7, textY, smallFont, paint);
                }

                for (int j = 0; j < wCount; j++)
                {
                    ref readonly OrderSnapshot o = ref working[j];
                    if (o.PriceTicks >= r.PriceTicks && o.PriceTicks < r.PriceTicks + tickGrouping)
                    {
                        paint.Color = o.Side == Side.Buy ? new SKColor(0xFF22C55E) : new SKColor(0xFFEF4444);
                        canvas.DrawRect(w * 0.35f, y + 2, 18, rowH - 4, paint);
                        paint.Color = SKColors.Black;
                        paint.TextAlign = SKTextAlign.Center;
                        string badge = o.Type == OrderType.Stop ? "SL" : (o.OcoGroupId > 0 ? "TP" : (o.Side == Side.Buy ? "B" : "S"));
                        canvas.DrawText(badge, w * 0.35f + 9, textY, smallFont, paint);
                    }
                }
            }
        }
    }
}
