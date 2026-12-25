using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace FNUpdater;

public sealed class KeyArtSyncResult
{
    public BitmapImage? Image { get; init; }
    public string Source { get; init; } = "";
    public string Asset { get; init; } = "";
    public bool Updated { get; init; }
}

internal static class LiveBackgroundService
{
    public const string DefaultAsset = "Fort_Load_SeasonKeyArt";
    public const string DefaultContainer = "pakchunk0-WindowsClient";
    public const string LoginSkin = "CID_135_Athena_Commando_F_Jailbird";

    private static string CacheDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FNUpdater", "cache");

    private static string CachedImagePath => Path.Combine(CacheDir, "manifest_keyart.jpg");
    private static string LoginArtPath => Path.Combine(CacheDir, "login.png");

    public static BitmapImage? LoadCachedImage()
    {
        if (!File.Exists(CachedImagePath)) return null;
        return LoadBitmap(CachedImagePath);
    }

    public static Task<BitmapImage?> LoadCachedImageAsync() => Task.Run(LoadCachedImage);

    public static Task<BitmapImage?> LoadCachedLoginArtAsync() =>
        Task.Run(() => File.Exists(LoginArtPath) ? LoadBitmap(LoginArtPath, 512) : null);

    public static Task<BitmapImage?> SyncLoginArtAsync(string installPath, CancellationToken ct = default)
    {
        return Task.Run<BitmapImage?>(() =>
        {
            if (ct.IsCancellationRequested) return null;
            IntPtr ptr = IntPtr.Zero;
            try
            {
                ptr = NativeEngine.sync_keyart(installPath ?? "", LoginSkin, "", 0, 0);
                if (ptr == IntPtr.Zero) return null;
                string? jsonLine = Marshal.PtrToStringUTF8(ptr);
                if (string.IsNullOrWhiteSpace(jsonLine)) return null;

                using var doc = JsonDocument.Parse(jsonLine);
                var root = doc.RootElement;
                if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean()) return null;

                string path = root.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? LoginArtPath : LoginArtPath;
                return File.Exists(path) ? LoadBitmap(path, 512) : null;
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
        }, ct);
    }

    public static Task<KeyArtSyncResult?> SyncFromGameOrManifestAsync(string installPath, CancellationToken ct = default)
    {
        return Task.Run<KeyArtSyncResult?>(() =>
        {
            if (ct.IsCancellationRequested) return null;
            IntPtr ptr = IntPtr.Zero;
            try
            {
                ptr = NativeEngine.sync_keyart(installPath ?? "", DefaultAsset, DefaultContainer, 0, 0);
                if (ptr == IntPtr.Zero) return null;
                string? jsonLine = Marshal.PtrToStringUTF8(ptr);
                if (string.IsNullOrWhiteSpace(jsonLine)) return null;

                using var doc = JsonDocument.Parse(jsonLine);
                var root = doc.RootElement;
                if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean()) return null;

                bool updated = root.TryGetProperty("updated", out var uEl) && uEl.GetBoolean();
                string source = root.TryGetProperty("source", out var sEl) ? sEl.GetString() ?? "" : "";
                string asset = root.TryGetProperty("asset", out var aEl) ? aEl.GetString() ?? DefaultAsset : DefaultAsset;
                string path = root.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? CachedImagePath : CachedImagePath;

                if (!updated)
                {
                    return new KeyArtSyncResult { Updated = false, Source = source, Asset = asset };
                }

                var bmp = LoadBitmap(path);
                return new KeyArtSyncResult
                {
                    Image = bmp,
                    Updated = bmp != null,
                    Source = source,
                    Asset = asset,
                };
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
        }, ct);
    }

    private static BitmapImage? LoadBitmap(string path, int decodeWidth = 1440)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}
