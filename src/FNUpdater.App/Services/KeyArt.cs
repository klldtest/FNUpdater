using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia.Media.Imaging;

namespace FNUpdater;

internal static class KeyArt
{
    public const string DefaultAsset = "Fort_Load_SeasonKeyArt";
    public const string DefaultContainer = "pakchunk0-WindowsClient";
    public const string LoginSkin = "CID_135_Athena_Commando_F_Jailbird";

    private static string CachePath => Path.Combine(EngineService.GetCacheDir(), "manifest_keyart.jpg");
    private static string LoginPath => Path.Combine(EngineService.GetCacheDir(), "login.png");

    public static Task<Bitmap?> LoadCachedAsync() => Task.Run(() => DecodeFull(CachePath));
    public static Task<Bitmap?> LoadLoginAsync() => Task.Run(() => Decode(LoginPath, 512));

    public static Task PrewarmLoginAsync(string installPath) => Task.Run(() =>
    {
        if (File.Exists(LoginPath)) return;
        IntPtr ptr = IntPtr.Zero;
        try { ptr = NativeEngine.sync_keyart(installPath ?? "", LoginSkin, "", 0, 0); }
        catch { }
        finally { if (ptr != IntPtr.Zero) { try { NativeEngine.free_string(ptr); } catch { } } }
    });

    public static Task<Bitmap?> SyncLoginAsync(string installPath) => Task.Run<Bitmap?>(() =>
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            ptr = NativeEngine.sync_keyart(installPath ?? "", LoginSkin, "", 0, 0);
            if (ptr == IntPtr.Zero) return null;
            string? json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrWhiteSpace(json)) return null;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean()) return null;
            string path = doc.RootElement.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? LoginPath : LoginPath;
            return Decode(path, 512);
        }
        catch { return null; }
        finally { if (ptr != IntPtr.Zero) { try { NativeEngine.free_string(ptr); } catch { } } }
    });

    public static Task<Bitmap?> SyncHeroAsync(string installPath) => Task.Run<Bitmap?>(() =>
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            ptr = NativeEngine.sync_keyart(installPath ?? "", DefaultAsset, DefaultContainer, 0, 0);
            if (ptr == IntPtr.Zero) return null;
            string? json = Marshal.PtrToStringUTF8(ptr);
            if (string.IsNullOrWhiteSpace(json)) return null;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean()) return null;
            string path = doc.RootElement.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? CachePath : CachePath;
            return DecodeFull(path);
        }
        catch { return null; }
        finally { if (ptr != IntPtr.Zero) { try { NativeEngine.free_string(ptr); } catch { } } }
    });

    private static Bitmap? DecodeFull(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            return new Bitmap(ms);
        }
        catch { return null; }
    }

    private static Bitmap? Decode(string path, int width)
    {
        if (!File.Exists(path)) return null;
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            using var ms = new MemoryStream(bytes);
            return Bitmap.DecodeToWidth(ms, width);
        }
        catch { return null; }
    }
}
