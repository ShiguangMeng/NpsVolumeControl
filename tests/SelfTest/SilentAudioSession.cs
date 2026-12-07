using System.Runtime.InteropServices;
using NpsVolumeControl.Probes;

namespace NpsVolumeControl.SelfTest;

/// <summary>
/// 验证用：在默认输出设备上开一条**共享模式的全静音渲染流**，只为制造一个真实的音频会话。
///
/// 为什么需要它：WASAPI 只列出「有会话的进程」，而会话是进程真正打开音频流时才建立的。
/// 机器上没人放声音时，音量合成器的会话数为 0 —— 于是「枚举会话 → 重新定位会话 →
/// QI ISimpleAudioVolume → 写入 → 读回」这条最容易出错的链路**完全得不到验证**。
/// （实测：<c>PlaySound</c> 播一段静音 WAV 并不会建立会话，必须自己开流。）
///
/// 全静音样本不会有任何声音输出；本类只在验证工程里使用，不进插件。
/// </summary>
internal sealed class SilentAudioSession : IDisposable
{
    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const long BufferDuration100ns = 10_000_000;   // 1 秒缓冲，够跑完整段验证

    private object? _audioClient;
    private object? _renderClient;
    private IntPtr _mixFormat;
    private int _blockAlign;
    private uint _bufferFrames;
    private bool _started;

    public bool Opened { get; private set; }
    public string Diagnostic { get; private set; } = "";

    public bool Open()
    {
        try
        {
            if (!CoreAudio.TryOpenDefaultRenderDevice(out IntPtr devicePtr, out string diagnostic))
            {
                Diagnostic = diagnostic;
                return false;
            }

            object? device = null;
            IntPtr clientPtr = IntPtr.Zero;
            try
            {
                device = CoreAudio.Wrap<CoreAudio.IMMDevice>(ref devicePtr);
                var iid = IidAudioClient;
                int hr = ((CoreAudio.IMMDevice)device).Activate(ref iid, CoreAudio.CLSCTX.All, IntPtr.Zero, out clientPtr);
                if (hr != 0 || clientPtr == IntPtr.Zero)
                {
                    Diagnostic = $"Activate(IAudioClient) 失败 hr=0x{hr:X8}";
                    return false;
                }

                _audioClient = CoreAudio.Wrap<IAudioClient>(ref clientPtr);
                var client = (IAudioClient)_audioClient;

                // 直接用设备自己的混音格式，省掉格式协商
                if (client.GetMixFormat(out _mixFormat) != 0 || _mixFormat == IntPtr.Zero)
                {
                    Diagnostic = "GetMixFormat 失败";
                    return false;
                }

                var format = Marshal.PtrToStructure<WAVEFORMATEX>(_mixFormat);
                _blockAlign = format.nBlockAlign > 0 ? format.nBlockAlign : 4;

                hr = client.Initialize(AUDCLNT_SHAREMODE_SHARED, 0, BufferDuration100ns, 0, _mixFormat, IntPtr.Zero);
                if (hr != 0)
                {
                    Diagnostic = $"IAudioClient.Initialize 失败 hr=0x{hr:X8}";
                    return false;
                }

                if (client.GetBufferSize(out _bufferFrames) != 0 || _bufferFrames == 0)
                {
                    Diagnostic = "GetBufferSize 失败";
                    return false;
                }

                IntPtr renderPtr = IntPtr.Zero;
                var renderIid = IidAudioRenderClient;
                hr = client.GetService(ref renderIid, out renderPtr);
                if (hr != 0 || renderPtr == IntPtr.Zero)
                {
                    Diagnostic = $"GetService(IAudioRenderClient) 失败 hr=0x{hr:X8}";
                    return false;
                }

                _renderClient = CoreAudio.Wrap<IAudioRenderClient>(ref renderPtr);
                return true;
            }
            finally
            {
                if (devicePtr != IntPtr.Zero) Marshal.Release(devicePtr);
                if (clientPtr != IntPtr.Zero) Marshal.Release(clientPtr);
                CoreAudio.Release(device);
            }
        }
        catch (Exception ex)
        {
            Diagnostic = $"打开静音会话异常：{ex.GetType().Name} {ex.Message}";
            return false;
        }
    }

    /// <summary>启动流（会话从此处于 Active）并填入全零样本 —— 全零即静音，不会有声音输出。</summary>
    public bool Start()
    {
        if (_audioClient is not IAudioClient client || _renderClient is not IAudioRenderClient render)
        {
            Diagnostic = "流未就绪";
            return false;
        }

        try
        {
            int hr = client.Start();
            if (hr != 0)
            {
                Diagnostic = $"IAudioClient.Start 失败 hr=0x{hr:X8}";
                return false;
            }
            _started = true;

            for (int round = 0; round < 3; round++)
            {
                if (render.GetBuffer(_bufferFrames, out IntPtr buffer) != 0 || buffer == IntPtr.Zero) break;

                // 全零写入：静音
                int bytes = (int)_bufferFrames * _blockAlign;
                Marshal.Copy(new byte[bytes], 0, buffer, bytes);

                if (render.ReleaseBuffer(_bufferFrames, 0) != 0) break;
                Thread.Sleep(50);
            }

            Opened = true;
            Diagnostic = "";
            return true;
        }
        catch (Exception ex)
        {
            Diagnostic = $"启动静音会话异常：{ex.GetType().Name} {ex.Message}";
            return false;
        }
    }

    public void Dispose()
    {
        try { if (_started && _audioClient is IAudioClient client) client.Stop(); } catch { }
        _started = false;

        CoreAudio.Release(_renderClient);
        CoreAudio.Release(_audioClient);
        _renderClient = null;
        _audioClient = null;

        if (_mixFormat != IntPtr.Zero)
        {
            try { Marshal.FreeCoTaskMem(_mixFormat); } catch { }
            _mixFormat = IntPtr.Zero;
        }
    }

    // ── WASAPI 接口（出参全用 IntPtr，理由同插件里的 CoreAudio） ──────────

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity,
            IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint bufferFrames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid service, out IntPtr servicePointer);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint framesRequested, out IntPtr buffer);
        [PreserveSig] int ReleaseBuffer(uint framesWritten, uint flags);
    }
}
