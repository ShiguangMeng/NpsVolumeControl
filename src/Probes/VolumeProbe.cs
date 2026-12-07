using System.Runtime.InteropServices;

namespace NpsVolumeControl.Probes;

/// <summary>音量快照。<paramref name="Available"/> = false 表示拿不到输出端点（无音频设备 / 服务异常）。</summary>
internal readonly record struct VolumeSnapshot(bool Available, float Scalar, bool Muted)
{
    public static readonly VolumeSnapshot Unavailable = new(false, 0f, false);

    /// <summary>0~100 的整百分比，用于显示。</summary>
    public int Percent => (int)Math.Round(Scalar * 100f);
}

/// <summary>
/// 主音量探针：直接走 Core Audio 的 <c>IAudioEndpointVolume</c>（默认输出端点的主音量），
/// 读 / 写 / 静音三件事都在这里。设备解析与 COM 生命周期规则都委托给 <see cref="CoreAudio"/>。
///
/// 为什么不用宿主内部那个音量管理器：宿主 <c>Media/Audio.cs</c> 是 <c>internal</c>，插件拿不到；
/// 而 Core Audio 是系统公开接口，插件自建一份即可，且与宿主各走各的、互不干扰。
///
/// 每次操作都在调用线程上新建并释放 COM 对象（理由见 <see cref="CoreAudio"/> 的层注释）。
/// </summary>
internal sealed class VolumeProbe
{
    /// <summary>
    /// 最近一次失败的原因，供上层写日志排错。
    /// 只写入一个字符串引用、不加锁：读到上一轮的值无害，而加锁会把渲染线程卷进来。
    /// </summary>
    public string LastDiagnostic { get; private set; } = "";

    /// <summary>读当前音量与静音态。任何异常都收敛成 <see cref="VolumeSnapshot.Unavailable"/>，绝不外泄。</summary>
    public VolumeSnapshot Read()
    {
        var volume = OpenVolume(out string diagnostic);
        if (volume == null)
        {
            LastDiagnostic = diagnostic;
            return VolumeSnapshot.Unavailable;
        }

        try
        {
            // 音量与静音分开判定：任一失败只降级该项，不把整段判成「无音频设备」。
            bool haveScalar = volume.GetMasterVolumeLevelScalar(out float scalar) == 0;
            bool muted = volume.GetMute(out bool m) == 0 && m;
            if (!haveScalar)
            {
                LastDiagnostic = "GetMasterVolumeLevelScalar 返回失败";
                return VolumeSnapshot.Unavailable;
            }

            LastDiagnostic = "";
            return new VolumeSnapshot(true, Math.Clamp(scalar, 0f, 1f), muted);
        }
        catch (Exception ex)
        {
            LastDiagnostic = "读取音量异常：" + ex.GetType().Name;
            return VolumeSnapshot.Unavailable;
        }
        finally { CoreAudio.Release(volume); }
    }

    /// <summary>设置音量标量（0~1）。</summary>
    public bool SetScalar(float scalar)
    {
        var volume = OpenVolume(out _);
        if (volume == null) return false;
        try
        {
            var ctx = Guid.Empty;
            return volume.SetMasterVolumeLevelScalar(Math.Clamp(scalar, 0f, 1f), ref ctx) == 0;
        }
        catch { return false; }
        finally { CoreAudio.Release(volume); }
    }

    /// <summary>设置静音态。</summary>
    public bool SetMuted(bool muted)
    {
        var volume = OpenVolume(out _);
        if (volume == null) return false;
        try
        {
            var ctx = Guid.Empty;
            return volume.SetMute(muted, ref ctx) == 0;
        }
        catch { return false; }
        finally { CoreAudio.Release(volume); }
    }

    /// <summary>切换静音。</summary>
    public bool ToggleMute()
    {
        var volume = OpenVolume(out _);
        if (volume == null) return false;
        try
        {
            if (volume.GetMute(out bool muted) != 0) return false;
            var ctx = Guid.Empty;
            return volume.SetMute(!muted, ref ctx) == 0;
        }
        catch { return false; }
        finally { CoreAudio.Release(volume); }
    }

    /// <summary>按一个音量步进调整（系统定义的 step），方向由 <paramref name="up"/> 决定。</summary>
    public bool Step(bool up)
    {
        var volume = OpenVolume(out _);
        if (volume == null) return false;
        try
        {
            var ctx = Guid.Empty;
            return (up ? volume.VolumeStepUp(ref ctx) : volume.VolumeStepDown(ref ctx)) == 0;
        }
        catch { return false; }
        finally { CoreAudio.Release(volume); }
    }

    // ── 内部 ─────────────────────────────────────────────────────────────

    private static IAudioEndpointVolume? OpenVolume(out string diagnostic)
    {
        diagnostic = "";
        if (!CoreAudio.TryOpenDefaultRenderDevice(out IntPtr devicePtr, out diagnostic)) return null;

        object? device = null;
        IntPtr volumePtr = IntPtr.Zero;
        try
        {
            device = CoreAudio.Wrap<CoreAudio.IMMDevice>(ref devicePtr);
            var iid = typeof(IAudioEndpointVolume).GUID;

            int hr = ((CoreAudio.IMMDevice)device).Activate(ref iid, CoreAudio.CLSCTX.All, IntPtr.Zero, out volumePtr);
            if (hr != 0 || volumePtr == IntPtr.Zero)
            {
                diagnostic = $"IMMDevice.Activate(IAudioEndpointVolume) 失败 hr=0x{hr:X8}";
                return null;
            }

            return CoreAudio.Wrap<IAudioEndpointVolume>(ref volumePtr);
        }
        catch (Exception ex)
        {
            diagnostic = $"Core Audio 打开失败：{ex.GetType().Name} {ex.Message}";
            return null;
        }
        finally
        {
            if (devicePtr != IntPtr.Zero) Marshal.Release(devicePtr);
            if (volumePtr != IntPtr.Zero) Marshal.Release(volumePtr);
            CoreAudio.Release(device);
        }
    }

    // ── 接口 ─────────────────────────────────────────────────────────────

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out int channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        [PreserveSig] int GetVolumeStepInfo(out uint step, out uint stepCount);
        [PreserveSig] int VolumeStepUp(ref Guid eventContext);
        [PreserveSig] int VolumeStepDown(ref Guid eventContext);
        [PreserveSig] int QueryHardwareSupport(out uint hardwareSupportMask);
        [PreserveSig] int GetVolumeRange(out float min, out float max, out float increment);
    }
}
