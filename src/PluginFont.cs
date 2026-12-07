using NotchPeninsula;
using SkiaSharp;

namespace NpsVolumeControl;

/// <summary>
/// 字体解析器：直接借宿主的字体，插件不自带任何字体文件。
///
/// ⚠️⚠️ 两条绝对禁令（违反任何一条都会让宿主出问题，不是「插件自己画错」而已）：
///
///   ① **绝不 Dispose 借来的字体面。** 宿主 <c>FontConfig.Normal / Bold / SemiBold</c> 是
///      **进程级共享**的同一个 SKTypeface 实例（静态属性，全岛每一支文本画笔都在用它）。
///      插件一旦释放它，宿主下一帧用已释放的句柄绘制就是 use-after-dispose ——
///      表现是岛上文字变成乱码 / 整块空白，然后**宿主进程直接闪退**。
///      因此本文件返回的字体面**永远不能出现在 `using` 里**。
///
///   ② **每次现取，绝不缓存成字段。** 用户切换字体时宿主会释放上一套字体面，
///      插件把句柄存进字段，下一帧再取就是同一个 use-after-dispose。
///
/// 只有插件自己 `SKTypeface.FromFile(...)` / `MatchFamily(...)` 创建出来的字体面才归插件释放。
/// </summary>
internal static class PluginFont
{
    /// <summary>
    /// 借一个当前可用的字体面；拿不到时返回 null，调用方保持 Skia 默认字体。
    ///
    /// 返回前校验句柄有效：宿主换字体 / 卸载插件的瞬间字体面可能已经失效，
    /// 此时宁可退回 Skia 默认字体（画得不好看，但不会崩），也不把失效句柄交给 Skia。
    /// </summary>
    public static SKTypeface? Resolve()
    {
        return Validate(TryGet(() => FontConfig.Normal))    // 与岛上其余文字同一套
            ?? Validate(TryGet(() => FontConfig.Fallback))  // 旧宿主没有 FontConfig → 降级
            ?? null;
    }

    private static SKTypeface? TryGet(Func<SKTypeface> getter)
    {
        try { return getter(); }
        catch { return null; }
    }

    private static SKTypeface? Validate(SKTypeface? typeface)
    {
        if (typeface == null) return null;
        try { return typeface.Handle == IntPtr.Zero ? null : typeface; }
        catch { return null; }
    }
}
