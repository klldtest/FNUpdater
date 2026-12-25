using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.SafeDirectories)]

namespace FNUpdater;

internal static class NativeEngine
{
    public const string DllName = "fn_engine.dll";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void EventCallback(IntPtr utf8Json);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void register_callback(EventCallback? cb);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void cancel();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void reset_cancel();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int check([MarshalAs(UnmanagedType.LPUTF8Str)] string installDir);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int update(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        int workers,
        int cleanExtras,
        int forceVerify);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int list([MarshalAs(UnmanagedType.LPUTF8Str)] string installDir);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int download_file(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string fileName,
        int workers);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int clean(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        int apply);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int uninstall([MarshalAs(UnmanagedType.LPUTF8Str)] string installDir);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int library(int enabled);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int tags();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int set_tags([MarshalAs(UnmanagedType.LPUTF8Str)] string csvTags);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int login_device();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int launch(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string locale,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string preferredExe,
        int dryRun);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr sync_keyart(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string asset,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string container,
        int force,
        int manifestOnly);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void free_string(IntPtr ptr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void clear_cache();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr server_status(int preferLightswitch);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr list_accounts();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr switch_account([MarshalAs(UnmanagedType.LPUTF8Str)] string accountId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr remove_account([MarshalAs(UnmanagedType.LPUTF8Str)] string accountId);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr fetch_account_avatar(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string accountId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir);

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool K32EmptyWorkingSet(IntPtr proc);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();
}

internal sealed class EngineService : IDisposable
{
    private readonly string _enginePath;
    private readonly string _localDir;
    private readonly string _settingsPath;
    private readonly NativeEngine.EventCallback _callback;
    private readonly object _stateLock = new();

    public bool IsBusy { get; private set; }
    public string Mode { get; private set; } = "";
    public bool StopRequested { get; private set; }
    public bool EngineExists { get; private set; }
    public string EnginePath => _enginePath;
    public string LocalDir => _localDir;

    public event Action<JsonElement>? EventReceived;
    public event Action<string>? LogReceived;
    public event Action<string, int, bool>? Exited;

    public EngineService()
    {
        _enginePath = Path.Combine(AppContext.BaseDirectory, NativeEngine.DllName);
        _localDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FNUpdater");
        _settingsPath = Path.Combine(_localDir, "gui.json");
        _callback = OnNativeEvent;

        if (File.Exists(_enginePath))
        {
            EngineExists = true;
        }
        else
        {
            try
            {
                if (NativeLibrary.TryLoad(NativeEngine.DllName, typeof(EngineService).Assembly, DllImportSearchPath.SafeDirectories | DllImportSearchPath.UseDllDirectoryForDependencies, out _))
                    EngineExists = true;
            }
            catch { }
        }

        if (EngineExists)
        {
            try { NativeEngine.register_callback(_callback); } catch { }
            SetEfficiencyMode(false);
        }
    }

    private void OnNativeEvent(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        string? json = Marshal.PtrToStringUTF8(ptr);
        if (string.IsNullOrEmpty(json)) return;
        try
        {
            using var doc = JsonDocument.Parse(json);
            EventReceived?.Invoke(doc.RootElement.Clone());
        }
        catch
        {
            LogReceived?.Invoke("[raw] " + json);
        }
    }

    public AppSettings LoadSettings()
    {
        var s = new AppSettings();
        try
        {
            if (File.Exists(_settingsPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_settingsPath));
                var r = doc.RootElement;
                if (r.TryGetProperty("install_path", out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
                    s.install_path = p.GetString()!;
                if (r.TryGetProperty("clean_extras", out var c) && (c.ValueKind == JsonValueKind.True || c.ValueKind == JsonValueKind.False))
                    s.clean_extras = c.GetBoolean();
                if (r.TryGetProperty("workers", out var w) && w.ValueKind == JsonValueKind.Number)
                    s.workers = Math.Clamp(w.GetInt32(), 1, 32);
                if (r.TryGetProperty("locale", out var l) && l.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(l.GetString()))
                    s.locale = l.GetString()!;
                if (r.TryGetProperty("launch_exe", out var le) && le.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(le.GetString()))
                    s.launch_exe = le.GetString()!;
            }
        }
        catch { }
        return s;
    }

    public void SaveSettings(AppSettings s)
    {
        try
        {
            Directory.CreateDirectory(_localDir);
            File.WriteAllText(_settingsPath,
                JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch { }
    }

    public bool Start(string mode, params string[] extraArgs)
    {
        if (mode != "set-tags" && mode != "uninstall")
        {
            string? blockReason = NetworkGuard.GetBlockReason();
            if (blockReason != null)
            {
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { type = "error", message = blockReason }));
                EventReceived?.Invoke(doc.RootElement.Clone());
                return false;
            }
        }

        lock (_stateLock)
        {
            if (IsBusy || !EngineExists) return false;
            Mode = mode;
            IsBusy = true;
            StopRequested = false;
        }

        string path = GetArgValue(extraArgs, "--path") ?? "";
        string file = GetArgValue(extraArgs, "--file") ?? "";
        string tags = GetArgValue(extraArgs, "--tags") ?? "";
        string locale = GetArgValue(extraArgs, "--locale") ?? "en";
        string exe = GetArgValue(extraArgs, "--exe") ?? "auto";
        int workers = int.TryParse(GetArgValue(extraArgs, "--workers"), out int w) ? Math.Clamp(w, 1, 32) : 16;
        bool cleanExtras = HasFlag(extraArgs, "--clean-extras");
        bool forceVerify = HasFlag(extraArgs, "--force-verify");
        bool apply = HasFlag(extraArgs, "--apply");
        bool dryRun = HasFlag(extraArgs, "--dry-run");

        try { NativeEngine.register_callback(_callback); } catch { }
        SetEfficiencyMode(false);

        _ = Task.Run(() =>
        {
            int code = 1;
            try
            {
                code = mode switch
                {
                    "check" => NativeEngine.check(path),
                    "update" => NativeEngine.update(path, workers, cleanExtras ? 1 : 0, forceVerify ? 1 : 0),
                    "list" => NativeEngine.list(path),
                    "download-file" => NativeEngine.download_file(path, file, workers),
                    "clean" => NativeEngine.clean(path, apply ? 1 : 0),
                    "uninstall" => NativeEngine.uninstall(path),
                    "library" => NativeEngine.library(apply ? 1 : 0),
                    "tags" => NativeEngine.tags(),
                    "set-tags" => NativeEngine.set_tags(tags),
                    "login-device" => NativeEngine.login_device(),
                    "launch" => NativeEngine.launch(path, locale, exe, dryRun ? 1 : 0),
                    _ => 1,
                };
            }
            catch (Exception ex)
            {
                LogReceived?.Invoke("Native engine error: " + ex.Message);
                code = 1;
            }
            finally
            {
                string m;
                bool stopped;
                lock (_stateLock)
                {
                    m = Mode;
                    stopped = StopRequested || code == 3;
                    Mode = "";
                    IsBusy = false;
                    StopRequested = false;
                }
                Exited?.Invoke(m, code, stopped);
            }
        });

        return true;
    }

    public void StopUpdate()
    {
        lock (_stateLock)
        {
            if (!IsBusy || Mode != "update") return;
            StopRequested = true;
        }
        LogReceived?.Invoke("Stopping update... (progress saved to job.json)");
        try { NativeEngine.cancel(); } catch { }
    }

    public void StopUninstall()
    {
        lock (_stateLock)
        {
            if (!IsBusy || Mode != "uninstall") return;
            StopRequested = true;
        }
        LogReceived?.Invoke("Stopping uninstall...");
        try { NativeEngine.cancel(); } catch { }
    }

    public void CancelCurrent()
    {
        lock (_stateLock)
        {
            if (!IsBusy) return;
            StopRequested = true;
        }
        try { NativeEngine.cancel(); } catch { }
    }

    public void Kill()
    {
        try { NativeEngine.cancel(); } catch { }
    }

    public void Dispose()
    {
        Kill();
        try { NativeEngine.register_callback(null); } catch { }
    }

    public static Task<JsonElement?> GetServerStatusAsync(bool preferLightswitch)
    {
        return Task.Run<JsonElement?>(() =>
        {
            IntPtr ptr = IntPtr.Zero;
            try
            {
                ptr = NativeEngine.server_status(preferLightswitch ? 1 : 0);
                if (ptr == IntPtr.Zero) return null;
                string? json = Marshal.PtrToStringUTF8(ptr);
                if (string.IsNullOrWhiteSpace(json)) return null;
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.Clone();
            }
            catch
            {
                return null;
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    try { NativeEngine.free_string(ptr); } catch { }
                }
            }
        });
    }

    public static JsonElement? CallJsonString(Func<IntPtr> call)
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            ptr = call();
            if (ptr == IntPtr.Zero) return null;
            string? json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrWhiteSpace(json)) return null;
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch { return null; }
        finally
        {
            if (ptr != IntPtr.Zero) { try { NativeEngine.free_string(ptr); } catch { } }
        }
    }

    public static JsonElement? ListAccounts() => CallJsonString(NativeEngine.list_accounts);
    public static JsonElement? SwitchAccount(string accountId) => CallJsonString(() => NativeEngine.switch_account(accountId));
    public static JsonElement? RemoveAccount(string accountId) => CallJsonString(() => NativeEngine.remove_account(accountId));
    public static Task<JsonElement?> FetchAccountAvatarAsync(string accountId = "", string installDir = "") =>
        Task.Run(() => CallJsonString(() => NativeEngine.fetch_account_avatar(accountId ?? "", installDir ?? "")));

    public static bool IsAnyProcessRunning(HashSet<string> exeNames)
    {
        IntPtr snap = NativeEngine.CreateToolhelp32Snapshot(0x00000002u, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return false;
        try
        {
            var entry = new NativeEngine.PROCESSENTRY32W
            {
                dwSize = (uint)Marshal.SizeOf<NativeEngine.PROCESSENTRY32W>(),
            };
            if (!NativeEngine.Process32FirstW(snap, ref entry)) return false;
            do
            {
                if (!string.IsNullOrEmpty(entry.szExeFile) && exeNames.Contains(entry.szExeFile))
                    return true;
            } while (NativeEngine.Process32NextW(snap, ref entry));
            return false;
        }
        finally
        {
            NativeEngine.CloseHandle(snap);
        }
    }

    public static void SetEfficiencyMode(bool enable)
    {
        try
        {
            IntPtr proc = NativeEngine.GetCurrentProcess();
            var state = new NativeEngine.PROCESS_POWER_THROTTLING_STATE
            {
                Version = 1,
                ControlMask = 1,
                StateMask = enable ? 1u : 0u,
            };
            NativeEngine.SetProcessInformation(proc, 4, ref state, (uint)Marshal.SizeOf<NativeEngine.PROCESS_POWER_THROTTLING_STATE>());
            NativeEngine.SetPriorityClass(proc, enable ? 0x00004000u : 0x00000020u);
        }
        catch { }
    }

    public static void TrimMemory()
    {
        try { NativeEngine.clear_cache(); } catch { }
        try
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            IntPtr proc = NativeEngine.GetCurrentProcess();
            NativeEngine.K32EmptyWorkingSet(proc);
            NativeEngine.SetProcessWorkingSetSize(proc, (IntPtr)(-1), (IntPtr)(-1));
        }
        catch { }
    }

    public static string QuoteArg(string s)
    {
        var sb = new StringBuilder();
        sb.Append('"');
        int bs = 0;
        foreach (char c in s)
        {
            if (c == '\\') { bs++; continue; }
            if (c == '"') { sb.Append('\\', bs * 2 + 1).Append('"'); bs = 0; }
            else { if (bs > 0) { sb.Append('\\', bs); bs = 0; } sb.Append(c); }
        }
        if (bs > 0) sb.Append('\\', bs * 2);
        return sb.Append('"').ToString();
    }

    private static string? GetArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        return null;
    }

    private static bool HasFlag(string[] args, string flag)
    {
        foreach (string a in args)
            if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
