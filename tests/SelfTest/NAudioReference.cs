using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace NpsVolumeControl.SelfTest;

/// <summary>
/// 参照实现：用 NAudio 自己的 WASAPI 封装枚举会话，并把它声明里的接口 GUID 打出来对照。
///
/// 用途：判定「本插件的 QI(IAudioSessionControl2) 返回 E_NOINTERFACE」到底是
/// IID 写错、还是这台机器的会话对象不暴露该接口 —— 独立实现（宿主自带 NAudio）能拿到
/// 进程号，就说明能力存在，问题在声明一侧。
/// </summary>
internal static class NAudioReference
{
    public static string DumpGap()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"  NAudio IAudioSessionControl  = {typeof(IAudioSessionControl).GUID:B}");
        sb.AppendLine($"  NAudio IAudioSessionControl2 = {typeof(IAudioSessionControl2).GUID:B}");
        sb.AppendLine($"  本插件 IAudioSessionControl2 = {typeof(Probes.IAudioSessionControl2).GUID:B}");
        sb.AppendLine($"  本插件 ISimpleAudioVolume    = {typeof(Probes.ISimpleAudioVolume).GUID:B}");
        return sb.ToString();
    }

    public static string Dump()
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = device.AudioSessionManager.Sessions;

            sb.AppendLine($"  NAudio 会话数：{sessions.Count}");
            for (int i = 0; i < sessions.Count; i++)
            {
                using var session = sessions[i];
                uint pid = 0;
                try { pid = session.GetProcessID; } catch { }
                string name = session.DisplayName ?? "";
                string icon = session.IconPath ?? "";
                float volume = -1f; bool muted = false;
                try { volume = session.SimpleAudioVolume.Volume; muted = session.SimpleAudioVolume.Mute; } catch { }

                sb.AppendLine($"    [{i}] 名「{name}」pid={pid} 音量={volume:F3} 静音={muted} 图标「{icon}」");
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  NAudio 参照异常：{ex.GetType().Name} {ex.Message}");
        }
        return sb.ToString();
    }
}
