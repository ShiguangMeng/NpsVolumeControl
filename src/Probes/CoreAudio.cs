using System.Runtime.InteropServices;
using NpsVolumeControl.Native;

namespace NpsVolumeControl.Probes;

/// <summary>
/// Core Audio 公共层：COM 初始化、默认输出端点的解析、裸接口指针的包装与释放。
/// 音量探针与音量合成器探针共用这一层，避免同一份「打开默认设备」的逻辑写两遍。
///
/// ★ 两条贯穿全层的硬规则（都是踩出来的）★
///
///   ① **每次操作在调用线程上新建 COM 对象、用完立即释放。**
///      采集跑在 <c>ScheduleRefresh</c> 的线程池线程（MTA），而首次采集在宿主加载线程（STA），
///      套间不同。把在 A 线程创建的对象缓存给 B 线程用会一直失败，且失败对象不释放 ⇒ 永久失效。
///
///   ② **所有「输出接口指针」的参数一律声明为 out IntPtr，再由 <see cref="Wrap{T}"/> 包装。**
///      宿主进程已经加载了 NAudio（同 GUID 的 `IMMDeviceEnumerator` / `IMMDevice` 等托管定义），
///      插件再声明一套同名 GUID 的接口时，让封送层做 QueryInterface 会因接口身份撞车而抛
///      <c>InvalidCastException</c>；走裸指针则一次 QI 都不做，且每步失败都能拿到确切 HRESULT。
/// </summary>
internal static class CoreAudio
{
    public static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");

    public const int DEVICE_STATE_ACTIVE = 0x1;

    /// <summary>本线程是否已确保过 COM 初始化（线程池线程与 UI 线程各记一次）。</summary>
    [ThreadStatic] private static bool _comReady;

    internal enum EDataFlow { Render, Capture, All }
    internal enum ERole { Console, Multimedia, Communications }

    [Flags]
    internal enum CLSCTX
    {
        InprocServer = 0x1,
        InprocHandler = 0x2,
        LocalServer = 0x4,
        RemoteServer = 0x10,
        All = 0x17,
    }

    // ── COM 接口（出参全用 IntPtr） ───────────────────────────────────────

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IntPtr device);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(EDataFlow dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IntPtr endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, CLSCTX clsCtx, IntPtr activationParams, out IntPtr interfacePointer);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    // ── 生命周期 ─────────────────────────────────────────────────────────

    /// <summary>
    /// 确保当前线程用过 COM。S_OK / S_FALSE（本次完成初始化或已被 .NET 初始化为 MTA）、
    /// RPC_E_CHANGED_MODE（线程已是 STA —— 宿主 UI 线程就是这种）都算可用。
    /// 刻意不配对调用 CoUninitialize：线程套间随进程存活。
    /// </summary>
    public static void EnsureComInitialized()
    {
        if (_comReady) return;
        try
        {
            int hr = CoInitializeEx(IntPtr.Zero, Win32.COINIT_MULTITHREADED);
            if (hr == 0 || hr == 1 || hr == Win32.RPC_E_CHANGED_MODE) _comReady = true;
        }
        catch { /* 拿不到也继续试：可能 .NET 已经替我们初始化过 */ }
    }

    /// <summary>裸接口指针 → 托管 RCW，并释放原始引用（RCW 自带一份引用，这是标准配对）。</summary>
    public static T Wrap<T>(ref IntPtr pointer) where T : class
    {
        var wrapped = (T)Marshal.GetTypedObjectForIUnknown(pointer, typeof(T));
        Marshal.Release(pointer);
        pointer = IntPtr.Zero;
        return wrapped;
    }

    /// <summary>对某个 IUnknown 指针做 QueryInterface，拿到目标接口的裸指针。</summary>
    public static int QueryInterface(IntPtr unknown, Guid iid, out IntPtr result)
    {
        Guid local = iid;   // Marshal.QueryInterface 的 iid 是 in 参数，用局部量传出即可
        return Marshal.QueryInterface(unknown, local, out result);
    }

    public static void Release(object? comObject)
    {
        if (comObject == null) return;
        try { Marshal.ReleaseComObject(comObject); } catch { }
    }

    // ── 默认输出端点 ─────────────────────────────────────────────────────

    /// <summary>
    /// 解析默认输出端点的裸指针。多媒体 → 控制台 → 通信三个角色依次试，
    /// 都拿不到（系统未设置默认设备）时退回「第一个处于活动状态的输出端点」——
    /// 有设备就一定给得出一个，避免「设备明明存在却报无音频设备」。
    /// 成功时返回 true 且 <paramref name="devicePtr"/> 非零（调用方负责 Wrap 或 Release）。
    /// </summary>
    public static bool TryOpenDefaultRenderDevice(out IntPtr devicePtr, out string diagnostic)
    {
        EnsureComInitialized();
        devicePtr = IntPtr.Zero;
        diagnostic = "";

        IntPtr enumeratorPtr = IntPtr.Zero;
        object? enumerator = null;
        try
        {
            Guid clsid = ClsidMMDeviceEnumerator;   // ref 不能直接取静态只读字段，先拷一份
            var enumIid = typeof(IMMDeviceEnumerator).GUID;
            int hr = Win32.CoCreateInstance(ref clsid, IntPtr.Zero, (int)CLSCTX.All, ref enumIid, out enumeratorPtr);
            if (hr != 0 || enumeratorPtr == IntPtr.Zero)
            {
                diagnostic = $"CoCreateInstance(MMDeviceEnumerator) 失败 hr=0x{hr:X8}";
                return false;
            }

            enumerator = Wrap<IMMDeviceEnumerator>(ref enumeratorPtr);
            hr = ResolveRenderDevice((IMMDeviceEnumerator)enumerator, out devicePtr);
            if (devicePtr == IntPtr.Zero)
            {
                diagnostic = $"没有可用的输出端点（hr=0x{hr:X8}）";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            diagnostic = $"Core Audio 打开失败：{ex.GetType().Name} {ex.Message}";
            return false;
        }
        finally
        {
            if (enumeratorPtr != IntPtr.Zero) Marshal.Release(enumeratorPtr);
            Release(enumerator);
        }
    }

    private static int ResolveRenderDevice(IMMDeviceEnumerator enumerator, out IntPtr devicePtr)
    {
        devicePtr = IntPtr.Zero;
        int lastHr = -1;

        foreach (var role in new[] { ERole.Multimedia, ERole.Console, ERole.Communications })
        {
            lastHr = enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, role, out IntPtr pointer);
            if (lastHr == 0 && pointer != IntPtr.Zero)
            {
                devicePtr = pointer;
                return 0;
            }
        }

        lastHr = enumerator.EnumAudioEndpoints(EDataFlow.Render, DEVICE_STATE_ACTIVE, out IntPtr collectionPtr);
        if (lastHr != 0 || collectionPtr == IntPtr.Zero) return lastHr;

        object? collection = null;
        try
        {
            collection = Wrap<IMMDeviceCollection>(ref collectionPtr);
            if (((IMMDeviceCollection)collection).GetCount(out int count) != 0 || count <= 0) return -2;

            int hr = ((IMMDeviceCollection)collection).Item(0, out IntPtr first);
            if (hr == 0 && first != IntPtr.Zero) { devicePtr = first; return 0; }
            return hr;
        }
        finally
        {
            if (collectionPtr != IntPtr.Zero) Marshal.Release(collectionPtr);
            Release(collection);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, int dwCoInit);
}
