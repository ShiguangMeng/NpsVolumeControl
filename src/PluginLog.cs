using System.Text;

namespace NpsVolumeControl;

/// <summary>
/// 插件日志：定长环形缓冲（配置窗口里看）+ 宿主 app.log 镜像（出问题时可远程取证）。
///
/// 为什么还要落宿主日志：内存缓冲只活在插件里，用户反馈问题时拿不到；
/// 而「托盘后端为什么降级成只读数量」这类关键判定必须留下痕迹，
/// 否则「在我机器上是好的」无法定位。镜像只用于**低频关键事件**，不让高频刷新刷爆 app.log。
/// </summary>
internal sealed class PluginLog
{
    private const int Capacity = 300;
    private const string Tag = "[NpsVolumeControl]";

    private readonly object _gate = new();
    private readonly string[] _buffer = new string[Capacity];
    private int _start;
    private int _count;

    /// <summary>只写内存缓冲（高位日志：每次刷新都会有的东西不进文件）。</summary>
    public void Add(string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss} {message}";
        lock (_gate)
        {
            int index = (_start + _count) % Capacity;
            _buffer[index] = line;
            if (_count < Capacity) _count++;
            else _start = (_start + 1) % Capacity;
        }
    }

    /// <summary>关键事件：既进内存缓冲，也写宿主 app.log（后端切换、模式切换、错误）。</summary>
    public void Key(string message)
    {
        Add(message);
        try { NotchPeninsula.Logger.Info($"{Tag} {message}"); } catch { }
    }

    public void Error(string message, Exception? ex = null)
    {
        Add("错误：" + message);
        try { NotchPeninsula.Logger.Error($"{Tag} {message}", ex); } catch { }
    }

    /// <summary>按时间顺序返回全部行（快照）。</summary>
    public string[] Snapshot()
    {
        lock (_gate)
        {
            var result = new string[_count];
            for (int i = 0; i < _count; i++) result[i] = _buffer[(_start + i) % Capacity];
            return result;
        }
    }

    public string Dump()
    {
        var lines = Snapshot();
        var sb = new StringBuilder(lines.Length * 48);
        foreach (string line in lines) sb.AppendLine(line);
        return sb.ToString();
    }
}
