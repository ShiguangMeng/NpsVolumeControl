using NotchPeninsula.Plugins;

namespace NpsVolumeControl.Storage;

/// <summary>
/// 插件设置。全部经宿主的 <c>GetSetting / SetSetting</c> 持久化（宿主自动加 <c>Plugin.&lt;id&gt;.</c> 前缀），
/// 因此本类不碰注册表、不碰文件。
///
/// 插件只做音量一件事，所以设置只有两项：后台刷新间隔、状态变化提醒开关。
/// </summary>
internal sealed class VolumeOptions
{
    public const int MinRefreshMs = 300;
    public const int MaxRefreshMs = 10000;
    public const int DefaultRefreshMs = 1000;

    private readonly IPluginHost _host;

    public VolumeOptions(IPluginHost host) => _host = host;

    /// <summary>后台刷新间隔（毫秒）。音量与音频会话都靠它刷新。</summary>
    public int RefreshMs { get; set; } = DefaultRefreshMs;

    /// <summary>状态变化时是否在岛上弹提醒（默认**关**：静默常驻）。滚轮调音量不会触发它。</summary>
    public bool NotifyOnChange { get; set; }

    // ── 持久化 ───────────────────────────────────────────────────────────

    public void Load()
    {
        RefreshMs = Math.Clamp(ReadInt("refreshMs", DefaultRefreshMs), MinRefreshMs, MaxRefreshMs);
        NotifyOnChange = _host.GetSetting("notify", "0") == "1";
    }

    public void Save()
    {
        _host.SetSetting("refreshMs", RefreshMs.ToString());
        _host.SetSetting("notify", NotifyOnChange ? "1" : "0");
    }

    private int ReadInt(string key, int fallback)
        => int.TryParse(_host.GetSetting(key, fallback.ToString()), out int value) ? value : fallback;
}
