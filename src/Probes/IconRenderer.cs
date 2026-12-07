using System.Runtime.InteropServices;
using NpsVolumeControl.Native;
using SkiaSharp;

namespace NpsVolumeControl.Probes;

/// <summary>
/// 位图取图：图标句柄 → SKBitmap（经典后端），屏幕矩形 → SKBitmap（UIA 后端）。
///
/// 两条铁律：
///   ① 目标位图一律 32bpp 顶朝下 DIB（<c>biHeight = -size</c>），行序与 Skia 的 Bgra8888 一致，
///      可以直接做一次内存拷贝，不需要逐行翻转；
///   ② 绝不缓存 HICON / HBITMAP 等 GDI 句柄 —— 拿到的图当场转成 SKBitmap 就撤，避免句柄泄漏。
/// </summary>
internal static class IconRenderer
{
    /// <summary>把图标句柄画进一张 32bpp 位图。失败返回 null。</summary>
    public static SKBitmap? FromIconHandle(IntPtr hIcon, int size)
    {
        if (hIcon == IntPtr.Zero || size <= 0) return null;

        IntPtr hdc = IntPtr.Zero, hbmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            hdc = Win32.CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) return null;

            var bmi = BuildHeader(size, size);
            hbmp = Win32.CreateDIBSection(hdc, ref bmi, Win32.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            if (hbmp == IntPtr.Zero || bits == IntPtr.Zero) return null;

            old = Win32.SelectObject(hdc, hbmp);

            // DIB 内容是未初始化的，先清零：掩码型图标的透明处会保持 0,0,0，
            // 下面 NormalizeAlpha 正是靠「RGB 全 0 ⇒ 透明」还原 alpha。
            ZeroMemory(bits, size * size * 4);

            if (!Win32.DrawIconEx(hdc, 0, 0, hIcon, size, size, 0, IntPtr.Zero, Win32.DI_NORMAL))
                return null;

            var bitmap = CopyOut(bits, size, size);
            NormalizeAlpha(bitmap);
            return bitmap;
        }
        catch { return null; }
        finally
        {
            if (old != IntPtr.Zero && hdc != IntPtr.Zero) Win32.SelectObject(hdc, old);
            if (hbmp != IntPtr.Zero) Win32.DeleteObject(hbmp);
            if (hdc != IntPtr.Zero) Win32.DeleteDC(hdc);
        }
    }

    /// <summary>
    /// 截取屏幕上一块矩形（UIA 后端靠坐标取图标位图）。失败返回 null。
    ///
    /// 两种「拿不到真图标」的情形直接返回 null，让上层沿用上一次的缓存位图：
    ///   ① 矩形不在虚拟屏幕内 —— 任务栏收起（自动隐藏）时它整体退到屏幕外；
    ///   ② 截出来的是一整块同色 —— 任务栏未绘制时 BitBlt 给的是纯黑/纯色，那不是图标。
    /// </summary>
    public static SKBitmap? FromScreenRect(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 1024 || height > 1024) return null;
        if (!IsOnScreen(x, y, width, height)) return null;

        IntPtr screenDc = IntPtr.Zero, memDc = IntPtr.Zero, hbmp = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            screenDc = Win32.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return null;

            memDc = Win32.CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return null;

            var bmi = BuildHeader(width, height);
            hbmp = Win32.CreateDIBSection(memDc, ref bmi, Win32.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
            if (hbmp == IntPtr.Zero || bits == IntPtr.Zero) return null;

            old = Win32.SelectObject(memDc, hbmp);
            ZeroMemory(bits, width * height * 4);

            if (!Win32.BitBlt(memDc, 0, 0, width, height, screenDc, x, y, Win32.SRCCOPY)) return null;

            var bitmap = CopyOut(bits, width, height);
            // 截屏结果是不透明的，alpha 一律补齐（DIB 里 alpha 位可能是 0）
            SetOpaque(bitmap);

            if (IsUniform(bitmap))
            {
                bitmap.Dispose();
                return null;
            }

            return bitmap;
        }
        catch { return null; }
        finally
        {
            if (old != IntPtr.Zero && memDc != IntPtr.Zero) Win32.SelectObject(memDc, old);
            if (hbmp != IntPtr.Zero) Win32.DeleteObject(hbmp);
            if (memDc != IntPtr.Zero) Win32.DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) Win32.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>矩形是否完整落在虚拟屏幕内（多显示器按虚拟桌面左上角 + 尺寸判定）。</summary>
    private static bool IsOnScreen(int x, int y, int width, int height)
    {
        try
        {
            int vx = Win32.GetSystemMetrics(Win32.SM_XVIRTUALSCREEN);
            int vy = Win32.GetSystemMetrics(Win32.SM_YVIRTUALSCREEN);
            int vw = Win32.GetSystemMetrics(Win32.SM_CXVIRTUALSCREEN);
            int vh = Win32.GetSystemMetrics(Win32.SM_CYVIRTUALSCREEN);
            if (vw <= 0 || vh <= 0) return false;

            return x >= vx && y >= vy && x + width <= vx + vw && y + height <= vy + vh;
        }
        catch { return false; }
    }

    // ── 内部 ─────────────────────────────────────────────────────────────

    private static Win32.BITMAPINFO BuildHeader(int width, int height) => new()
    {
        bmiHeader = new Win32.BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height,          // 负数 = 顶朝下，行序与 Skia 一致
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Win32.BI_RGB,
        },
    };

    private static unsafe void ZeroMemory(IntPtr ptr, int bytes) => new Span<byte>((void*)ptr, bytes).Clear();

    private static unsafe SKBitmap CopyOut(IntPtr bits, int width, int height)
    {
        var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        int bytes = width * height * 4;
        Buffer.MemoryCopy((void*)bits, (void*)bitmap.GetPixels(), bytes, bytes);
        return bitmap;
    }

    /// <summary>
    /// 掩码型图标从 GDI 出来时 alpha 全为 0：把所有像素 alpha 归零后不透明处就丢了。
    /// 判据是「RGB 全 0 ⇒ 透明，否则不透明」，对 32bpp 带 alpha 的图标不会造成损伤
    /// （这类图标的 alpha 本来就非 0，本方法直接跳过）。
    /// </summary>
    private static unsafe void NormalizeAlpha(SKBitmap bitmap)
    {
        byte* pixels = (byte*)bitmap.GetPixels();
        int count = bitmap.Width * bitmap.Height;

        bool anyAlpha = false;
        for (int i = 0; i < count; i++)
        {
            if (pixels[i * 4 + 3] != 0) { anyAlpha = true; break; }
        }
        if (anyAlpha) return;

        for (int i = 0; i < count; i++)
        {
            byte* p = pixels + i * 4;
            bool opaque = p[0] != 0 || p[1] != 0 || p[2] != 0;
            p[3] = opaque ? (byte)255 : (byte)0;
        }
    }

    private static unsafe void SetOpaque(SKBitmap bitmap)
    {
        byte* pixels = (byte*)bitmap.GetPixels();
        int count = bitmap.Width * bitmap.Height;
        for (int i = 0; i < count; i++) pixels[i * 4 + 3] = 255;
    }

    /// <summary>整块是否同色（忽略 alpha）。任务栏未绘制时的截屏结果就是这种纯色块。</summary>
    private static unsafe bool IsUniform(SKBitmap bitmap)
    {
        byte* pixels = (byte*)bitmap.GetPixels();
        int count = bitmap.Width * bitmap.Height;
        if (count <= 0 || pixels == null) return true;

        byte b = pixels[0], g = pixels[1], r = pixels[2];
        for (int i = 1; i < count; i++)
        {
            byte* p = pixels + i * 4;
            if (p[0] != b || p[1] != g || p[2] != r) return false;
        }
        return true;
    }
}
