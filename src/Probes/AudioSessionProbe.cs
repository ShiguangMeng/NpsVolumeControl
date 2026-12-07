using System.IO;
using System.Runtime.InteropServices;
using NpsVolumeControl.Native;
using SkiaSharp;

namespace NpsVolumeControl.Probes;

/// <summary>会话状态（与 WASAPI 的 <c>AudioSessionState</c> 对齐）。</summary>
internal enum AudioSessionState { Inactive = 0, Active = 1, Expired = 2 }

/// <summary>一个音频会话（音量合成器里的一行 = 一个应用的声音）。</summary>
internal sealed class AudioSessionInfo
{
    /// <summary>会话实例标识（唯一且稳定），写回音量时靠它重新定位会话。</summary>
    public string Key { get; init; } = "";

    public uint ProcessId { get; init; }

    /// <summary>显示名：系统声音固定为「系统声音」，其余优先用会话自带名，其次用进程名。</summary>
    public string Name { get; init; } = "";

    public string ExePath { get; init; } = "";

    /// <summary>会话自带的图标路径。形如 <c>@文件,-资源号</c> 时是资源字符串引用，不是文件路径。</summary>
    public string IconPath { get; init; } = "";

    public bool IsSystemSounds { get; init; }

    public AudioSessionState State { get; init; }

    /// <summary>当前主音量（0~1）。拖动时由界面就地改写，下一拍由采集结果覆盖。</summary>
    public float Volume { get; set; }

    public bool Muted { get; set; }

    /// <summary>应用图标；取不到时为 null，渲染端画扬声器占位。</summary>
    public SKBitmap? Icon { get; set; }

    /// <summary>会话是否正在发声 —— 合成器里据此分区显示（活动的排前面）。</summary>
    public bool IsActive => State == AudioSessionState.Active;
}

/// <summary>音量合成器快照。</summary>
internal sealed class AudioSessionSnapshot
{
    public static readonly AudioSessionSnapshot Empty = new(Array.Empty<AudioSessionInfo>(), false, "尚未采集");

    public AudioSessionSnapshot(AudioSessionInfo[] sessions, bool available, string note)
    {
        Sessions = sessions;
        Available = available;
        Note = note;
    }

    public AudioSessionInfo[] Sessions { get; }
    public bool Available { get; }

    /// <summary>不可用时的原因（没有输出设备 / 取不到会话等）。</summary>
    public string Note { get; }
}

/// <summary>
/// 音量合成器探针：枚举默认输出端点上的**音频会话**（每个正在发声的应用一个），
/// 读写各自的音量与静音 —— 即系统「音量合成器」（SndVol）那张列表。
///
/// 取数链：<c>IMMDevice.Activate(IAudioSessionManager2)</c> → <c>GetSessionEnumerator</c>
/// → <c>IAudioSessionControl2</c>（拿进程号 / 会话标识 / 状态）→ 对会话 QueryInterface
/// <c>ISimpleAudioVolume</c>（拿音量与静音）。整条链都走裸接口指针，理由见 <see cref="CoreAudio"/>。
///
/// ★ 会话对象不跨调用缓存：写入时按 <see cref="AudioSessionInfo.Key"/> **重新枚举定位**。
///   一是 COM 对象不能跨线程（见层注释），二是会话本身会被系统回收 ——
///   缓存下来的对象可能指向已经结束的会话，写进去要么失败要么写错对象。
///   代价是一次枚举（毫秒级），换来的是「拖滑块永远作用在当前真实的会话上」。
/// </summary>
internal sealed class AudioSessionProbe
{
    // IID 一律从接口特性派生，不另写一份字面量 ——
    // ⚠️ 曾经「静态字段写 A、接口特性写 B」，两处不一致导致 QI 一直 E_NOINTERFACE、
    // 而按类型包装又抛 InvalidCastException；表现是「会话数明明有 7 个，却一个都读不出来」。
    private static readonly Guid IidAudioSessionManager2 = typeof(IAudioSessionManager2).GUID;

    /// <summary>会话枚举器给的是 <c>IAudioSessionControl*</c>，拿扩展接口必须按这个 IID 显式 QueryInterface。</summary>
    private static readonly Guid IidAudioSessionControl2 = typeof(IAudioSessionControl2).GUID;

    private static readonly Guid IidSimpleAudioVolume = typeof(ISimpleAudioVolume).GUID;

    /// <summary>
    /// 音量合成器忽略的进程（按 exe 文件名精确匹配，不区分大小写）。
    /// 宿主 NotchPeninsula 的播放会话供频谱采样使用，从这里调节会与频谱互相干扰；
    /// Rainmeter 的音频皮肤同理 —— 两者都不进合成器列表。
    /// </summary>
    private static readonly string[] IgnoredProcessNames = { "notchpeninsula.exe", "rainmeter.exe" };

    /// <summary>exe 路径的文件名命中忽略名单时返回 true（空路径的系统声音会话不受影响）。</summary>
    private static bool IsIgnoredProcess(string exePath)
    {
        if (exePath.Length == 0) return false;

        string fileName = System.IO.Path.GetFileName(exePath);
        foreach (string ignored in IgnoredProcessNames)
        {
            if (string.Equals(fileName, ignored, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>图标缓存上限：超过就整体清掉重建（应用数量不会长期超过这个量级）。</summary>
    private const int IconCacheLimit = 96;

    private readonly object _gate = new();
    private AudioSessionSnapshot _current = AudioSessionSnapshot.Empty;
    private readonly Dictionary<string, SKBitmap> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    public AudioSessionSnapshot Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>
    /// 释放图标缓存的原生位图。渲染线程可能正读某张位图 —— 位图对象置空后
    /// Skia 的 SKBitmap Dispose 是引用安全的（旧快照持有自己的引用），插件卸载时机上也不会再有帧。
    /// </summary>
    public void ClearIcons()
    {
        lock (_gate)
        {
            foreach (var icon in _iconCache.Values)
            {
                try { icon.Dispose(); }
                catch { }
            }
            _iconCache.Clear();
        }
    }

    /// <summary>最近一次失败原因（排错用）。</summary>
    public string LastDiagnostic { get; private set; } = "";

    // ── 采集 ─────────────────────────────────────────────────────────────

    /// <summary>采一次会话列表（后台刷新线程调用）。</summary>
    public void Refresh()
    {
        var sessions = new List<AudioSessionInfo>();
        string diagnostic = "";

        try
        {
            if (!TryOpenManager(out object? manager, out diagnostic))
            {
                Publish(new AudioSessionSnapshot(Array.Empty<AudioSessionInfo>(), false, diagnostic));
                return;
            }

            try
            {
                Collect((IAudioSessionManager2)manager!, sessions, out diagnostic);
            }
            finally { CoreAudio.Release(manager); }

            LastDiagnostic = sessions.Count == 0 ? (diagnostic.Length > 0 ? diagnostic : "当前没有音频会话") : "";
            Publish(new AudioSessionSnapshot(Sort(sessions), true, LastDiagnostic));
        }
        catch (Exception ex)
        {
            LastDiagnostic = $"枚举音频会话异常：{ex.GetType().Name} {ex.Message}";
            Publish(new AudioSessionSnapshot(Array.Empty<AudioSessionInfo>(), false, LastDiagnostic));
        }
    }

    private static void Collect(IAudioSessionManager2 manager, List<AudioSessionInfo> result, out string diagnostic)
    {
        diagnostic = "";
        IntPtr enumeratorPtr = IntPtr.Zero;
        object? sessionEnumerator = null;

        try
        {
            int hr = manager.GetSessionEnumerator(out enumeratorPtr);
            if (hr != 0 || enumeratorPtr == IntPtr.Zero)
            {
                diagnostic = $"GetSessionEnumerator 失败 hr=0x{hr:X8}";
                return;
            }

            sessionEnumerator = CoreAudio.Wrap<IAudioSessionEnumerator>(ref enumeratorPtr);
            var enumerator = (IAudioSessionEnumerator)sessionEnumerator;

            if (enumerator.GetCount(out int count) != 0 || count <= 0)
            {
                diagnostic = "会话数为 0";
                return;
            }

            for (int i = 0; i < count; i++)
            {
                var info = ReadSession(enumerator, i, out string readError);
                if (info != null) result.Add(info);
                else if (diagnostic.Length == 0 && readError.Length > 0)
                    diagnostic = $"读取第 {i} 个会话失败：{readError}";
            }
        }
        finally
        {
            if (enumeratorPtr != IntPtr.Zero) Marshal.Release(enumeratorPtr);
            CoreAudio.Release(sessionEnumerator);
        }
    }

    private static AudioSessionInfo? ReadSession(IAudioSessionEnumerator enumerator, int index, out string error)
    {
        error = "";
        IntPtr controlPtr = IntPtr.Zero;
        IntPtr volumePtr = IntPtr.Zero;
        object? control = null;
        object? volume = null;

        try
        {
            int hr = enumerator.GetSession(index, out controlPtr);
            if (hr != 0 || controlPtr == IntPtr.Zero)
            {
                error = $"GetSession hr=0x{hr:X8}";
                return null;
            }

            control = CoreAudio.Wrap<IAudioSessionControl2>(ref controlPtr);
            var session = (IAudioSessionControl2)control;

            session.GetState(out int stateRaw);
            var state = stateRaw switch
            {
                1 => AudioSessionState.Active,
                2 => AudioSessionState.Expired,
                _ => AudioSessionState.Inactive,
            };

            // 已结束的会话不再展示（系统仍会短暂保留，拖进去只会是个死条目）
            if (state == AudioSessionState.Expired) return null;

            session.GetProcessId(out uint processId);
            bool isSystemSounds = session.IsSystemSoundsSession() == 0;

            string key = session.GetSessionIdentifier(out IntPtr keyPtr) == 0 ? TakeString(keyPtr) : "";
            if (key.Length == 0) key = $"pid:{processId}";

            string exePath = isSystemSounds ? "" : ResolveExePath(processId);

            // 忽略名单：宿主自己（它的播放会话供频谱采样，从这里调节会互相干扰）与 Rainmeter。
            // 命中即整条跳过 —— 不进列表、不做音量 QI，合成器里根本不出现。
            if (IsIgnoredProcess(exePath)) return null;

            string displayName = session.GetDisplayName(out IntPtr namePtr) == 0 ? TakeString(namePtr) : "";
            string name = ResolveName(isSystemSounds, displayName, exePath, processId);
            string iconPath = session.GetIconPath(out IntPtr iconPtr) == 0 ? TakeString(iconPtr) : "";

            float level = 0f;
            bool muted = false;
            if (CoreAudio.QueryInterface(GetUnknown(session), IidSimpleAudioVolume, out volumePtr) == 0 &&
                volumePtr != IntPtr.Zero)
            {
                volume = CoreAudio.Wrap<ISimpleAudioVolume>(ref volumePtr);
                var simple = (ISimpleAudioVolume)volume;
                if (simple.GetMasterVolume(out float v) == 0) level = Math.Clamp(v, 0f, 1f);
                if (simple.GetMute(out bool m) == 0) muted = m;
            }

            return new AudioSessionInfo
            {
                Key = key,
                ProcessId = processId,
                Name = name,
                ExePath = exePath,
                IconPath = iconPath,
                IsSystemSounds = isSystemSounds,
                State = state,
                Volume = level,
                Muted = muted,
            };
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}：{ex.Message}";
            return null;
        }
        finally
        {
            if (controlPtr != IntPtr.Zero) Marshal.Release(controlPtr);
            if (volumePtr != IntPtr.Zero) Marshal.Release(volumePtr);
            CoreAudio.Release(volume);
            CoreAudio.Release(control);
        }
    }

    /// <summary>活动的排前面，其次按名字；「系统声音」固定排最后（与系统合成器的观感一致）。</summary>
    private static AudioSessionInfo[] Sort(List<AudioSessionInfo> sessions)
    {
        return sessions
            .OrderBy(s => s.IsSystemSounds ? 1 : 0)
            .ThenByDescending(s => s.IsActive)
            .ThenBy(s => s.Name, StringComparer.CurrentCulture)
            .ToArray();
    }

    /// <summary>发布快照，顺带给每行补上图标（按 exe 路径缓存，重复采集不再取图）。调用方负责加锁。</summary>
    private void Publish(AudioSessionSnapshot snapshot)
    {
        lock (_gate)
        {
            foreach (var session in snapshot.Sessions)
            {
                if (session.IconPath.Length == 0 && session.ExePath.Length == 0) continue;
                session.Icon = GetIcon(session.IconPath, session.ExePath);
            }
            _current = snapshot;
        }
    }

    /// <summary>
    /// 诊断用：把「设备 → 会话管理器 → 会话枚举器 → 每个会话」这条链的每一跳 HRESULT
    /// 与关键返回值原样列出。会话数为 0 或读取失败时先看这份原始清单，别凭猜改判据。
    /// </summary>
    public static string DumpRaw()
    {
        var sb = new System.Text.StringBuilder();

        if (!TryOpenManager(out object? manager, out string diagnostic))
        {
            sb.AppendLine($"  打开会话管理器失败：{diagnostic}");
            return sb.ToString();
        }

        try
        {
            IntPtr enumeratorPtr = IntPtr.Zero;
            int hr = ((IAudioSessionManager2)manager!).GetSessionEnumerator(out enumeratorPtr);
            sb.AppendLine($"  GetSessionEnumerator hr=0x{hr:X8} ptr=0x{enumeratorPtr.ToInt64():X}");

            if (hr != 0 || enumeratorPtr == IntPtr.Zero) return sb.ToString();

            object? sessionEnumerator = null;
            try
            {
                sessionEnumerator = CoreAudio.Wrap<IAudioSessionEnumerator>(ref enumeratorPtr);
                var enumerator = (IAudioSessionEnumerator)sessionEnumerator;

                hr = enumerator.GetCount(out int count);
                sb.AppendLine($"  GetCount hr=0x{hr:X8} count={count}");

                for (int i = 0; i < Math.Min(count, 6); i++)
                {
                    IntPtr ctrlPtr = IntPtr.Zero;
                    hr = enumerator.GetSession(i, out ctrlPtr);
                    sb.Append($"    [{i}] GetSession hr=0x{hr:X8} ptr=0x{ctrlPtr.ToInt64():X}");
                    if (hr != 0 || ctrlPtr == IntPtr.Zero) { sb.AppendLine(); continue; }

                    try
                    {
                        var iid2 = IidAudioSessionControl2;
                        int qi2 = Marshal.QueryInterface(ctrlPtr, iid2, out IntPtr ctrl2Ptr);
                        var iidVol = IidSimpleAudioVolume;
                        int qiVol = Marshal.QueryInterface(ctrlPtr, iidVol, out IntPtr volPtr);

                        sb.AppendLine();
                        sb.AppendLine($"        QI(IAudioSessionControl2) hr=0x{qi2:X8} ptr=0x{ctrl2Ptr.ToInt64():X}");
                        sb.AppendLine($"        QI(ISimpleAudioVolume)    hr=0x{qiVol:X8} ptr=0x{volPtr.ToInt64():X}");

                        if (qi2 == 0 && ctrl2Ptr != IntPtr.Zero)
                        {
                            var control2 = CoreAudio.Wrap<IAudioSessionControl2>(ref ctrl2Ptr);
                            var c2 = (IAudioSessionControl2)control2;
                            int stateHr = c2.GetState(out int state);
                            int pidHr = c2.GetProcessId(out uint pid);
                            string id = c2.GetSessionIdentifier(out IntPtr idPtr) == 0 ? TakeString(idPtr) : "";
                            sb.AppendLine($"        GetState hr=0x{stateHr:X8} state={state}｜GetProcessId hr=0x{pidHr:X8} pid={pid}");
                            sb.AppendLine($"        标识「{id}」｜系统声音会话={c2.IsSystemSoundsSession() == 0}");

                            // 图标链路诊断：图标为「无」时看这一行
                            string iconPath = c2.GetIconPath(out IntPtr ip) == 0 ? TakeString(ip) : "";
                            string exe = ResolveExePath(c2.GetProcessId(out uint p2) == 0 ? p2 : 0);
                            uint n = 0; IntPtr lg = IntPtr.Zero, sm = IntPtr.Zero;
                            if (exe.Length > 0) n = Win32.ExtractIconEx(exe, 0, out lg, out sm, 1);
                            var bmp = IconRenderer.FromIconHandle(lg != IntPtr.Zero ? lg : sm, 32);
                            if (lg != IntPtr.Zero) Win32.DestroyIcon(lg);
                            if (sm != IntPtr.Zero) Win32.DestroyIcon(sm);
                            sb.AppendLine($"        图标路径「{iconPath}」exe「{exe}」ExtractIconEx={n} 位图={(bmp != null ? bmp.Width + "×" + bmp.Height : "null")}");
                            CoreAudio.Release(control2);
                        }

                        if (qiVol == 0 && volPtr != IntPtr.Zero)
                        {
                            var simple = CoreAudio.Wrap<ISimpleAudioVolume>(ref volPtr);
                            var s = (ISimpleAudioVolume)simple;
                            int vHr = s.GetMasterVolume(out float v);
                            int mHr = s.GetMute(out bool m);
                            sb.AppendLine($"        GetMasterVolume hr=0x{vHr:X8} = {v:F3}｜GetMute hr=0x{mHr:X8} = {m}");
                            CoreAudio.Release(simple);
                        }

                        if (ctrl2Ptr != IntPtr.Zero) Marshal.Release(ctrl2Ptr);
                        if (volPtr != IntPtr.Zero) Marshal.Release(volPtr);
                    }
                    finally
                    {
                        if (ctrlPtr != IntPtr.Zero) Marshal.Release(ctrlPtr);
                    }
                }
            }
            finally
            {
                if (enumeratorPtr != IntPtr.Zero) Marshal.Release(enumeratorPtr);
                CoreAudio.Release(sessionEnumerator);
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  异常：{ex.GetType().Name} {ex.Message}");
        }
        finally { CoreAudio.Release(manager); }

        return sb.ToString();
    }

    // ── 写入 ─────────────────────────────────────────────────────────────

    /// <summary>设置某个会话的音量（0~1）。</summary>
    public bool SetVolume(string key, float scalar) => Apply(key, Math.Clamp(scalar, 0f, 1f), null);

    /// <summary>设置某个会话的静音。</summary>
    public bool SetMute(string key, bool muted) => Apply(key, null, muted);

    /// <summary>
    /// 按会话标识重新定位并执行一次写入（音量或静音二选一）。
    /// 定位不到（会话已结束 / 应用退出）时返回 false 并记录原因。
    ///
    /// 不用委托而是直接把参数带进来：COM 方法的 EventContext 是 <c>ref Guid</c>，
    /// 而 C# 的 lambda 不支持 ref 参数，写成委托会在调用处报 CS1676。
    /// </summary>
    private bool Apply(string key, float? volume, bool? mute)
    {
        string diagnostic = "";
        IntPtr enumeratorPtr = IntPtr.Zero;
        object? manager = null;
        object? sessionEnumerator = null;

        try
        {
            if (!TryOpenManager(out manager, out diagnostic))
            {
                LastDiagnostic = diagnostic;
                return false;
            }

            if (((IAudioSessionManager2)manager!).GetSessionEnumerator(out enumeratorPtr) != 0 ||
                enumeratorPtr == IntPtr.Zero)
            {
                LastDiagnostic = "重新定位会话失败：取不到会话枚举器";
                return false;
            }

            sessionEnumerator = CoreAudio.Wrap<IAudioSessionEnumerator>(ref enumeratorPtr);
            var enumerator = (IAudioSessionEnumerator)sessionEnumerator;

            if (enumerator.GetCount(out int count) != 0 || count <= 0)
            {
                LastDiagnostic = "重新定位会话失败：会话数为 0";
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                if (TryWriteAt(enumerator, i, key, volume, mute)) return true;
            }

            LastDiagnostic = "会话已结束（应用可能已关闭）";
            return false;
        }
        catch (Exception ex)
        {
            LastDiagnostic = $"写入会话音量异常：{ex.GetType().Name} {ex.Message}";
            return false;
        }
        finally
        {
            if (enumeratorPtr != IntPtr.Zero) Marshal.Release(enumeratorPtr);
            CoreAudio.Release(sessionEnumerator);
            CoreAudio.Release(manager);
        }
    }

    private static bool TryWriteAt(IAudioSessionEnumerator enumerator, int index, string key,
        float? volume, bool? mute)
    {
        IntPtr controlPtr = IntPtr.Zero;
        IntPtr volumePtr = IntPtr.Zero;
        object? control = null;
        object? simpleVolume = null;

        try
        {
            if (enumerator.GetSession(index, out controlPtr) != 0 || controlPtr == IntPtr.Zero) return false;

            control = CoreAudio.Wrap<IAudioSessionControl2>(ref controlPtr);
            var session = (IAudioSessionControl2)control;

            string id = session.GetSessionIdentifier(out IntPtr idPtr) == 0 ? TakeString(idPtr) : "";
            if (id.Length == 0)
            {
                session.GetProcessId(out uint pid);
                id = $"pid:{pid}";
            }
            if (!string.Equals(id, key, StringComparison.Ordinal)) return false;

            if (CoreAudio.QueryInterface(GetUnknown(session), IidSimpleAudioVolume, out volumePtr) != 0 ||
                volumePtr == IntPtr.Zero)
                return false;

            simpleVolume = CoreAudio.Wrap<ISimpleAudioVolume>(ref volumePtr);
            var simple = (ISimpleAudioVolume)simpleVolume;
            var ctx = Guid.Empty;

            if (volume.HasValue) return simple.SetMasterVolume(volume.Value, ref ctx) == 0;
            if (mute.HasValue) return simple.SetMute(mute.Value, ref ctx) == 0;
            return false;
        }
        catch { return false; }
        finally
        {
            if (controlPtr != IntPtr.Zero) Marshal.Release(controlPtr);
            if (volumePtr != IntPtr.Zero) Marshal.Release(volumePtr);
            CoreAudio.Release(simpleVolume);
            CoreAudio.Release(control);
        }
    }

    // ── 设备 / 会话管理器 ─────────────────────────────────────────────────

    private static bool TryOpenManager(out object? manager, out string diagnostic)
    {
        manager = null;
        if (!CoreAudio.TryOpenDefaultRenderDevice(out IntPtr devicePtr, out diagnostic)) return false;

        object? device = null;
        IntPtr managerPtr = IntPtr.Zero;
        try
        {
            device = CoreAudio.Wrap<CoreAudio.IMMDevice>(ref devicePtr);
            var iid = IidAudioSessionManager2;
            int hr = ((CoreAudio.IMMDevice)device).Activate(ref iid, CoreAudio.CLSCTX.All, IntPtr.Zero, out managerPtr);
            if (hr != 0 || managerPtr == IntPtr.Zero)
            {
                diagnostic = $"Activate(IAudioSessionManager2) 失败 hr=0x{hr:X8}";
                return false;
            }

            manager = CoreAudio.Wrap<IAudioSessionManager2>(ref managerPtr);
            return true;
        }
        catch (Exception ex)
        {
            diagnostic = $"打开会话管理器失败：{ex.GetType().Name} {ex.Message}";
            return false;
        }
        finally
        {
            if (devicePtr != IntPtr.Zero) Marshal.Release(devicePtr);
            if (managerPtr != IntPtr.Zero) Marshal.Release(managerPtr);
            CoreAudio.Release(device);
        }
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────

    /// <summary>取 RCW 背后的 IUnknown 指针（供 QueryInterface 用）。</summary>
    private static IntPtr GetUnknown(object comObject) => Marshal.GetIUnknownForObject(comObject);

    /// <summary>读一个由 COM 用 CoTaskMem 分配的字符串出参，读完立刻释放。</summary>
    private static string TakeString(IntPtr pointer)
    {
        if (pointer == IntPtr.Zero) return "";
        try { return (Marshal.PtrToStringUni(pointer) ?? "").Trim(); }
        catch { return ""; }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    private static string ResolveExePath(uint processId)
    {
        if (processId == 0) return "";
        IntPtr process = IntPtr.Zero;
        try
        {
            process = Win32.OpenProcess(Win32.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (process == IntPtr.Zero) return "";

            var sb = new System.Text.StringBuilder(512);
            uint size = (uint)sb.Capacity;
            return Win32.QueryFullProcessImageName(process, 0, sb, ref size) ? sb.ToString() : "";
        }
        catch { return ""; }
        finally { if (process != IntPtr.Zero) Win32.CloseHandle(process); }
    }

    private static string ResolveName(bool isSystemSounds, string displayName, string exePath, uint processId)
    {
        if (isSystemSounds) return "系统声音";
        if (displayName.Length > 0) return displayName;
        if (exePath.Length > 0)
        {
            string baseName = Path.GetFileNameWithoutExtension(exePath);
            if (baseName.Length > 0) return baseName;
        }
        return processId == 0 ? "系统声音" : $"进程 {processId}";
    }

    private SKBitmap? GetIcon(string iconPath, string exePath)
    {
        string key = iconPath.Length > 0 ? iconPath : exePath;

        lock (_gate)
        {
            if (_iconCache.TryGetValue(key, out var cached)) return cached;
        }

        var icon = LoadIcon(iconPath, exePath);

        lock (_gate)
        {
            if (_iconCache.Count >= IconCacheLimit) _iconCache.Clear();
            _iconCache[key] = icon!;
        }
        return icon;
    }

    /// <summary>
    /// 取图标：先看会话自带的 IconPath（形如 <c>@C:\...\AudioSrv.Dll,-203</c> 时按资源号取，
    /// 这种「@文件,-资源号」是资源字符串引用，不是文件路径），再退回进程可执行文件。
    /// </summary>
    private static SKBitmap? LoadIcon(string iconPath, string exePath)
    {
        if (iconPath.StartsWith('@'))
        {
            int comma = iconPath.LastIndexOf(',');
            if (comma > 1 && int.TryParse(iconPath[(comma + 1)..], out int resourceId))
            {
                string file = Environment.ExpandEnvironmentVariables(iconPath[1..comma]);
                var fromResource = ExtractIcon(file, -Math.Abs(resourceId));
                if (fromResource != null) return fromResource;
            }
        }
        else if (iconPath.Length > 0 && File.Exists(iconPath))
        {
            var fromFile = ExtractIcon(iconPath, 0);
            if (fromFile != null) return fromFile;
        }

        return exePath.Length > 0 ? ExtractIcon(exePath, 0) : null;
    }

    /// <summary>
    /// 从文件里取图标并转成位图。<paramref name="iconIndex"/> 为负时按**资源号**取
    /// （<c>ExtractIconEx</c> 的约定），这正是「@文件,-资源号」需要的用法。
    /// </summary>
    private static SKBitmap? ExtractIcon(string file, int iconIndex)
    {
        IntPtr large = IntPtr.Zero, small = IntPtr.Zero;
        try
        {
            if (Win32.ExtractIconEx(file, iconIndex, out large, out small, 1) == 0) return null;

            // 优先大图（缩到 24px 比把 16px 放大清楚）
            IntPtr source = large != IntPtr.Zero ? large : small;
            return source == IntPtr.Zero ? null : IconRenderer.FromIconHandle(source, 32);
        }
        catch { return null; }
        finally
        {
            if (large != IntPtr.Zero) Win32.DestroyIcon(large);
            if (small != IntPtr.Zero) Win32.DestroyIcon(small);
        }
    }
}

// ── WASAPI 会话接口 ───────────────────────────────────────────────────────
//
// 方法顺序必须与 vtable 完全一致（COM 接口按声明顺序排槽位）；
// 出参一律 out IntPtr，理由见 CoreAudio 的层注释。

[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    // IAudioSessionManager
    [PreserveSig] int GetAudioSessionControl(ref Guid audioSessionGuid, uint streamFlags, out IntPtr sessionControl);
    [PreserveSig] int GetSimpleAudioVolume(ref Guid audioSessionGuid, uint streamFlags, out IntPtr simpleAudioVolume);

    // IAudioSessionManager2
    [PreserveSig] int GetSessionEnumerator(out IntPtr sessionEnumerator);
    [PreserveSig] int RegisterSessionNotification(IntPtr sessionNotification);
    [PreserveSig] int UnregisterSessionNotification(IntPtr sessionNotification);
    [PreserveSig] int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);
    [PreserveSig] int UnregisterDuckNotification(IntPtr duckNotification);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator
{
    [PreserveSig] int GetCount(out int sessionCount);
    [PreserveSig] int GetSession(int sessionIndex, out IntPtr session);
}

[ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2
{
    // IAudioSessionControl
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName(out IntPtr displayName);
    [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
    [PreserveSig] int GetIconPath(out IntPtr iconPath);
    [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
    [PreserveSig] int GetGroupingParam(out Guid groupingParam);
    [PreserveSig] int SetGroupingParam(ref Guid groupingOverride, ref Guid eventContext);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr newNotifications);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr newNotifications);

    // IAudioSessionControl2
    [PreserveSig] int GetSessionIdentifier(out IntPtr sessionIdentifier);
    [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr sessionInstanceIdentifier);
    [PreserveSig] int GetProcessId(out uint processId);

    /// <summary>S_OK = 是系统声音会话；S_FALSE = 不是。</summary>
    [PreserveSig] int IsSystemSoundsSession();

    [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
}

[ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"),
 InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISimpleAudioVolume
{
    [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
    [PreserveSig] int GetMasterVolume(out float level);
    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}
