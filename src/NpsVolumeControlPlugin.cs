using System.Reflection;
using NotchPeninsula.Plugins;

namespace NpsVolumeControl;

/// <summary>
/// 插件入口：把系统主音量搬上灵动岛 —— 岛上显示喇叭 + 百分比，**滚轮调音量**、单击静音，
/// 右键展开面板，另带一个完整的**音量合成器**（逐应用的音量与静音）。
///
/// 硬约束（本插件全程遵守）：
///   · **零宿主源码修改** —— 只通过 <c>Plugin/PluginApi.cs</c> 的冻结契约与宿主交互；
///     唯一「越过契约」的地方是滚轮：契约不转发滚轮消息，于是插件在自己进程内装了一个
///     低层鼠标钩子（见 <see cref="Input.WheelHook"/>），同样没有改动宿主任何源码。
///   · 交付物是**单个 dll** —— 不带任何外部依赖或随附文档；
///   · 采集一律在后台刷新线程，渲染线程只读快照。
/// </summary>
public sealed class NpsVolumeControlPlugin : INotchPlugin, IDisposable
{
    /// <summary>插件标识（宿主设置存储以此为前缀隔离）。</summary>
    public string Id => "com.nps.volumecontrol";

    /// <summary>显示在插件中心与岛上配置入口的名字。</summary>
    public string DisplayName => "音量控制";

    /// <summary>
    /// 版本号取自程序集元数据 —— csproj 的 <c>&lt;Version&gt;</c> 是唯一真源，
    /// 这里不再手写一份，避免两处不同步。
    /// </summary>
    public string Version => ResolveVersion();

    public string Author => "拾光梦";

    private IPluginHost? _host;
    private VolumeState? _state;
    private VolumeWidget? _widget;
    private IDisposable? _timer;

    public void Initialize(IPluginHost host)
    {
        _host = host;

        var state = new VolumeState(host);
        state.Options.Load();
        _state = state;

        _widget = new VolumeWidget(state);
        host.RegisterWidget(_widget);

        // 真正卸载时由宿主代跑的兜底清理（禁用 / 重载 / 退出不走这里，那些走 Dispose）。
        // 钩子是本插件占用的最重要的系统资源 —— 卸载时确保它一定被摘掉。
        host.RegisterUninstallAction(state.Cleanup);

        // 先采一次：首帧就有数据，不必等第一个刷新周期（默认 1 秒）过去
        state.RefreshAll();

        // 滚轮钩子：契约不转发滚轮消息，只能由插件自建（见 WheelHook 的类注释）
        state.Wheel.RefreshIslandWindow();
        state.Wheel.Start();

        state.Log.Key($"已加载 v{Version}｜刷新 {state.Options.RefreshMs}ms｜" +
                      $"主音量 {(state.Volume.Available ? state.Volume.Percent + "%" : "不可用")}");

        StartTimer();
    }

    // ── 刷新调度 ─────────────────────────────────────────────────────────

    private void StartTimer()
    {
        var state = _state;
        if (state == null || _host == null) return;

        try
        {
            _timer = _host.ScheduleRefresh(TimeSpan.FromMilliseconds(state.Options.RefreshMs), () =>
            {
                try { state.RefreshAll(); }
                catch (Exception ex) { state.Log.Error("后台刷新异常", ex); }
            });
        }
        catch (Exception ex) { state.Log.Error("注册后台刷新失败", ex); }
    }

    // ── 生命周期 ─────────────────────────────────────────────────────────

    public void Dispose()
    {
        try { _timer?.Dispose(); } catch { }
        _timer = null;

        // 禁用 / 重载 / 程序退出都走这里：卸钩子、释放图标缓存（幂等，可重复调用）
        try { _state?.Cleanup(); } catch { }

        _host = null;
        _state = null;
        _widget = null;
    }

    private static string ResolveVersion()
    {
        try
        {
            var assembly = typeof(NpsVolumeControlPlugin).Assembly;

            // 优先用 AssemblyInformationalVersion：csproj 的 <Version> 会带 +<源版本号> 后缀，取 '+' 之前那段
            var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrEmpty(informational))
            {
                int plus = informational.IndexOf('+');
                return plus > 0 ? informational[..plus] : informational;
            }

            return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }
        catch { return "0.0.0"; }
    }
}
