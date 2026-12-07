using SkiaSharp;

namespace NpsVolumeControl.Render;

/// <summary>
/// 矢量图形绘制：喇叭图标用几何路径画，不依赖字体里是否有对应字符。
///
/// 为什么不用字体图标：灵动岛的字体是用户可换的（宿主 <c>FontConfig</c>），自定义字体里未必有
/// U+1F50A 这类符号；一旦缺失就成方块。几何路径与字体无关，换字体后只有文字部分变化。
///
/// 画笔一律在方法内临时创建、用完即弃 —— 绝不跨线程缓存 SKPaint / SKTypeface。
/// </summary>
internal static class Glyphs
{
    /// <summary>音量图标：喇叭本体 + 按音量档位给出的声波弧；静音时叠一道斜杠。</summary>
    public static void DrawSpeaker(SKCanvas canvas, SKRect box, float scalar, bool muted, SKColor color, byte alpha)
    {
        float scale = box.Width / 12f;
        float left = box.Left;
        float top = box.Top;

        using var fill = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = color.WithAlpha(alpha) };
        using var stroke = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = Math.Max(1f, 1.3f * scale),
            StrokeCap = SKStrokeCap.Round,
            Color = color.WithAlpha(alpha),
        };

        // 喇叭本体：矩形 + 向右张开的梯形
        using (var body = new SKPath())
        {
            body.MoveTo(left + 1.0f * scale, top + 4.2f * scale);
            body.LineTo(left + 3.4f * scale, top + 4.2f * scale);
            body.LineTo(left + 6.2f * scale, top + 1.6f * scale);
            body.LineTo(left + 6.2f * scale, top + 10.4f * scale);
            body.LineTo(left + 3.4f * scale, top + 7.8f * scale);
            body.LineTo(left + 1.0f * scale, top + 7.8f * scale);
            body.Close();
            canvas.DrawPath(body, fill);
        }

        if (muted)
        {
            canvas.DrawLine(left + 7.6f * scale, top + 4.0f * scale,
                            left + 10.6f * scale, top + 8.0f * scale, stroke);
            canvas.DrawLine(left + 10.6f * scale, top + 4.0f * scale,
                            left + 7.6f * scale, top + 8.0f * scale, stroke);
            return;
        }

        // 声波档位：0~33% 一道、34~66% 两道、>66% 三道
        int arcs = scalar <= 0.001f ? 0 : scalar < 0.34f ? 1 : scalar < 0.67f ? 2 : 3;
        float cx = left + 6.2f * scale;
        float cy = top + 6.0f * scale;

        for (int i = 1; i <= arcs; i++)
        {
            float radius = (1.6f + 1.7f * i) * scale;
            var rect = SKRect.Create(cx - radius, cy - radius, radius * 2f, radius * 2f);
            canvas.DrawArc(rect, -46f, 92f, false, stroke);
        }
    }
}
