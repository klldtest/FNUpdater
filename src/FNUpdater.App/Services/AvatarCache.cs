using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace FNUpdater;

internal static class AvatarCacheService
{
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, (DateTime Stamp, BitmapImage Image)> MemoryCache = new(StringComparer.OrdinalIgnoreCase);

    public static string TempDirectory => Path.Combine(Path.GetTempPath(), "fnupdater_avatars");

    public static BitmapImage? LoadCached(string accountId, int decodePixelWidth = 112)
    {
        string safeId = SanitizeId(accountId);
        if (string.IsNullOrEmpty(safeId)) return null;

        string? path = ResolveTempAvatarPath(safeId);
        if (path == null || !File.Exists(path)) return null;

        DateTime stamp;
        try
        {
            stamp = File.GetLastWriteTimeUtc(path);
        }
        catch
        {
            return null;
        }

        lock (CacheLock)
        {
            if (MemoryCache.TryGetValue(safeId, out var cached) && cached.Stamp == stamp)
                return cached.Image;
        }

        try
        {
            var bmp = DecodeBitmap(path, decodePixelWidth);
            lock (CacheLock)
            {
                MemoryCache[safeId] = (stamp, bmp);
            }
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return new string(raw.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-').ToArray());
    }

    private static string? ResolveTempAvatarPath(string safeId)
    {
        string baseDir = Path.GetFullPath(TempDirectory) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(TempDirectory, $"{safeId}.png"));
        return full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    public static string? GetActiveAccountId()
    {
        var listed = EngineService.ListAccounts();
        if (listed is JsonElement root && root.TryGetProperty("active_id", out var idEl))
        {
            string id = idEl.GetString() ?? "";
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }
        return null;
    }

    public static async Task<(BitmapImage? Image, bool FromCache)> RefreshAsync(
        string accountId,
        string installDir,
        int decodePixelWidth = 112)
    {
        var res = await EngineService.FetchAccountAvatarAsync(accountId, installDir);
        if (res is not JsonElement el || !el.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            return (null, false);

        bool cached = el.TryGetProperty("cached", out var cEl) && cEl.GetBoolean();
        string path = el.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? "" : "";
        string resolvedId = el.TryGetProperty("account_id", out var aEl) ? aEl.GetString() ?? accountId : accountId;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return (null, cached);

        try
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            var bmp = DecodeBitmap(path, decodePixelWidth);
            string key = SanitizeId(string.IsNullOrWhiteSpace(resolvedId) ? accountId : resolvedId);
            if (!string.IsNullOrWhiteSpace(key))
            {
                lock (CacheLock)
                {
                    MemoryCache[key] = (stamp, bmp);
                }
            }
            return (bmp, cached);
        }
        catch
        {
            return (null, cached);
        }
    }

    public static void Invalidate(string accountId)
    {
        string safeId = SanitizeId(accountId);
        if (!string.IsNullOrWhiteSpace(safeId))
        {
            lock (CacheLock)
            {
                MemoryCache.Remove(safeId);
            }
        }
    }

    private static BitmapImage DecodeBitmap(string path, int decodePixelWidth)
    {
        byte[] bytes = File.ReadAllBytes(path);
        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = decodePixelWidth;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
