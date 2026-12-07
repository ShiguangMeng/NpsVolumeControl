using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using NpsVolumeControl.Native;
using SkiaSharp;

namespace NpsVolumeControl.Input;

/// <summary>滚轮接管目标：详情页里的一条进度条（岛内逻辑坐标）。</summary>
internal sealed class WheelTarget
{
    /// <summary>进度条的岛内逻辑矩形（命中框，比可见轨道略高便于滚中）。</summary>
    public SKRect Rect;

    /// <summary>true = 主音量滑块（<see cref="Key"/> 为空）；false = 音量合成器里某个应用的进度条。</summary>
    public bool IsMaster;

    /// <summary>会话标识（<see cref="Probes.AudioSessionInfo.Key"/>）。</summary>
    public string Key = "";
}

/// <summary>
/// 详情页上报的「滚轮接管目标表」。由渲染线程每帧重建（进度条会随列表滚动 / 窗口移动），
/// 钩子线程只读快照；<see cref="Stamp"/> 用于判活 —— 详情页收起后不再更新，
/// 超过 <see cref="StaleAfterMs"/> 即视为收起，滚轮退回「整岛调主音量」的收起态行为。
/// </summary>
internal sealed class WheelTargets
{
    /// <summary>详情页目标表的有效期。详情页打开时宿主每帧重画，正常路径下远小于此值。</summary>
    public const int StaleAfterMs = 500;

    public long Stamp;
    public SKRect DetailRect;
    public WheelTarget[] Entries = Array.Empty<WheelTarget>();
}

/// <summary>
/// 岛内逻辑坐标 ↔ 屏幕物理坐标的换算快照。
///
/// 缓存里只存**岛内逻辑矩形**，命中当下才用本快照换算成屏幕坐标：岛体移动窗口、换 DPI、
/// 换显示器时逻辑矩形不用重算，换算基准由渲染线程每帧一并上报，不会整体错位。
/// </summary>
internal readonly struct IslandScreenMap
{
    public static readonly IslandScreenMap Identity = new(1.0, 0, 0);

    /// <summary>窗口 DPI / 96（宿主 Per-Monitor V2，窗口物理尺寸 = 逻辑尺寸 × 缩放）。</summary>
    public readonly double Scale;

    /// <summary>窗口左上角的屏幕物理坐标。</summary>
    public readonly double OriginX;
    public readonly double OriginY;

    public IslandScreenMap(double scale, double originX, double originY)
    {
        Scale = scale > 0 ? scale : 1.0;
        OriginX = originX;
        OriginY = originY;
    }

    /// <summary>屏幕物理 X → 岛内逻辑 X。</summary>
    public float ToLogicalX(int screenX) => (float)((screenX - OriginX) / Scale);

    /// <summary>屏幕物理 Y → 岛内逻辑 Y。</summary>
    public float ToLogicalY(int screenY) => (float)((screenY - OriginY) / Scale);
}

/// <summary>换算快照的原子载体：<see cref="IslandScreenMap"/> 是 24 字节结构体，引用赋值才不会被撕裂。</summary>
internal sealed class IslandScreenMapBox
{
    public static readonly IslandScreenMapBox Identity = new(IslandScreenMap.Identity);

    public readonly IslandScreenMap Map;

    public IslandScreenMapBox(IslandScreenMap map) => Map = map;
}

/// <summary>取岛体窗口的当前换算快照。收起态组件与详情页上报滚轮目标时共用，避免两处各写一套换算而漂移。</summary>
internal static class WheelScreenMap
{
    /// <summary>窗口不存在 / 取不到矩形时返回 false（调用方据此停止接管）。</summary>
    public static bool TryGetMap(IntPtr island, out IslandScreenMap map)
    {
        map = IslandScreenMap.Identity;
        if (island == IntPtr.Zero || !Win32.GetWindowRect(island, out var win)) return false;

        int dpi = Win32.GetDpiForWindow(island);
        map = new IslandScreenMap(dpi > 0 ? dpi / 96.0 : 1.0, win.left, win.top);
        return true;
    }
}

/// <summary>
/// 低层鼠标钩子：接管岛体上的滚轮。
///
/// ★ 为什么必须自己装钩子 ★
/// 宿主的插件契约不向插件转发滚轮消息：<c>IWidget</c> 只有 HitTest / OnLeftClick / OnRightClick，
/// 而 <c>NotchWindow</c> 的窗口过程根本不处理 <c>WM_MOUSEWHEEL</c>。
/// 也就是说「岛上滚轮」在契约内没有出口，只能由插件在自己进程内装 <c>WH_MOUSE_LL</c>。
///
/// ★ 两种接管模式（都以「光标落在本插件 UI 上」为前提）★
///   · 详情页展开（目标表新鲜）：悬浮在进度条上 → 调对应会话 / 主音量；
///     悬浮在详情页其它区域 → 滚动会话列表；详情页之外 → 完全放行。
///   · 收起态：光标在**音量组件的逻辑矩形**内（再经 WindowFromPoint 复核确实落在岛体上）→ 调主音量；
///     岛上其它任何位置（时钟、媒体、其它插件）都不接管 —— 接管范围与本插件的可见 UI 严格一致。
///
/// ★ 三条线程，各管一件事 ★
///   · 钩子线程：只装钩子 + 跑消息循环。回调里只做「判位置 → 入队 → 发信号」，绝不碰 COM。
///     低层钩子位于系统鼠标输入路径上，回调一旦阻塞（音频设备休眠后的首次写入可达数百毫秒），
///     系统会按 <c>LowLevelHooksTimeout</c> 把钩子**静默摘除**：从此滚轮彻底哑掉、日志一个字都没有，
///     同时全系统的鼠标消息都会被拖慢（表现为「点一下没反应、点第二下才动」）。
///   · 工作线程：等信号 → 取队列 → 真正调 Core Audio。慢也只慢这一条线程。
///   · 看门狗线程：钩子线程死了就重建；并且每 <see cref="ReloadIntervalMs"/> 让钩子线程重装一次钩子，
///     把「系统静默摘钩」从「永久失效（只能重载插件）」压缩成「最多一个重装周期」。
///
/// ★ 矩形缓存只存岛内逻辑坐标 ★
/// 宿主会整帧跳过绘制（穿透淡出 / 自动隐藏到全透明满 500ms），此时组件 Draw 不被调用。
/// 因此矩形的存活不靠「宿主这一帧画没画」，而由看门狗线程独立续期（<see cref="WatchLoop"/>）。
/// </summary>
internal sealed class WheelHook : IDisposable
{
    /// <summary>岛体窗口的窗口类名（宿主 <c>NotchWindow</c> 注册的类）。</summary>
    private const string IslandWindowClass = "NotchPeninsulaClass";

    private const uint WM_QUIT = 0x0012;

    /// <summary>单次最多应用的档数：拖动滚轮会攒下很多档，限幅避免一次跳到两端。</summary>
    private const int MaxTicksPerBurst = 20;

    /// <summary>钩子定期重装周期（把系统静默摘钩的影响限制在一个周期内）。</summary>
    private const long ReloadIntervalMs = 30_000;

    /// <summary>钩子当前没装上时的重装间隔（失败要尽快重试，不能等一整个周期）。</summary>
    private const long ReloadRetryMs = 3_000;

    private const int WatchdogIntervalMs = 200;

    /// <summary>钩子线程重建的最小间隔（崩溃循环不该变成每 200ms 起一条新线程）。</summary>
    private const int RestartMinIntervalMs = 1_000;

    /// <summary>钩子装不上时的重试间隔（音频/输入子系统偶发失败，不该永久放弃）。</summary>
    private const int InstallRetryMs = 5_000;

    /// <summary>收起态矩形的安全网有效期。正常路径由每帧 Draw 续期，只有宿主整帧跳过时才靠心跳顶住。</summary>
    public const int CollapseStaleMs = 5_000;

    private readonly PluginLog _log;
    private readonly Func<int, bool> _applyMasterTicks;
    private readonly Func<string, int, bool> _applySessionTicks;
    private readonly Action<int> _applyScrollRows;

    /// <summary>钩子线程 → 工作线程的动作队列。入队是 lock-free 的，回调里可安全调用。</summary>
    private readonly ConcurrentQueue<WheelAction> _actions = new();
    private readonly AutoResetEvent _applySignal = new(false);
    private readonly ManualResetEventSlim _hookReady = new(false);

    private Thread? _hookThread;
    private Thread? _applyThread;
    private Thread? _watchThread;
    private volatile uint _hookThreadId;

    private IntPtr _hook;

    /// <summary>钩子当前是否装着（钩子线程写、看门狗读），决定重装间隔。</summary>
    private volatile bool _hooked;
    private Win32.HookProc? _hookProc;      // 必须持有引用：委托被 GC 回收会让钩子悬空
    private volatile bool _running;

    /// <summary>连续安装失败的日志只留第一条：重试间隔 5 秒，每轮都写会把宿主日志刷爆。</summary>
    private bool _installFailureLogged;

    /// <summary>「钩子就绪」是否已经进过宿主日志：定期重装不该每 30 秒刷一行。</summary>
    private bool _readyLogged;

    private volatile IntPtr _islandWindow;
    private volatile IslandScreenMapBox _map = IslandScreenMapBox.Identity;

    // 光标屏幕坐标（钩子回调里顺手记录）。收起态组件用它把「展开触发区」扩大到
    // 展开后组件真正覆盖的范围 —— 宿主只按组件槽矩形判悬浮，槽窄时鼠标停在
    // 图标右侧的百分比区不算悬浮，点击会整片落空（右键甚至会落到宿主设置）。
    private int _cursorX;
    private int _cursorY;
    private volatile bool _cursorKnown;

    private volatile WheelTargets? _targets;

    private sealed class CollapseState
    {
        public readonly SKRect Rect;
        public CollapseState(SKRect rect) => Rect = rect;
    }

    /// <summary>收起态音量组件的岛内逻辑矩形（引用赋值原子，渲染线程每帧替换）+ 时间戳。</summary>
    private volatile CollapseState? _collapseState;
    private long _collapseStamp;

    private readonly record struct WheelAction(WheelRoute Kind, string Key, int Ticks);

    public WheelHook(PluginLog log, Func<int, bool> applyMasterTicks,
        Func<string, int, bool> applySessionTicks, Action<int> applyScrollRows)
    {
        _log = log;
        _applyMasterTicks = applyMasterTicks;
        _applySessionTicks = applySessionTicks;
        _applyScrollRows = applyScrollRows;
    }

    /// <summary>岛体窗口句柄（后台节拍刷新）。组件与详情页上报逻辑坐标前用它取换算快照。</summary>
    public IntPtr IslandWindow => _islandWindow;

    /// <summary>
    /// 最近一次鼠标事件的屏幕物理坐标（由钩子回调记录）。钩子没装上 / 还没收到过鼠标消息时返回 false。
    /// 收起态组件用它扩大展开触发区（见 <c>VolumeWidget.ResolveHovered</c>）。
    /// </summary>
    public bool TryGetCursorScreen(out int x, out int y)
    {
        x = _cursorX;
        y = _cursorY;
        return _cursorKnown;
    }

    public void Start()
    {
        if (_hookThread != null) return;

        _running = true;

        _hookThread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "NpsVolumeControl.WheelHook",
        };
        _hookThread.Start();

        _applyThread = new Thread(ApplyLoop)
        {
            IsBackground = true,
            Name = "NpsVolumeControl.WheelApply",
        };
        _applyThread.Start();

        _watchThread = new Thread(WatchLoop)
        {
            IsBackground = true,
            Name = "NpsVolumeControl.WheelWatch",
        };
        _watchThread.Start();
    }

    /// <summary>刷新岛体窗口句柄（由后台刷新节拍调用）。窗口不复存在时置零即停止接管。</summary>
    public void RefreshIslandWindow()
    {
        try
        {
            IntPtr found = Win32.FindWindow(IslandWindowClass, null);
            _islandWindow = Win32.IsWindow(found) ? found : IntPtr.Zero;
        }
        catch { _islandWindow = IntPtr.Zero; }
    }

    /// <summary>渲染线程每帧调用（成功取到换算快照时）：更新逻辑坐标 ↔ 屏幕坐标的换算基准。</summary>
    public void UpdateScreenMap(IslandScreenMap map) => _map = new IslandScreenMapBox(map);

    /// <summary>渲染线程每帧调用（详情页 Draw 末尾）：更新目标表快照。</summary>
    public void UpdateTargets(WheelTargets? targets)
    {
        _targets = targets;

        // 详情页与收起态组件不会同屏：目标表有效即意味岛体已展开，收起态矩形当场作废，
        // 免得详情页刚打开的几秒里，光标落在旧图标位置上仍在偷偷改主音量。
        if (targets != null) _collapseState = null;
    }

    /// <summary>
    /// 渲染线程每帧调用（收起态组件 Draw）：上报音量组件的岛内逻辑矩形。
    /// 传 null 即清除（组件不可见 / 换算失败，此时收起态不接管任何滚轮）。
    /// </summary>
    public void UpdateCollapseRect(SKRect? rect)
    {
        if (!rect.HasValue)
        {
            _collapseState = null;
            return;
        }

        _collapseState = new CollapseState(rect.Value);
        Interlocked.Exchange(ref _collapseStamp, Environment.TickCount64);

        // 收起态组件被画出来 ⇒ 岛体处于收起态 ⇒ 详情页目标表必然已失效，当场清掉，
        // 免得残留条目把「收起态滚主音量」屏蔽到过期为止。
        _targets = null;
    }

    /// <summary>
    /// 后台刷新节拍调用：详情页已经不活跃时清掉可能残留的滚轮目标表，
    /// 免得旧的进度条矩形把「收起态滚主音量」屏蔽到过期为止。
    /// （收起态矩形的存活由看门狗线程独立续期，见 <see cref="WatchLoop"/>。）
    /// </summary>
    public void SyncDetailState(bool detailPageActive)
    {
        if (!detailPageActive) _targets = null;
    }

    public void Dispose()
    {
        _running = false;

        try
        {
            if (_hookReady.Wait(400))
            {
                uint id = _hookThreadId;
                if (id != 0) Win32.PostThreadMessage(id, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            }
        }
        catch { }

        try { _applySignal.Set(); } catch { }

        try { _hookThread?.Join(600); } catch { }
        try { _applyThread?.Join(600); } catch { }
        try { _watchThread?.Join(600); } catch { }

        _hookThread = null;
        _applyThread = null;
        _watchThread = null;
        _hookThreadId = 0;

        _collapseState = null;
        _targets = null;
        _map = IslandScreenMapBox.Identity;

        while (_actions.TryDequeue(out _)) { }
    }

    // ── 路由判定（static 纯函数，便于自检） ───────────────────────────────

    public enum WheelRoute { Pass, Master, Session, Scroll }

    /// <summary>
    /// 滚轮事件路由：详情页活跃时按目标表分发；收起态只在**音量组件矩形**内接管（Master 候选，
    /// 由调用方再用 WindowFromPoint 复核确实落在岛体上）；其余一律放行。
    ///
    /// 详情页活跃但光标不在其轨道上时**不能直接放行** —— 还要继续判收起态矩形，
    /// 否则详情页残留的目标会把「收起态滚主音量」整片屏蔽。
    /// <paramref name="map"/> 把屏幕坐标换算成岛内逻辑坐标后与缓存矩形比较。
    /// internal 供自检直接验证。
    /// </summary>
    internal static (WheelRoute Route, int EntryIndex) Route(
        WheelTargets? targets, long nowTick, int x, int y,
        SKRect? collapseRect = null, long collapseStamp = 0,
        IslandScreenMap map = default)
    {
        if (map.Scale <= 0) map = IslandScreenMap.Identity;

        float lx = map.ToLogicalX(x);
        float ly = map.ToLogicalY(y);

        if (targets != null && nowTick - targets.Stamp <= WheelTargets.StaleAfterMs)
        {
            for (int i = 0; i < targets.Entries.Length; i++)
            {
                if (targets.Entries[i].Rect.Contains(lx, ly)) return (WheelRoute.Session, i);
            }
            if (targets.DetailRect.Contains(lx, ly)) return (WheelRoute.Scroll, -1);
        }

        // 收起态：只有悬浮在音量组件自己的矩形上才接管
        if (collapseRect.HasValue && nowTick - collapseStamp <= CollapseStaleMs &&
            collapseRect.Value.Contains(lx, ly))
        {
            return (WheelRoute.Master, -1);
        }
        return (WheelRoute.Pass, -1);
    }

    // ── 钩子线程 ─────────────────────────────────────────────────────────

    private void HookThreadMain()
    {
        _hookThreadId = Win32.GetCurrentThreadId();
        _hookProc = OnMouseEvent;   // 保存字段引用，避免委托被回收

        while (_running && !InstallHook()) Thread.Sleep(InstallRetryMs);
        _hookReady.Set();
        if (!_running) return;

        while (_running && Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == Win32.WM_APP_RELOAD_HOOK)
            {
                ReloadHook();
                continue;   // 自定义消息不派发
            }

            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }

        RemoveHook();
        _log.Add("滚轮钩子线程已退出");
    }

    private bool InstallHook()
    {
        try
        {
            _hook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _hookProc!, Win32.GetModuleHandle(null), 0);
        }
        catch
        {
            _hook = IntPtr.Zero;
        }

        if (_hook == IntPtr.Zero)
        {
            _hooked = false;
            _readyLogged = false;
            if (!_installFailureLogged)
            {
                _installFailureLogged = true;
                _log.Key($"滚轮钩子安装失败（错误 {Marshal.GetLastWin32Error()}）：岛上滚轮调音量不可用");
            }
            return false;
        }

        _hooked = true;
        _installFailureLogged = false;

        // 重装是 30 秒一次的例行动作，只有「第一次装上 / 从失败中恢复」才值得进宿主日志
        if (!_readyLogged)
        {
            _readyLogged = true;
            _log.Key("滚轮钩子就绪：收起态在岛体上滚动调主音量；详情页悬浮进度条调对应应用");
        }
        return true;
    }

    private void RemoveHook()
    {
        _hooked = false;
        if (_hook == IntPtr.Zero) return;
        try { Win32.UnhookWindowsHookEx(_hook); } catch { }
        _hook = IntPtr.Zero;
    }

    /// <summary>
    /// 重装钩子。系统会在回调超时（<c>LowLevelHooksTimeout</c>）时把低级钩子静默摘掉且不报错，
    /// 定期重装是唯一能把「永久失效」变成「最多一个周期」的手段。在本线程执行，消息循环不中断。
    /// 失败原因由 <see cref="InstallHook"/> 落一条宿主日志，这里只留内存缓冲，避免重试刷屏。
    /// </summary>
    private void ReloadHook()
    {
        RemoveHook();
        if (InstallHook()) return;
        _log.Add("滚轮钩子重装失败，稍后自动重试");
    }

    // ── 看门狗线程 ───────────────────────────────────────────────────────

    private void WatchLoop()
    {
        long lastReload = Environment.TickCount64;
        long lastRestart = 0;
        long lastRestartLog = 0;

        while (_running)
        {
            try
            {
                Thread.Sleep(WatchdogIntervalMs);
                if (!_running) break;

                // 收起态矩形的存活不能只靠宿主绘制：宿主在穿透淡出 / 自动隐藏到全透明后
                // 会整帧跳过绘制，组件 Draw 不再被调用。看门狗在这里独立续期，
                // 与「后台采样节拍」的间隔（用户可调到 10 秒）完全解耦。
                if (_collapseState != null) Interlocked.Exchange(ref _collapseStamp, Environment.TickCount64);

                long now = Environment.TickCount64;
                var thread = _hookThread;
                if (thread == null || !thread.IsAlive)
                {
                    // 线程若在启动阶段就崩，重建间隔必须拉开，否则会变成 200ms 一次的重启风暴
                    if (now - lastRestart < RestartMinIntervalMs) continue;
                    lastRestart = now;

                    _log.Add("滚轮钩子线程已退出（由看门狗重建）");
                    if (now - lastRestartLog >= 5_000)
                    {
                        lastRestartLog = now;
                        _log.Key("滚轮钩子线程已退出（由看门狗重建）");
                    }

                    _hookReady.Reset();
                    var rebuilt = new Thread(HookThreadMain)
                    {
                        IsBackground = true,
                        Name = "NpsVolumeControl.WheelHook",
                    };
                    _hookThread = rebuilt;
                    rebuilt.Start();
                    lastReload = now;
                    continue;
                }

                if (now - lastReload < (_hooked ? ReloadIntervalMs : ReloadRetryMs)) continue;

                lastReload = now;
                uint id = _hookThreadId;
                if (id == 0) continue;
                if (!Win32.PostThreadMessage(id, Win32.WM_APP_RELOAD_HOOK, IntPtr.Zero, IntPtr.Zero))
                    _log.Add("滚轮钩子重装请求投递失败（看门狗下个周期重建线程）");
            }
            catch (Exception ex)
            {
                try { _log.Error("滚轮钩子看门狗异常", ex); } catch { }
            }
        }
    }

    // ── 工作线程：真正落地音量写入 ────────────────────────────────────────

    private void ApplyLoop()
    {
        while (_running)
        {
            try { _applySignal.WaitOne(250); } catch { return; }
            if (!_running) break;

            try { FlushPending(); }
            catch (Exception ex)
            {
                try { _log.Error("滚轮音量应用异常", ex); } catch { }
            }
        }

        try { FlushPending(); } catch { }
    }

    /// <summary>
    /// 取走队列里的全部动作并按目标合并：连续滚动的多档只落一次 Core Audio，减少设备往返。
    /// 会话键在入队时就已解析，这里不再依赖目标表是否还在。
    /// </summary>
    private void FlushPending()
    {
        int masterTicks = 0;
        int scrollRows = 0;
        string sessionKey = "";
        int sessionTicks = 0;

        while (_actions.TryDequeue(out var action))
        {
            switch (action.Kind)
            {
                case WheelRoute.Master:
                    masterTicks += action.Ticks;
                    break;

                case WheelRoute.Scroll:
                    scrollRows += action.Ticks;
                    break;

                case WheelRoute.Session:
                    if (sessionTicks != 0 && !string.Equals(sessionKey, action.Key, StringComparison.Ordinal))
                    {
                        ApplySession(sessionKey, sessionTicks);
                        sessionTicks = 0;
                    }
                    sessionKey = action.Key;
                    sessionTicks += action.Ticks;
                    break;
            }
        }

        if (sessionTicks != 0) ApplySession(sessionKey, sessionTicks);

        if (masterTicks != 0)
        {
            int ticks = Math.Clamp(masterTicks, -MaxTicksPerBurst, MaxTicksPerBurst);
            try { _applyMasterTicks(ticks); } catch { }
        }

        if (scrollRows != 0)
        {
            int rows = Math.Clamp(scrollRows, -MaxTicksPerBurst, MaxTicksPerBurst);
            try { _applyScrollRows(rows); } catch { }
        }
    }

    private void ApplySession(string key, int ticks)
    {
        if (key.Length == 0) return;
        try { _applySessionTicks(key, Math.Clamp(ticks, -MaxTicksPerBurst, MaxTicksPerBurst)); } catch { }
    }

    // ── 钩子回调 ─────────────────────────────────────────────────────────

    /// <summary>
    /// 钩子回调：位于系统鼠标输入路径上，只做「判位置 + 入队 + 发信号」，绝不碰 COM、绝不等待。
    /// 任何异常都必须吞掉 —— 从这里抛出会让钩子失效甚至拖慢鼠标。
    /// </summary>
    private IntPtr OnMouseEvent(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            int message = wParam.ToInt32();
            if (nCode >= 0 && (message == Win32.WM_MOUSEMOVE || message == Win32.WM_MOUSEWHEEL))
            {
                var data = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);

                // 顺手记下光标位置给组件判悬浮：只写三个字段，不涉及任何系统调用
                _cursorX = data.pt.x;
                _cursorY = data.pt.y;
                _cursorKnown = true;

                if (message == Win32.WM_MOUSEWHEEL)
                {
                    int delta = Win32.WheelDelta(data.mouseData);
                    if (delta != 0)
                    {
                        int dir = delta > 0 ? 1 : -1;
                        var targets = _targets;
                        var (route, index) = Route(targets, Environment.TickCount64, data.pt.x, data.pt.y,
                            _collapseState?.Rect, Interlocked.Read(ref _collapseStamp), _map.Map);

                        switch (route)
                        {
                            case WheelRoute.Session:
                                {
                                    // 详情页主音量轨也在目标表里（Key 为空），必须按 IsMaster 走主音量，
                                    // 否则「悬浮主滑块滚动」是空操作。
                                    if (targets == null || index < 0 || index >= targets.Entries.Length) break;
                                    var entry = targets.Entries[index];
                                    if (entry.IsMaster)
                                    {
                                        Post(WheelRoute.Master, "", dir);
                                        return new IntPtr(1);
                                    }
                                    if (entry.Key.Length == 0) break;
                                    Post(WheelRoute.Session, entry.Key, dir);
                                    return new IntPtr(1);
                                }

                            case WheelRoute.Scroll:
                                Post(WheelRoute.Scroll, "", dir);
                                return new IntPtr(1);

                            case WheelRoute.Master:
                                // 矩形判定之上再复核一层：光标处真正收鼠标消息的窗口必须是岛体 ——
                                // 换算万一有偏差（DPI / 多屏），宁可少接管也不误吞岛外滚轮
                                if (IsCursorOverIsland(data.pt))
                                {
                                    Post(WheelRoute.Master, "", dir);
                                    return new IntPtr(1);
                                }
                                break;
                        }
                    }
                }
            }
        }
        catch { }

        return Win32.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private void Post(WheelRoute kind, string key, int ticks)
    {
        _actions.Enqueue(new WheelAction(kind, key, ticks));
        try { _applySignal.Set(); } catch { }
    }

    /// <summary>
    /// 光标处命中的窗口是否属于岛体。句柄缓存丢了（宿主重建窗口）当场重取一次，
    /// 并用 <c>GetAncestor(GA_ROOT)</c> 容忍命中的是岛体的子窗口。
    /// </summary>
    private bool IsCursorOverIsland(Win32.POINT pt)
    {
        IntPtr island = _islandWindow;
        if (island == IntPtr.Zero)
        {
            RefreshIslandWindow();
            island = _islandWindow;
            if (island == IntPtr.Zero) return false;
        }

        IntPtr hit = Win32.WindowFromPoint(pt);
        if (hit == IntPtr.Zero) return false;
        if (hit == island) return true;

        IntPtr root = Win32.GetAncestor(hit, Win32.GA_ROOT);
        return root != IntPtr.Zero && root == island;
    }
}
