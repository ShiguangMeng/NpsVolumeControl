using NpsVolumeControl.Input;
using NpsVolumeControl.Probes;
using NpsVolumeControl.Storage;
using NotchPeninsula.Plugins;

namespace NpsVolumeControl;

/// <summary>
/// 插件运行时状态：持有主音量探针、音量合成器探针、滚轮钩子、设置与日志，
/// 是「组件 / 详情页 / 配置窗口」唯一共享的上下文。
///
/// 线程模型（本插件的核心约束）：
///   · 采集（<see cref="RefreshAll"/>）只在**后台刷新线程**跑；
///   · 读取（各 Snapshot 属性）在宿主**渲染线程**每帧跑，必须是无系统调用、无阻塞的纯读；
///   · 写操作来自三个地方 —— 宿主消息线程（点击）、配置窗口的消息线程（拖滑块）、
///     滚轮钩子线程的消息循环（滚轮）。三者都直接调探针的写方法，探针内部每次新建 COM 对象，
///     因此不需要跨线程共享状态。
/// </summary>
internal sealed class VolumeState
{
    private readonly object _gate = new();
    private VolumeSnapshot _volume = VolumeSnapshot.Unavailable;
    private string _lastVolumeDiagnostic = "";

    public VolumeState(IPluginHost host)
    {
        Host = host;
        Log = new PluginLog();
        Options = new VolumeOptions(host);
        VolumeProbe = new VolumeProbe();
        AudioSessionProbe = new AudioSessionProbe();
        Wheel = new WheelHook(Log, ApplyWheelTicks, ApplySessionTick, AddScrollRows);
    }

    public IPluginHost Host { get; }
    public PluginLog Log { get; }
    public VolumeOptions Options { get; }

    public VolumeProbe VolumeProbe { get; }
    public AudioSessionProbe AudioSessionProbe { get; }

    /// <summary>岛上滚轮调音量的低层鼠标钩子（由插件入口 Start）。</summary>
    public WheelHook Wheel { get; }

    /// <summary>详情页最近一次绘制的时间戳（<see cref="Environment.TickCount64"/>，渲染线程写）。</summary>
    public long DetailPageStamp { get; set; }

    /// <summary>详情页是否活跃（2 秒内绘制过）。后台刷新据此决定要不要采音频会话。</summary>
    public bool DetailPageActive => Environment.TickCount64 - DetailPageStamp < 2000;

    // ── 详情页滚动（滚轮钩子线程写，渲染线程取走） ───────────────────────

    private int _pendingScrollRows;

    private void AddScrollRows(int rows) => Interlocked.Add(ref _pendingScrollRows, rows);

    /// <summary>取走累积的滚动行数（详情页绘制开头调用），正数向下滚。</summary>
    public int TakeScrollRows() => Interlocked.Exchange(ref _pendingScrollRows, 0);

    /// <summary>正在拖动合成器的滑块：暂停采集，免得每秒重建列表打断拖动。</summary>
    public bool MixerDragInProgress { get; set; }

    // ── 快照 ─────────────────────────────────────────────────────────────

    /// <summary>当前音量快照（渲染线程每帧读）。</summary>
    public VolumeSnapshot Volume
    {
        get { lock (_gate) return _volume; }
    }

    public AudioSessionSnapshot AudioSessions => AudioSessionProbe.Current;

    // ── 采集（后台刷新线程） ─────────────────────────────────────────────

    /// <summary>采一次。刷新间隔由设置在 <see cref="VolumeOptions.MinRefreshMs"/>~<see cref="VolumeOptions.MaxRefreshMs"/> 之间夹取。</summary>
    public void RefreshAll()
    {
        RefreshVolume();
        Wheel.RefreshIslandWindow();

        // 滚轮接管矩形的存活不能只靠宿主绘制：宿主在穿透淡出 / 自动隐藏到全透明后
        // 会整帧跳过绘制，组件 Draw 不再被调用。续期由钩子自己的看门狗线程负责，
        // 这里只负责在详情页收起后清掉残留的目标表。
        bool detailActive = DetailPageActive;
        Wheel.SyncDetailState(detailActive);

        if (detailActive && !MixerDragInProgress) AudioSessionProbe.Refresh();
    }

    /// <summary>只采主音量（写操作后即时反馈、或点「立即刷新」时用）。</summary>
    public void RefreshVolume()
    {
        var snapshot = VolumeProbe.Read();
        string diagnostic = VolumeProbe.LastDiagnostic;

        lock (_gate)
        {
            // 不可用是「用户能看见的现象」，必须留下可定位的原因；
            // 同一条原因只记一次（采集按刷新间隔反复失败，不去重会刷爆日志）。
            if (!snapshot.Available && diagnostic.Length > 0 &&
                !string.Equals(diagnostic, _lastVolumeDiagnostic, StringComparison.Ordinal))
            {
                _lastVolumeDiagnostic = diagnostic;
                Log.Key($"音量不可用：{diagnostic}");
            }
            else if (snapshot.Available)
            {
                _lastVolumeDiagnostic = "";
            }

            _volume = snapshot;
        }
    }

    /// <summary>只采音频会话（进入合成器页、或点「立即刷新」时用）。</summary>
    public void RefreshAudioSessions() => AudioSessionProbe.Refresh();

    // ── 主音量写入 ───────────────────────────────────────────────────────

    /// <summary>正在后台落地一次静音切换（避免连点叠加成两次切换）。</summary>
    private int _toggleInFlight;

    /// <summary>
    /// 请求切换静音：立刻返回，Core Audio 往返放到后台线程。
    ///
    /// 直接同步调用 <see cref="ToggleMute"/> 会把「打开默认端点 + 读静音 + 写静音」整套 COM
    /// 执行在宿主的消息线程上 —— 音频设备空闲休眠后首次调用可达数百毫秒，表现就是
    /// 「点下去没反应，等一下才动，期间再点又叠加一次」。钩子线程早就为此改成独立线程，点击这条路同样要改。
    /// 界面在下一帧读到新快照，正常路径下延迟只有几毫秒。
    /// </summary>
    public void RequestToggleMute()
    {
        if (Interlocked.Exchange(ref _toggleInFlight, 1) == 1) return;   // 上一次还没落地：忽略这次连点

        ThreadPool.QueueUserWorkItem(_ =>
        {
            // 不带提醒：宿主提醒链会写界面状态，只能在宿主消息线程上发起
            try { ToggleMute(notify: false); }
            catch (Exception ex) { Log.Error("后台切换静音失败", ex); }
            finally { Interlocked.Exchange(ref _toggleInFlight, 0); }
        });
    }

    /// <summary>切换静音。返回 false 表示没有可用输出端点。调用线程会被 COM 往返阻塞。</summary>
    public bool ToggleMute(bool notify = true)
    {
        var before = Volume;
        if (!VolumeProbe.ToggleMute())
        {
            Log.Key("切静音失败：没有可用的默认输出设备");
            RefreshVolume();
            return false;
        }

        RefreshVolume();
        var after = Volume;
        if (notify && Options.NotifyOnChange && before.Available)
            Notify("音量", after.Muted ? "已静音" : $"音量 {after.Percent}%");
        return true;
    }

    /// <summary>设置音量（0~1）。</summary>
    public bool SetVolumeScalar(float scalar)
    {
        if (!VolumeProbe.SetScalar(scalar)) return false;
        RefreshVolume();
        return true;
    }

    /// <summary>
    /// 应用滚轮档数（在滚轮钩子线程的消息循环里执行，见 <see cref="WheelHook"/>）。
    ///
    /// 按系统定义的音量步进走，与用户用音量键 / 系统音量滑块的粒度一致；
    /// 一档 = 一次 Step。整批处理完只采一次，避免每个档位都读一遍设备。
    /// </summary>
    private bool ApplyWheelTicks(int ticks)
    {
        bool any = false;
        int count = Math.Abs(ticks);
        for (int i = 0; i < count; i++) any |= VolumeProbe.Step(ticks > 0);

        if (!any)
        {
            Log.Add("滚轮调音量失败：没有可用的输出设备");
            return false;
        }

        RefreshVolume();
        return true;
    }

    // ── 音量合成器写入（宿主消息线程 / 配置窗口线程 / 滚轮钩子线程） ──────

    /// <summary>
    /// 应用滚轮档数到某个会话：一档 = 2%。在滚轮钩子线程的消息循环里执行。
    /// </summary>
    private bool ApplySessionTick(string key, int ticks)
    {
        foreach (var session in AudioSessionProbe.Current.Sessions)
        {
            if (!string.Equals(session.Key, key, StringComparison.Ordinal)) continue;
            float target = Math.Clamp(session.Volume + ticks * 0.02f, 0f, 1f);
            if (Math.Abs(target - session.Volume) < 0.0005f) return true;
            return SetSessionVolume(key, target);
        }
        return false;
    }

    /// <summary>
    /// 设置某个应用的音量（0~1）。
    /// 写入成功后**就地改写快照里的那一行**，不等下一次采集 —— 拖滑块时才跟手；
    /// 下一次采集会用设备上的真实值覆盖它。写入失败（应用已退出等）只记日志，不弹提醒。
    /// </summary>
    public bool SetSessionVolume(string key, float scalar)
    {
        scalar = Math.Clamp(scalar, 0f, 1f);
        if (!AudioSessionProbe.SetVolume(key, scalar))
        {
            Log.Add($"设置应用音量失败：{AudioSessionProbe.LastDiagnostic}");
            return false;
        }

        PatchSession(key, session => session.Volume = scalar);
        return true;
    }

    /// <summary>设置某个应用的静音。</summary>
    public bool SetSessionMute(string key, bool muted)
    {
        if (!AudioSessionProbe.SetMute(key, muted))
        {
            Log.Add($"设置应用静音失败：{AudioSessionProbe.LastDiagnostic}");
            return false;
        }

        PatchSession(key, session => session.Muted = muted);
        return true;
    }

    /// <summary>
    /// 就地改写快照里的一条会话。单条记录的标量字段（float / bool）赋值是原子的，
    /// 渲染线程最多多显示一帧旧值，无需加锁。
    /// </summary>
    private void PatchSession(string key, Action<AudioSessionInfo> patch)
    {
        foreach (var session in AudioSessionProbe.Current.Sessions)
        {
            if (!string.Equals(session.Key, key, StringComparison.Ordinal)) continue;
            patch(session);
            return;
        }
    }

    /// <summary>
    /// 释放插件占用的系统资源：低层鼠标钩子（最关键的残留 —— 卸了它系统鼠标输入才完全
    /// 回到宿主与其它程序手里）与合成器图标缓存的原生位图。全部幂等，可安全重复调用。
    /// 「禁用 / 重载 / 退出」（<c>Dispose</c>）与「真正卸载」（<c>RegisterUninstallAction</c>）都走这里。
    /// </summary>
    public void Cleanup()
    {
        try { Wheel.Dispose(); }
        catch (Exception ex) { Log.Error("滚轮钩子清理失败", ex); }

        try { AudioSessionProbe.ClearIcons(); }
        catch (Exception ex) { Log.Error("图标缓存清理失败", ex); }

        Log.Add("插件资源已清理（钩子已卸载、图标缓存已释放）");
    }

    // ── 提醒 / 日志 ──────────────────────────────────────────────────────

    /// <summary>弹一条岛上提醒（受「状态变化提醒」开关控制，调用方自己判）。</summary>
    public void Notify(string title, string body)
    {
        try
        {
            Host.PostReminder(new ReminderData
            {
                Title = title,
                Body = body,
                Duration = TimeSpan.FromSeconds(3),
            });
        }
        catch (Exception ex) { Log.Error("投递提醒失败", ex); }
    }

    private readonly object _drawFailGate = new();
    private readonly Dictionary<string, int> _drawFailures = new();

    /// <summary>
    /// 绘制失败的统一出口。绘制在渲染线程每帧执行，同一个错误会连刷 60 次，
    /// 因此**每处只写一条日志**（并累计次数）；但一定要落日志 —— 「插件把画面画崩了」
    /// 必须在宿主的 app.log 里留下痕迹，否则用户只看到空白，无从定位。
    ///
    /// 各绘制入口自己 try/catch 而不是把异常抛给宿主，是为了避免宿主把组件标记成
    /// 「已损坏」并整块摘掉：一次偶发失败不该让插件从此消失。
    /// </summary>
    public void NoteDrawFailure(string where, Exception ex)
    {
        bool first;
        lock (_drawFailGate)
        {
            _drawFailures.TryGetValue(where, out int count);
            _drawFailures[where] = count + 1;
            first = count == 0;
        }

        if (first) Log.Error($"{where}（后续同类失败只累计不再刷屏）", ex);
    }

    /// <summary>各处绘制失败的累计次数（配置窗口排错用）。</summary>
    public IReadOnlyDictionary<string, int> DrawFailureCounts
    {
        get { lock (_drawFailGate) return new Dictionary<string, int>(_drawFailures); }
    }
}
