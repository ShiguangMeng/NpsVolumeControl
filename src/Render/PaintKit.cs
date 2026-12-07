using SkiaSharp;

namespace NpsVolumeControl.Render;

/// <summary>
/// 画笔工厂：三处绘制代码（主组件 / 详情页 / 配置窗口）统一从这里取画笔，
/// 避免各写一份属性而出现「同一层级文字在不同界面字重/字距不一致」。
///
/// ⚠️ 画笔一律**临时创建、用完即弃**，绝不跨线程缓存 —— 宿主换字体会 Dispose 旧字体面，
/// 缓存下来的画笔下一帧再画就是 use-after-dispose。
/// </summary>
internal static class PaintKit
{
    /// <summary>文字画笔（默认左对齐）。<paramref name="typeface"/> 为 null 时用 Skia 默认字体。</summary>
    public static SKPaint Text(SKTypeface? typeface, float size, SKColor color, SKTextAlign align = SKTextAlign.Left) => new()
    {
        IsAntialias = true,
        Style = SKPaintStyle.Fill,
        Color = color,
        TextSize = size,
        Typeface = typeface,
        SubpixelText = true,
        TextAlign = align,
    };

    /// <summary>
    /// 从已有文字画笔派生一支：只改颜色 / 对齐 / 字号，字体跟源保持一致。
    ///
    /// 不用 SKPaint 的拷贝构造是因为本版本 SkiaSharp 的单参数构造函数签名并不是它。
    /// </summary>
    public static SKPaint Derivative(SKPaint source, SKColor? color = null, SKTextAlign? align = null, float? size = null) => new()
    {
        IsAntialias = true,
        Style = SKPaintStyle.Fill,
        Color = color ?? source.Color,
        TextSize = size ?? source.TextSize,
        Typeface = source.Typeface,
        SubpixelText = true,
        TextAlign = align ?? source.TextAlign,
    };

    /// <summary>文字基线：让文字在给定中心高度上垂直居中。</summary>
    public static float Baseline(SKPaint paint, float centerY)
        => centerY - (paint.FontMetrics.Ascent + paint.FontMetrics.Descent) * 0.5f;
}
