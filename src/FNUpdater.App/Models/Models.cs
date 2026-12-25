using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace FNUpdater;

public sealed class AppSettings
{
    public string install_path { get; set; } = @"C:\Epic Games\Fortnite";
    public bool clean_extras { get; set; }
    public int workers { get; set; } = 16;
    public string locale { get; set; } = "en";
    public string launch_exe { get; set; } = "auto";
    public bool library_enabled { get; set; } = false;
}

public sealed record GameIdentity(
    string ProviderId,
    string Namespace,
    string CatalogItemId,
    string AppName)
{
    public static readonly GameIdentity Fortnite = new(
        "epic",
        "fn",
        "4fe75bbc5a674f4f9b356b5c90567da5",
        "Fortnite");
}

public sealed class InstalledGameRecord
{
    public required GameIdentity Identity { get; init; }
    public string InstallDir { get; set; } = "";
    public string BuildVersion { get; set; } = "";
    public string LaunchExe { get; set; } = "";
    public string LaunchCommand { get; set; } = "";
    public List<string> InstallTags { get; set; } = new();
}

public sealed class TagItem : INotifyPropertyChanged
{
    private bool _isChecked;
    public string Tag { get; set; } = "";
    public string Description { get; set; } = "";
    public long Files { get; set; }
    public long Bytes { get; set; }
    public bool Default { get; set; }
    public bool Selected { get; set; }

    public bool IsChecked
    {
        get => _isChecked;
        set { if (_isChecked != value) { _isChecked = value; OnPropertyChanged(); } }
    }

    public string RoleText => Default ? "CORE" : "OPT";
    public string SizeText => Fmt.BytesShort(Bytes);
    public SolidColorBrush RoleBrush => Default
        ? new SolidColorBrush(Color.FromRgb(108, 203, 95))
        : new SolidColorBrush(Color.FromRgb(96, 205, 255));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed class ComponentItem : INotifyPropertyChanged
{
    private bool _isEnabled;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public bool Required { get; set; }
    public bool Default { get; set; }
    public bool Partial { get; set; }
    public long Files { get; set; }
    public long Bytes { get; set; }
    public List<string> Tags { get; set; } = new();
    public List<string> Includes { get; set; } = new();

    public bool IsEnabled
    {
        get => _isEnabled;
        set { if (_isEnabled != value) { _isEnabled = value; OnPropertyChanged(); } }
    }

    public bool IsEditable => !Required;
    public Visibility LockVisibility => Required ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OptionalToggleVisibility => Required ? Visibility.Collapsed : Visibility.Visible;
    public string BadgeText => Required ? "(Required)" : (Partial ? "(Partial)" : "");
    public SolidColorBrush BadgeBrush => Required
        ? new SolidColorBrush(Color.FromRgb(147, 147, 155))
        : new SolidColorBrush(Color.FromRgb(217, 161, 54));
    public string SizeText => Fmt.BytesShort(Bytes);
    public string MetaText => $"{Files} files  •  {Category}  •  {(Tags.Count <= 3 ? string.Join(", ", Tags) : string.Join(", ", Tags.Take(3)) + $" (+{Tags.Count - 3} more)")}";

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed class ManifestFileItem
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public List<string> Tags { get; set; } = new();
    public string Sha1 { get; set; } = "";
    public bool Selected { get; set; }
    public bool OnDisk { get; set; }

    public string SizeText => Fmt.BytesShort(Size);
    public string TagsText => Tags.Count > 0 ? string.Join(", ", Tags) : "untagged";
    public string SelectedText => Selected ? "YES" : "NO";
    public string OnDiskText => OnDisk ? "ON DISK" : "MISSING";
    public SolidColorBrush SelectedBrush => Selected
        ? new SolidColorBrush(Color.FromRgb(108, 203, 95))
        : new SolidColorBrush(Color.FromRgb(150, 150, 158));
    public SolidColorBrush OnDiskBrush => OnDisk
        ? new SolidColorBrush(Color.FromRgb(96, 205, 255))
        : new SolidColorBrush(Color.FromRgb(235, 118, 110));
    public SolidColorBrush RowTextBrush => Selected
        ? new SolidColorBrush(Color.FromRgb(230, 230, 234))
        : new SolidColorBrush(Color.FromRgb(152, 152, 160));
}

internal static class Fmt
{
    public static string Bytes(double n)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        while (Math.Abs(n) >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
        return n.ToString(i == 0 ? "0" : (Math.Abs(n) >= 100 ? "0.0" : "0.00"), CultureInfo.InvariantCulture) + " " + units[i];
    }

    public static string BytesShort(double n)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        while (Math.Abs(n) >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
        return n.ToString(i == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[i];
    }

    public static string Eta(double speed, long total, long done)
    {
        if (speed <= 1 || total <= done) return "--";
        double secs = (total - done) / speed;
        if (secs < 0 || double.IsNaN(secs) || double.IsInfinity(secs)) return "--";
        var t = TimeSpan.FromSeconds(secs);
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes}m";
        if (t.TotalMinutes >= 1) return $"{t.Minutes}m {t.Seconds}s";
        return $"{Math.Max(0, t.Seconds)}s";
    }

    public static string ShortenBuild(string version) =>
        string.IsNullOrEmpty(version) ? "Unknown" : version.Replace("++Fortnite+", "").Replace("-Windows", "");

    public static string ShortenBuildCompact(string version)
    {
        if (string.IsNullOrEmpty(version)) return "Unknown";
        string s = ShortenBuild(version);
        int cl = s.IndexOf("-CL-", StringComparison.OrdinalIgnoreCase);
        if (cl > 0) s = s.Substring(0, cl);
        return s.Replace("Release-", "");
    }

    public static string GetInitials(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        string cleaned = name.Trim().TrimEnd('.');
        if (cleaned.Length == 0) return "?";
        var parts = cleaned.Split(new[] { ' ', '_', '-', '.' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        return cleaned.Length >= 2 ? cleaned.Substring(0, 2).ToUpperInvariant() : cleaned.ToUpperInvariant();
    }

    public static BitmapImage? LoadAsset(string fileName)
    {
        try
        {
            var uri = new Uri($"pack://application:,,,/Assets/{fileName}", UriKind.Absolute);
            var info = Application.GetResourceStream(uri);
            if (info?.Stream == null) return null;
            using var stream = info.Stream;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = stream;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }
}
