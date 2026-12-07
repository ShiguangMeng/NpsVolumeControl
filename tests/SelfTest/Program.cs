using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using PluginWin32 = NpsVolumeControl.Native.Win32;
using NpsVolumeControl.Probes;
using NotchPeninsula;
using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NpsVolumeControl.SelfTest;

/// <summary>
/// 独立验证工程的入口：实测主音量、音量合成器、岛体几何、组件契约与滚轮路由，逐项打印真实取值。
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        return RunDiagnostics();
    }

    private static int RunDiagnostics()
    {
        Console.WriteLine("=== NpsVolumeControl 实测 ===");
        Console.WriteLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        Console.WriteLine($"系统：{Environment.OSVersion.Version}（Build {Environment.OSVersion.Version.Build}）");
        Console.WriteLine();

        RunMasterVolume();
        RunAudioSessions();
        RunIslandGeometry();
        RunWidgetContract();

        Console.WriteLine();
        Console.WriteLine("=== 实测结束 ===");
        return 0;
    }

    /// <summary>
    /// 主音量：读 → 切静音 → 读回 → 复原，并**在线程池线程上再读一次** ——
    /// 宿主 <c>ScheduleRefresh</c> 的采集就跑在线程池线程上，只在主线程验证等于没验证。
    /// </summary>
    private static void RunMasterVolume()
    {
        Console.WriteLine("── ① 主音量 ──");

        var probe = new VolumeProbe();
        var snapshot = probe.Read();
        Console.WriteLine($"  可用：{snapshot.Available}｜音量：{snapshot.Percent}%（标量 {snapshot.Scalar:F3}）｜静音：{snapshot.Muted}");
        if (!snapshot.Available) Console.WriteLine($"  原因：{probe.LastDiagnostic}");

        if (snapshot.Available)
        {
            bool toggled = probe.ToggleMute();
            var after = probe.Read();
            bool restored = probe.SetMuted(snapshot.Muted);
            Console.WriteLine($"  切静音：{(toggled ? "成功" : "失败")} → 读回静音={after.Muted}（期望 {!snapshot.Muted}）｜复原 {(restored ? "成功" : "失败")}");
        }

        var onPool = Task.Run(() => probe.Read()).GetAwaiter().GetResult();
        Console.WriteLine($"  线程池线程读（宿主刷新线程路径）：{(onPool.Available ? onPool.Percent + "%" : "不可用 ← " + probe.LastDiagnostic)}");

        var fresh = Task.Run(() => new VolumeProbe().Read()).GetAwaiter().GetResult();
        Console.WriteLine($"  线程池线程上新建探针再读：{(fresh.Available ? fresh.Percent + "%" : "不可用")}");
        Console.WriteLine();
    }

    /// <summary>
    /// 音量合成器：枚举默认输出设备上的音频会话，并对其中一个做「写入 → 读回 → 复原」往返。
    /// 只枚举不算验证 —— 写入路径（重新定位会话 + QI ISimpleAudioVolume）才是最容易出错的一段。
    /// </summary>
    private static void RunAudioSessions()
    {
        Console.WriteLine("── ② 音量合成器（WASAPI 会话）──");

        var probe = new AudioSessionProbe();
        probe.Refresh();
        var snapshot = probe.Current;

        // 当时没有应用发声时，自己开一条全静音流造一个会话 ——
        // 否则「枚举会话 + 重新定位 + QI ISimpleAudioVolume + 写入」这整条链路永远得不到验证。
        SilentAudioSession? silent = null;
        if (snapshot.Sessions.Length == 0)
        {
            silent = new SilentAudioSession();
            if (silent.Open() && silent.Start())
            {
                Thread.Sleep(500);
                probe.Refresh();
                snapshot = probe.Current;
                Console.WriteLine($"  （当时没有应用发声，已开一条全静音流制造会话 → 现在 {snapshot.Sessions.Length} 个）");
            }
            else
            {
                Console.WriteLine($"  （无法制造静音会话：{silent.Diagnostic}）");
            }
        }

        Console.WriteLine($"  可用：{snapshot.Available}｜会话数：{snapshot.Sessions.Length}");
        if (snapshot.Note.Length > 0) Console.WriteLine($"  说明：{snapshot.Note}");

        foreach (var session in snapshot.Sessions)
        {
            Console.WriteLine($"    · {session.Name,-24} pid={session.ProcessId,-6} {session.State,-8} " +
                              $"音量 {session.Volume * 100f,3:F0}%{(session.Muted ? " 静音" : "")} " +
                              $"图标 {(session.Icon != null ? session.Icon.Width + "×" + session.Icon.Height : "无")}");
        }

        // 图标链路诊断：行里显示「图标 无」时看这一行
        var iconProbe = snapshot.Sessions.FirstOrDefault(s => s.ExePath.Length > 0);
        if (iconProbe != null)
        {
            IntPtr large = IntPtr.Zero, small = IntPtr.Zero;
            uint count = PluginWin32.ExtractIconEx(iconProbe.ExePath, 0, out large, out small, 1);
            var bitmap = IconRenderer.FromIconHandle(large != IntPtr.Zero ? large : small, 32);
            Console.WriteLine($"  图标链路：exe「{iconProbe.ExePath}」ExtractIconEx={count} " +
                              $"large=0x{large.ToInt64():X} small=0x{small.ToInt64():X} " +
                              $"位图={(bitmap != null ? bitmap.Width + "×" + bitmap.Height : "null")}");
            if (large != IntPtr.Zero) PluginWin32.DestroyIcon(large);
            if (small != IntPtr.Zero) PluginWin32.DestroyIcon(small);
        }

        var target = snapshot.Sessions.FirstOrDefault(s => !s.IsSystemSounds) ?? snapshot.Sessions.FirstOrDefault();
        if (target == null)
        {
            Console.WriteLine("  没有会话可做写入往返。原始链路：");
            Console.WriteLine(AudioSessionProbe.DumpRaw());
            Console.WriteLine(NAudioReference.DumpGap());
            Console.WriteLine("  参照实现（NAudio 自己的封装）：");
            Console.WriteLine(NAudioReference.Dump());
            silent?.Dispose();
            Console.WriteLine();
            return;
        }

        float original = target.Volume;
        float probeValue = original > 0.5f ? 0.32f : 0.68f;

        bool wrote = probe.SetVolume(target.Key, probeValue);
        probe.Refresh();
        float readBack = probe.Current.Sessions.FirstOrDefault(s => s.Key == target.Key)?.Volume ?? -1f;

        probe.SetVolume(target.Key, original);
        probe.Refresh();
        var afterRestore = probe.Current.Sessions.FirstOrDefault(s => s.Key == target.Key);

        Console.WriteLine($"  写入往返（{target.Name}）：原始 {original * 100f:F0}% → 写 {probeValue * 100f:F0}% " +
                          $"{(wrote ? "成功" : "失败 ← " + probe.LastDiagnostic)}");
        Console.WriteLine($"  读回：{readBack * 100f:F0}%（期望 {probeValue * 100f:F0}%，容差 3%）" +
                          $"{(Math.Abs(readBack - probeValue) <= 0.03f ? " ✓" : " ❌")}");
        Console.WriteLine($"  复原：{(afterRestore != null ? (afterRestore.Volume * 100f).ToString("F0") + "%" : "会话已消失")}");

        silent?.Dispose();
        Console.WriteLine();
    }

    /// <summary>
    /// 岛体几何与「滚轮接管判据」实测。
    ///
    /// 滚轮钩子靠 <c>WindowFromPoint(光标) == 岛体窗口</c> 判断该不该接管。这个判据成立的前提是
    /// **分层窗口的完全透明像素对 WindowFromPoint 不可见** —— 岛体窗口实测是 2000×220 的整块
    /// 画布，若透明像素也算命中，钩子就会吞掉整条屏幕顶边的滚轮。这里逐行扫描把前提钉住。
    /// </summary>
    private static void RunIslandGeometry()
    {
        Console.WriteLine("── ③ 岛体几何 / 滚轮接管判据 ──");

        IntPtr island = PluginWin32.FindWindow("NotchPeninsulaClass", null);
        if (island == IntPtr.Zero || !PluginWin32.IsWindow(island))
        {
            Console.WriteLine("  宿主未运行（找不到 NotchPeninsulaClass 窗口）→ 跳过");
            Console.WriteLine();
            return;
        }

        if (!PluginWin32.GetWindowRect(island, out var rect))
        {
            Console.WriteLine("  取窗口矩形失败 → 跳过");
            Console.WriteLine();
            return;
        }

        int windowWidth = rect.right - rect.left;
        Console.WriteLine($"  岛体窗口 {rect.left},{rect.top} .. {rect.right},{rect.bottom}（{windowWidth}×{rect.bottom - rect.top}）");

        int widestSpan = 0;
        int rowsWithHits = 0;

        for (int y = rect.top; y < rect.bottom; y += 8)
        {
            int first = int.MinValue, last = int.MinValue, count = 0;
            for (int x = rect.left; x < rect.right; x += 2)
            {
                if (PluginWin32.WindowFromPoint(new PluginWin32.POINT { x = x, y = y }) != island) continue;
                if (first == int.MinValue) first = x;
                last = x;
                count++;
            }

            if (count == 0) continue;
            rowsWithHits++;
            int span = last - first + 2;
            widestSpan = Math.Max(widestSpan, span);
            Console.WriteLine($"    y={y,4}：命中 {span,5}px   x={first}..{last}");
        }

        // 左侧空白处必须不命中原窗口 —— 这是「零误伤」的关键断言
        bool blankHitsIsland = PluginWin32.WindowFromPoint(new PluginWin32.POINT { x = rect.left + 5, y = rect.top + 8 }) == island;

        Console.WriteLine($"  有命中的行数：{rowsWithHits}｜最宽命中跨度：{widestSpan}px（窗口宽 {windowWidth}）");
        Console.WriteLine($"  断言：可见区域窄于窗口（透明像素不算命中）→ {(widestSpan > 0 && widestSpan < windowWidth ? "成立 ✓" : "❌ 不成立，滚轮接管会误伤整个顶边")}");
        Console.WriteLine($"  断言：窗口左侧空白处不命中岛体 → {(blankHitsIsland ? "❌ 命中，判据不可靠" : "不命中 ✓")}");
        Console.WriteLine();
    }

    /// <summary>
    /// 组件契约自检：① 宿主字体面是进程级共享资源（插件释放它 = 宿主闪退）；
    /// ② 组件的「绘制」与「命中」必须落在同一套坐标系上。
    ///
    /// ② 是真出过问题的点：宿主传给 <c>Draw</c> 的 rect 是**岛内绝对坐标**（Left 可非 0），
    /// 而传给 <c>HitTest</c> 的 x/y 是**相对组件左上角**的坐标。当时布局按绝对坐标算、
    /// 命中按相对坐标比 ⇒「点击没有任何反应」。这里用 Left=137 的矩形复现宿主条件并断言命中。
    /// </summary>
    private static void RunWidgetContract()
    {
        Console.WriteLine("── ④ 组件契约自检 ──");

        bool sameInstance = ReferenceEquals(FontConfig.Normal, FontConfig.Normal);
        Console.WriteLine($"  FontConfig.Normal 两次取到同一实例：{sameInstance}（true ⇒ 进程级共享，插件绝不能 Dispose）");

        var host = new FakeHost();
        var state = new VolumeState(host);
        state.Options.Load();
        var widget = new VolumeWidget(state);

        const float left = 137f;          // 非 0，复现宿主在岛内的实际偏移
        var rect = SKRect.Create(left, 0f, widget.MeasureWidth(35f), 35f);
        Console.WriteLine($"  组件宽度 {rect.Width:F1}，占位矩形 Left={left}");

        using (var recorder = new SKPictureRecorder())
        {
            var canvas = recorder.BeginRecording(rect);
            var frame = new WidgetFrame(host.CurrentTheme, 255, 0f, null, false);
            widget.Draw(canvas, rect, frame);
            using var recorded = recorder.EndRecording();
        }

        float midY = rect.Height * 0.5f;
        var center = widget.HitTest(rect.Width * 0.5f, midY, rect);
        var outside = widget.HitTest(rect.Width + 20f, midY, rect);

        Console.WriteLine($"  组件中心命中：{center.Action ?? "未命中"}（期望 mute）{(center.Action == "mute" ? "✓" : "❌")}");
        Console.WriteLine($"  组件右侧之外：{(outside.IsHit ? "❌ 误命中 " + outside.Action : "未命中 ✓")}");

        int failures = 0;
        foreach (int count in state.DrawFailureCounts.Values) failures += count;
        Console.WriteLine($"  绘制过程异常数：{failures}（应为 0）");

        // 滚轮钩子在无窗口环境下的自检：安装 → 卸载，确认不会残留
        var hook = new NpsVolumeControl.Input.WheelHook(state.Log, _ => true, (_, _) => true, _ => { });
        hook.Start();
        Thread.Sleep(120);
        hook.Dispose();
        Console.WriteLine("  滚轮钩子安装/卸载：已执行（详见插件日志）");
        Console.WriteLine();

        // 滚轮路由纯函数：详情页活跃时按进度条矩形分发，非进度条区域滚动列表
        RunWheelRouting();

        // 收起态悬浮判定区的收敛性（防「逐帧自激频闪」回归）
        RunHoverZone();
    }

    /// <summary>
    /// 悬浮判定区自检：复刻宿主逐帧给宽度的真实时序，验证状态机**不会逐帧翻转**。
    ///
    /// 回归背景：上一版用「当前悬浮态」决定判定区宽度，而宽度要等宿主重测 + 弹簧动画，
    /// 于是形成「展开 → 判定区收回 → 光标落到区外 → 收起 → 判定区又扩开」的每帧振荡，
    /// 现象是百分比文字频闪、图标每秒跳几十次 22px，点击自然点不中。
    /// </summary>
    private static void RunHoverZone()
    {
        Console.WriteLine("── ⑥ 收起态悬浮判定区（收敛性）──");

        const float idleSlot = 19f;      // 17 + 2×AutoPadX
        const float hoverSlot = 63.5f;   // 61.5 + 2×AutoPadX
        const float anchor = 100f;       // 收起态槽左边界
        const float cursorX = 128f;      // 停在图标右侧的百分比区
        const float cursorY = 16f;

        bool hovered = false;
        bool anchored = true;
        float zoneAnchor = anchor;
        int flips = 0;

        for (int frame = 0; frame < 12; frame++)
        {
            // 前两帧宿主还没重测（仍是窄槽），第 3 帧起给出展开槽：
            // 居中布局下左边界左移 (63.5-19)/2 = 22.25
            bool expandedSlot = frame >= 2;
            float left = expandedSlot ? anchor - (hoverSlot - idleSlot) / 2f : anchor;
            float width = expandedSlot ? hoverSlot : idleSlot;
            var slot = new SKRect(left, 0f, left + width, 32f);

            if (!NpsVolumeControl.VolumeWidget.SlotLooksExpanded(width))
            {
                zoneAnchor = left;
                anchored = true;
            }

            bool now = anchored && NpsVolumeControl.VolumeWidget.InHoverZone(zoneAnchor, slot, cursorX, cursorY);
            if (now != hovered) flips++;
            hovered = now;
        }

        Check("窄槽期间不翻转（旧版在此逐帧振荡）", flips <= 1, flips == 0 ? "0 次翻转" : $"{flips} 次翻转");
        Check("12 帧后仍判定为悬浮", hovered, $"hovered={hovered}");

        // 光标在判定区外（右侧空白）：必须一直不悬浮
        bool anyHover = false;
        for (int frame = 0; frame < 12; frame++)
        {
            bool expandedSlot = frame >= 2;
            float left = expandedSlot ? anchor - (hoverSlot - idleSlot) / 2f : anchor;
            float width = expandedSlot ? hoverSlot : idleSlot;
            var slot = new SKRect(left, 0f, left + width, 32f);
            if (NpsVolumeControl.VolumeWidget.InHoverZone(anchor, slot, anchor + hoverSlot, cursorY)) anyHover = true;
        }
        Check("判定区右侧之外不悬浮", !anyHover, anyHover ? "❌ 误判为悬浮" : "未悬浮");

        // 展开后左边界左移 22.25，判定区必须仍然覆盖原来的锚点区间
        var expanded = new SKRect(anchor - (hoverSlot - idleSlot) / 2f, 0f,
            anchor - (hoverSlot - idleSlot) / 2f + hoverSlot, 32f);
        Check("展开后仍覆盖判定区左缘",
            NpsVolumeControl.VolumeWidget.InHoverZone(anchor, expanded, anchor - 22f, cursorY), "");
        Check("展开后右缘仍覆盖到百分比末尾",
            NpsVolumeControl.VolumeWidget.InHoverZone(anchor, expanded, anchor + hoverSlot - 23f, cursorY), "");

        Console.WriteLine();

        static void Check(string label, bool ok, string detail)
            => Console.WriteLine($"  {label}：{(ok ? "✓" : "❌ " + detail)}");
    }

    /// <summary>
    /// 滚轮路由自检（<see cref="NpsVolumeControl.Input.WheelHook.Route"/> 纯函数，不碰系统输入）：
    /// 验证「悬浮进度条 → 调对应应用 / 悬浮详情页其它区域 → 滚动列表 / 详情页外 → 放行 /
    /// 目标表过期 → 退回收起态主音量候选」，以及三条回归用例：
    ///   · 目标表新鲜但光标落在岛体上（详情页残留目标不得屏蔽收起态主音量）；
    ///   · 收起态矩形 4 秒没有绘制续期，仅靠心跳续期仍然有效；
    ///   · 屏幕坐标经换算快照折回岛内逻辑坐标后仍能命中（多 DPI 场景）。
    /// </summary>
    private static void RunWheelRouting()
    {
        Console.WriteLine("── ⑤ 滚轮路由（详情页目标表）──");

        var master = new NpsVolumeControl.Input.WheelTarget { Rect = new SKRect(100, 100, 300, 130), IsMaster = true };
        var session = new NpsVolumeControl.Input.WheelTarget { Rect = new SKRect(100, 150, 300, 180), Key = "app-a" };
        var targets = new NpsVolumeControl.Input.WheelTargets
        {
            Stamp = 10_000,
            DetailRect = new SKRect(50, 50, 450, 250),
            Entries = new[] { master, session },
        };

        Check("悬浮会话进度条 → Session", Route(targets, 10_100, 200, 165), ("Session", 1));
        Check("悬浮主滑块 → Session(主音量条目)", Route(targets, 10_100, 200, 115), ("Session", 0));
        Check("详情页空白处 → Scroll", Route(targets, 10_100, 60, 60), ("Scroll", -1));
        Check("详情页外 → Pass", Route(targets, 10_100, 1000, 1000), ("Pass", -1));

        // 收起态：只有悬浮在音量组件自己的矩形上才接管；岛上其它位置一律放行
        var collapse = new SKRect(300, 0, 380, 40);
        Check("收起态悬浮音量组件 → Master", Route(null, 10_100, 340, 20, collapse, 10_000), ("Master", -1));
        Check("收起态悬浮岛体其它位置 → Pass", Route(null, 10_100, 100, 20, collapse, 10_000), ("Pass", -1));
        Check("收起态无上报矩形 → Pass", Route(null, 10_100, 340, 20), ("Pass", -1));
        Check("目标表过期 + 组件矩形命中 → Master", Route(targets, 10_600, 340, 20, collapse, 10_550), ("Master", -1));
        Check("目标表过期 + 无组件矩形 → Pass", Route(targets, 10_600, 200, 165), ("Pass", -1));

        // 回归①：详情页目标表新鲜，但光标落在收起态组件上 —— 旧版在这里直接 return Pass
        Check("目标表新鲜 + 滚岛体组件 → Master", Route(targets, 10_100, 340, 20, collapse, 10_100), ("Master", -1));

        // 回归②：宿主整帧跳过绘制 4 秒，组件矩形只靠心跳续期（旧版 500ms 就过期 → Pass）
        Check("组件矩形 4 秒未绘制只有心跳 → Master", Route(null, 14_000, 340, 20, collapse, 14_000), ("Master", -1));
        Check("组件矩形 6 秒无任何续期 → Pass", Route(null, 16_000, 340, 20, collapse, 10_000), ("Pass", -1));

        // 回归③：换算快照 scale=1.5 / 原点(100,200)，屏幕 (610,230) 折回岛内 (340,20)
        var map = new NpsVolumeControl.Input.IslandScreenMap(1.5, 100, 200);
        Check("屏幕坐标按换算折回逻辑坐标 → Master", Route(null, 10_100, 610, 230, collapse, 10_000, map), ("Master", -1));
        Check("换算后落在岛体其它位置 → Pass", Route(null, 10_100, 610, 290, collapse, 10_000, map), ("Pass", -1));

        Console.WriteLine();

        static (NpsVolumeControl.Input.WheelHook.WheelRoute Route, int EntryIndex) Route(
            NpsVolumeControl.Input.WheelTargets? targets, long now, int x, int y,
            SKRect? collapseRect = null, long collapseStamp = 0,
            NpsVolumeControl.Input.IslandScreenMap map = default)
            => NpsVolumeControl.Input.WheelHook.Route(targets, now, x, y, collapseRect, collapseStamp, map);

        static void Check(string label, (NpsVolumeControl.Input.WheelHook.WheelRoute Route, int EntryIndex) actual,
            (string, int) expected)
        {
            bool ok = actual.Route.ToString() == expected.Item1 && actual.EntryIndex == expected.Item2;
            Console.WriteLine($"  {label}：{(ok ? "✓" : $"❌ 实际 {actual.Route}/{actual.EntryIndex}，期望 {expected.Item1}/{expected.Item2}")}");
        }
    }
}
