using NpsVolumeControl;
using SkiaSharp;

namespace NpsVolumeControl.SelfTest;

/// <summary>
/// 最小宿主替身：只为了让「组件不依赖真宿主也能被构造并跑一遍绘制 / 命中」。
///
/// 刻意不实现任何真实能力（设置读回默认值、刷新订阅是空操作、不建窗口），
/// 这样自检跑在**离线环境**下也不会碰到宿主进程或注册表。
/// </summary>
internal sealed class FakeHost : NotchPeninsula.Plugins.IPluginHost
{
    private static readonly NotchPeninsula.Plugins.RenderTheme Theme = new(
        TextColor: new SKColor(240, 240, 240),
        SubTextColor: new SKColor(150, 150, 150),
        BackgroundColor: new SKColor(20, 20, 20),
        GlobalDpi: 1f,
        NotchBottomRadius: 12f);

    // 显式 add/remove 空实现：避免 CS0067「事件从未使用」警告
    public event Action? SettingsChanged { add { } remove { } }

    public NotchPeninsula.Plugins.RenderTheme CurrentTheme => Theme;

    public string GetSetting(string key, string fallback) => fallback;

    public void SetSetting(string key, string value) { }

    public void PostReminder(NotchPeninsula.Plugins.ReminderData reminder) { }

    public IDisposable ScheduleRefresh(TimeSpan interval, Action callback) => new NoopDisposable();

    public void RequestRedraw() { }

    public void OpenDetailPage(string widgetId) { }

    public bool TryOpenDetailPage(string widgetId) => true;

    public void CloseDetailPage() { }

    public bool ToggleDetailPage(string widgetId) => true;

    public void InvalidateWidgetLayout() { }

    public float GetPluginRowBudget() => 420f;

    public float GetSlotBudget(string widgetId) => 420f;

    public void RegisterUninstallDirectory(string path) { }

    public IDisposable RegisterLiveWindow(NotchPeninsula.Plugins.ILiveWindow window) => new NoopDisposable();

    public void RegisterUninstallAction(Action action) { }

    public IDisposable RegisterMspTool(string tool, string description, Delegate handler,
        System.Text.Json.JsonElement? inputSchema = null) => new NoopDisposable();

    public IDisposable RegisterMspToolsFrom(object instance) => new NoopDisposable();

    public IDisposable DeclareMspSignal(string action, string description) => new NoopDisposable();

    public void PublishMspSignal(string path, object? payload) { }

    public NotchPeninsula.Plugins.IPluginWindow CreateWindow(string title, int width, int height)
        => throw new NotSupportedException("宿主替身不创建窗口");

    public bool StartFileDrag(IReadOnlyList<string> paths, bool allowMove = false) => false;

    public void RegisterWidget(NotchPeninsula.Plugins.IWidget widget) { }

    public void RegisterSecondaryWidget(NotchPeninsula.Plugins.ISecondaryWidget widget) { }

    public void RegisterSettingsPage(NotchPeninsula.Plugins.ISettingsPage page) { }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
