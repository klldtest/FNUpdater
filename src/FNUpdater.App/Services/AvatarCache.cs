using Avalonia.Media.Imaging;

namespace FNUpdater;

internal static class AvatarCache
{
    private static readonly object LockObj = new();
    private static readonly Dictionary<string, (DateTime Stamp, Bitmap Image)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static string CacheDir => Path.Combine(Path.GetTempPath(), "fnupdater_avatars");

    public static Bitmap? LoadCached(string accountId, int decodeWidth = 112)
    {
        string safe = SanitizeId(accountId);
        if (string.IsNullOrEmpty(safe)) return null;
        string path = Path.Combine(CacheDir, $"{safe}.png");
        if (!File.Exists(path)) return null;
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(path); } catch { return null; }
        lock (LockObj)
        {
            if (Cache.TryGetValue(safe, out var hit) && hit.Stamp == stamp)
                return hit.Image;
        }
        try
        {
            var bmp = Decode(path, decodeWidth);
            lock (LockObj) { Cache[safe] = (stamp, bmp); }
            return bmp;
        }
        catch { return null; }
    }

    public static Bitmap Decode(string path, int decodeWidth = 112)
    {
        byte[] bytes = File.ReadAllBytes(path);
        using var ms = new MemoryStream(bytes);
        return Bitmap.DecodeToWidth(ms, decodeWidth);
    }

    private static string SanitizeId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return new string(raw.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-').ToArray());
    }
}
