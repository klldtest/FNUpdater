using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace FNUpdater;

internal static class NativeEngine
{
    public const string LibName = "fn_engine";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void EventCallback(IntPtr utf8Json);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void register_callback(EventCallback? cb);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void cancel();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void reset_cancel();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int check([MarshalAs(UnmanagedType.LPUTF8Str)] string installDir);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int update(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        int workers,
        int cleanExtras,
        int forceVerify);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int list([MarshalAs(UnmanagedType.LPUTF8Str)] string installDir);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int download_file(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string fileName,
        int workers);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int clean(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        int apply);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int uninstall([MarshalAs(UnmanagedType.LPUTF8Str)] string installDir);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int library(int enabled);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int tags();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int set_tags([MarshalAs(UnmanagedType.LPUTF8Str)] string csvTags);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int login_device();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int launch(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string locale,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string preferredExe,
        int dryRun);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr sync_keyart(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string asset,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string container,
        int force,
        int manifestOnly);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void free_string(IntPtr ptr);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void clear_cache();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr server_status(int preferLightswitch);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr list_accounts();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr switch_account([MarshalAs(UnmanagedType.LPUTF8Str)] string accountId);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr remove_account([MarshalAs(UnmanagedType.LPUTF8Str)] string accountId);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr fetch_account_avatar(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string accountId,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string installDir);

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr linux_readiness();

    [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr install_linux_runner();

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

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("libc.so.6", EntryPoint = "malloc_trim")]
    public static extern int malloc_trim(nuint pad);

    [DllImport("libc.so.6", EntryPoint = "mallopt")]
    public static extern int mallopt(int param, int value);
}

internal sealed class EngineService : IDisposable
{
    private readonly string _localDir;
    private readonly string _guiFile;
    private readonly string _settingsFile;
    private readonly NativeEngine.EventCallback _callback;
    private readonly object _stateLock = new();
    private readonly bool _loaded;

    public bool IsBusy { get; private set; }
    public string Mode { get; private set; } = "";
    public bool StopRequested { get; private set; }
    public bool EngineExists => _loaded;
    public string LocalDir => _localDir;

    public event Action<JsonElement>? EventReceived;
    public event Action<string>? LogReceived;
    public event Action<string, int, bool>? Exited;

    public EngineService()
    {
        _localDir = GetLocalDir();
        _guiFile = Path.Combine(_localDir, "gui.json");
        _settingsFile = Path.Combine(_localDir, "settings.json");
        _callback = OnNativeEvent;

        string fileName = OperatingSystem.IsWindows() ? "fn_engine.dll" : "libfn_engine.so";
        string path = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(path) && NativeLibrary.TryLoad(path, out _))
            _loaded = true;
        else if (NativeLibrary.TryLoad(NativeEngine.LibName, typeof(EngineService).Assembly, null, out _))
            _loaded = true;

        if (_loaded)
        {
            try { NativeEngine.register_callback(_callback); } catch { }
            SetEfficiencyMode(false);
        }
    }

    public static string GetLocalDir()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FNUpdater");
        }
        string? xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (!string.IsNullOrWhiteSpace(xdg))
            return Path.Combine(xdg, "FNUpdater");
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "share", "FNUpdater");
    }

    public static string GetCacheDir() => Path.Combine(GetLocalDir(), "cache");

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
            if (File.Exists(_guiFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_guiFile));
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
                if (r.TryGetProperty("linux_runner", out var lr) && lr.ValueKind == JsonValueKind.String)
                    s.linux_runner = lr.GetString() ?? "";
                if (r.TryGetProperty("linux_prefix", out var lp) && lp.ValueKind == JsonValueKind.String)
                    s.linux_prefix = lp.GetString() ?? "";
                if (r.TryGetProperty("linux_proton", out var lpr) && lpr.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(lpr.GetString()))
                    s.linux_proton = "GE-Proton";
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
            File.WriteAllText(_guiFile,
                JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            var dict = new Dictionary<string, object?>();
            if (File.Exists(_settingsFile))
            {
                try
                {
                    var existing = JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(_settingsFile));
                    if (existing != null) dict = existing;
                }
                catch { }
            }
            dict["linux_runner"] = s.linux_runner;
            dict["linux_prefix"] = s.linux_prefix;
            dict["linux_proton"] = OperatingSystem.IsLinux() ? "GE-Proton" : s.linux_proton;
            File.WriteAllText(_settingsFile,
                JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }),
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
            if (IsBusy || !_loaded) return false;
            Mode = mode;
            IsBusy = true;
            StopRequested = false;
        }

        string path = ArgVal(extraArgs, "--path") ?? "";
        string file = ArgVal(extraArgs, "--file") ?? "";
        string tags = ArgVal(extraArgs, "--tags") ?? "";
        string locale = ArgVal(extraArgs, "--locale") ?? "en";
        string exe = ArgVal(extraArgs, "--exe") ?? "auto";
        int workers = int.TryParse(ArgVal(extraArgs, "--workers"), out int w) ? Math.Clamp(w, 1, 32) : 16;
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

    public void CancelCurrent()
    {
        lock (_stateLock)
        {
            if (!IsBusy) return;
            StopRequested = true;
        }
        try { NativeEngine.cancel(); } catch { }
    }

    public static JsonElement? CallJson(Func<IntPtr> call)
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

    public static Task<JsonElement?> GetServerStatusAsync(bool preferLightswitch) =>
        Task.Run(() => CallJson(() => NativeEngine.server_status(preferLightswitch ? 1 : 0)));

    public static JsonElement? ListAccounts() => CallJson(NativeEngine.list_accounts);
    public static JsonElement? SwitchAccount(string accountId) => CallJson(() => NativeEngine.switch_account(accountId));
    public static JsonElement? RemoveAccount(string accountId) => CallJson(() => NativeEngine.remove_account(accountId));
    public static Task<JsonElement?> FetchAvatarAsync(string accountId, string installDir) =>
        Task.Run(() => CallJson(() => NativeEngine.fetch_account_avatar(accountId ?? "", installDir ?? "")));
    public static JsonElement? LinuxReadiness() => CallJson(NativeEngine.linux_readiness);
    public static Task<JsonElement?> InstallLinuxRunnerAsync() => Task.Run(() => CallJson(NativeEngine.install_linux_runner));

    public static void SetEfficiencyMode(bool enable)
    {
        if (!OperatingSystem.IsWindows()) return;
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
            if (OperatingSystem.IsWindows())
            {
                IntPtr proc = NativeEngine.GetCurrentProcess();
                NativeEngine.K32EmptyWorkingSet(proc);
                NativeEngine.SetProcessWorkingSetSize(proc, (IntPtr)(-1), (IntPtr)(-1));
            }
            else if (OperatingSystem.IsLinux())
            {
                NativeEngine.malloc_trim(0);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_loaded)
        {
            try { NativeEngine.cancel(); } catch { }
            try { NativeEngine.register_callback(null); } catch { }
        }
    }

    private static string? ArgVal(string[] args, string flag)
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
