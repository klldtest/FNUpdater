using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace FNUpdater;

public sealed record AppUpdate(
    string Current,
    string Latest,
    bool HasUpdate,
    string? DownloadUrl,
    string? AssetName,
    string ReleaseUrl
);

internal static class AppUpdater
{
    private const string ApiUrl = "https://api.github.com/repos/klldtest/FNUpdater/releases/latest";
    private const string ReleasesUrl = "https://github.com/klldtest/FNUpdater/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("FNUpdater/" + CurrentVersion());
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    public static string CurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version!;
        return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    public static async Task<AppUpdate> CheckAsync()
    {
        string current = CurrentVersion();
        using var resp = await Http.GetAsync(ApiUrl);
        resp.EnsureSuccessStatusCode();
        using var stream = await resp.Content.ReadAsStreamAsync();
        using var doc = await JsonDocument.ParseAsync(stream);
        var root = doc.RootElement;

        string tag = root.TryGetProperty("tag_name", out var t) ? (t.GetString() ?? "") : "";
        string latest = tag.TrimStart('v', 'V').Trim();
        string htmlUrl = root.TryGetProperty("html_url", out var h) ? (h.GetString() ?? ReleasesUrl) : ReleasesUrl;

        bool newer = Version.TryParse(current, out var curV)
            && Version.TryParse(latest, out var latV)
            && latV > curV;

        string? dlUrl = null;
        string? asset = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                string name = a.TryGetProperty("name", out var n) ? (n.GetString() ?? "") : "";
                string url = a.TryGetProperty("browser_download_url", out var u) ? (u.GetString() ?? "") : "";
                if (!IsTrustedUrl(url)) continue;

                if (OperatingSystem.IsWindows() && name.EndsWith("-x64.msi", StringComparison.OrdinalIgnoreCase))
                {
                    dlUrl = url;
                    asset = name;
                    break;
                }
                if (OperatingSystem.IsLinux())
                {
                    bool deb = AppContext.BaseDirectory.StartsWith("/opt/fnupdater", StringComparison.Ordinal);
                    if (deb && name.EndsWith("linux-amd64.deb", StringComparison.OrdinalIgnoreCase))
                    {
                        dlUrl = url;
                        asset = name;
                        break;
                    }
                    if (!deb && name.EndsWith("linux-x64.tar.gz", StringComparison.OrdinalIgnoreCase))
                    {
                        dlUrl = url;
                        asset = name;
                        break;
                    }
                }
            }
        }

        return new AppUpdate(
            current,
            string.IsNullOrEmpty(latest) ? current : latest,
            newer,
            dlUrl,
            asset,
            htmlUrl
        );
    }

    public static async Task<string?> ApplyAsync(
        AppUpdate info,
        IProgress<(long Done, long Total, double Speed)>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl) || !IsTrustedUrl(info.DownloadUrl))
        {
            OpenUrl(info.ReleaseUrl);
            return "Opened GitHub Releases page.";
        }

        string fileName = string.IsNullOrWhiteSpace(info.AssetName) ? "fnupdater-update" : info.AssetName;
        string tempPath = Path.Combine(Path.GetTempPath(), fileName);

        await DownloadAsync(info.DownloadUrl, tempPath, info.Current, progress);

        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = tempPath,
                UseShellExecute = true,
            });
            await Task.Delay(300);
            Environment.Exit(0);
            return null;
        }

        if (OperatingSystem.IsLinux())
        {
            if (tempPath.EndsWith(".deb", StringComparison.OrdinalIgnoreCase))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "pkexec",
                    Arguments = $"apt-get install -y \"{tempPath}\"",
                    UseShellExecute = false,
                });
                await Task.Delay(300);
                Environment.Exit(0);
                return null;
            }

            string appDir = AppContext.BaseDirectory.TrimEnd('/');
            string script = $"sleep 1; tar -xzf \"{tempPath}\" -C \"{appDir}\" && chmod +x \"{appDir}/FNUpdater\" && rm -f \"{tempPath}\" && nohup \"{appDir}/FNUpdater\" >/dev/null 2>&1 &";
            Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/bash",
                Arguments = $"-c \"{script.Replace("\"", "\\\"")}\"",
                UseShellExecute = false,
            });
            await Task.Delay(300);
            Environment.Exit(0);
            return null;
        }

        OpenUrl(info.ReleaseUrl);
        return "Opened GitHub Releases page.";
    }

    private static async Task DownloadAsync(
        string url,
        string destPath,
        string appVersion,
        IProgress<(long Done, long Total, double Speed)>? progress)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FNUpdater/" + appVersion);

        long totalBytes = -1;
        bool supportsRanges = false;
        using (var headReq = new HttpRequestMessage(HttpMethod.Head, url))
        using (var headResp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead))
        {
            if (headResp.IsSuccessStatusCode)
            {
                totalBytes = headResp.Content.Headers.ContentLength ?? -1;
                supportsRanges = headResp.Headers.AcceptRanges.Contains("bytes");
            }
        }

        var sw = Stopwatch.StartNew();
        long downloaded = 0;
        long lastReportMs = 0;
        object reportLock = new();

        void Report(long added, bool force = false)
        {
            long cur = Interlocked.Add(ref downloaded, added);
            long now = sw.ElapsedMilliseconds;
            if (!force && now - Volatile.Read(ref lastReportMs) < 100) return;
            lock (reportLock)
            {
                if (!force && now - lastReportMs < 100) return;
                lastReportMs = now;
                double bps = now > 0 ? cur * 1000.0 / now : 0;
                progress?.Report((cur, Math.Max(totalBytes, cur), bps));
            }
        }

        const int threads = 8;
        if (supportsRanges && totalBytes >= 2 * 1024 * 1024)
        {
            using (var pre = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                pre.SetLength(totalBytes);

            long partSize = (totalBytes + threads - 1) / threads;
            var tasks = new Task[threads];
            for (int i = 0; i < threads; i++)
            {
                long start = i * partSize;
                if (start >= totalBytes) { tasks[i] = Task.CompletedTask; continue; }
                long end = Math.Min(totalBytes - 1, start + partSize - 1);

                tasks[i] = Task.Run(async () =>
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, end);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                    resp.EnsureSuccessStatusCode();
                    await using var src = await resp.Content.ReadAsStreamAsync();
                    using var dst = new FileStream(destPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 65536, useAsync: true);
                    dst.Seek(start, SeekOrigin.Begin);
                    byte[] buf = new byte[65536];
                    int read;
                    while ((read = await src.ReadAsync(buf)) > 0)
                    {
                        await dst.WriteAsync(buf.AsMemory(0, read));
                        Report(read);
                    }
                });
            }
            await Task.WhenAll(tasks);
            Report(0, force: true);
            return;
        }

        using var getResp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        getResp.EnsureSuccessStatusCode();
        if (totalBytes <= 0) totalBytes = getResp.Content.Headers.ContentLength ?? -1;
        await using var stream = await getResp.Content.ReadAsStreamAsync();
        await using var file = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        byte[] buffer = new byte[65536];
        int n;
        while ((n = await stream.ReadAsync(buffer)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, n));
            Report(n);
        }
        Report(0, force: true);
    }

    private static bool IsTrustedUrl(string url) =>
        url.StartsWith("https://github.com/klldtest/FNUpdater/", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("https://objects.githubusercontent.com/", StringComparison.OrdinalIgnoreCase);

    private static void OpenUrl(string url)
    {
        try
        {
            if (OperatingSystem.IsLinux())
                Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }
}
