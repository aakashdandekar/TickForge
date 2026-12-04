using TickForge.Core.Extensibility;
using SkiaSharp;

namespace TickForge.App.Rendering;

/// <summary>
/// Zero-allocation reusable IChartCanvas adapter over a GPU-leased SKCanvas.
/// </summary>
internal sealed class SkiaChartCanvas : IChartCanvas, IDisposable
{
    private readonly SKPaint _paint = new() { IsAntialias = true };
    private readonly SKFont _font = new(SKTypeface.Default, 11f);
    private SKCanvas? _canvas;

    public void Bind(SKCanvas canvas) => _canvas = canvas;

    public void DrawLine(float x1, float y1, float x2, float y2, uint argbColor, float strokeWidth = 1f)
    {
        if (_canvas is null) return;
        _paint.Color = new SKColor(argbColor);
        _paint.Style = SKPaintStyle.Stroke;
        _paint.StrokeWidth = strokeWidth;
        _canvas.DrawLine(x1, y1, x2, y2, _paint);
    }

    public void DrawRect(float x, float y, float width, float height, uint argbColor, bool fill = true)
    {
        if (_canvas is null) return;
        _paint.Color = new SKColor(argbColor);
        _paint.Style = fill ? SKPaintStyle.Fill : SKPaintStyle.Stroke;
        _paint.StrokeWidth = 1f;
        _canvas.DrawRect(x, y, width, height, _paint);
    }

    public void DrawText(string text, float x, float y, uint argbColor, float size = 11f)
    {
        if (_canvas is null) return;
        _paint.Color = new SKColor(argbColor);
        _paint.Style = SKPaintStyle.Fill;
        _paint.TextAlign = SKTextAlign.Left;
        _font.Size = size;
        _canvas.DrawText(text, x, y, _font, _paint);
    }

    public void Dispose()
    {
        _paint.Dispose();
        _font.Dispose();
    }
}
