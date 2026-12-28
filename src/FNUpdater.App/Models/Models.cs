using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media;
using Avalonia.Styling;

namespace FNUpdater;

public sealed class AppSettings
{
    public string install_path { get; set; } = OperatingSystem.IsWindows()
        ? @"C:\Epic Games\Fortnite"
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Games", "Fortnite");
    public bool clean_extras { get; set; }
    public int workers { get; set; } = 16;
    public string locale { get; set; } = "en";
    public string launch_exe { get; set; } = "auto";
    public bool library_enabled { get; set; } = false;
    public string linux_runner { get; set; } = "";
    public string linux_prefix { get; set; } = "";
    public string linux_proton { get; set; } = "GE-Proton";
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
    public IBrush RoleBrush => Default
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
    public string BadgeText => Required ? "(Required)" : (Partial ? "(Partial)" : "");
    public IBrush BadgeBrush => Required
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
    public IBrush SelectedBrush => Selected
        ? new SolidColorBrush(Color.FromRgb(108, 203, 95))
        : new SolidColorBrush(Color.FromRgb(150, 150, 158));
    public IBrush OnDiskBrush => OnDisk
        ? new SolidColorBrush(Color.FromRgb(96, 205, 255))
        : new SolidColorBrush(Color.FromRgb(235, 118, 110));
    public IBrush RowTextBrush => Selected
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

    public static string ShortBuild(string version)
    {
        if (string.IsNullOrEmpty(version)) return "Unknown";
        string s = ShortenBuild(version);
        int cl = s.IndexOf("-CL-", StringComparison.OrdinalIgnoreCase);
        if (cl > 0) s = s.Substring(0, cl);
        return s.Replace("Release-", "");
    }

    public static string Initials(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        string cleaned = name.Trim().TrimEnd('.');
        if (cleaned.Length == 0) return "?";
        var parts = cleaned.Split(new[] { ' ', '_', '-', '.' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        return cleaned.Length >= 2 ? cleaned.Substring(0, 2).ToUpperInvariant() : cleaned.ToUpperInvariant();
    }
}

internal static class UiAnim
{
    public static void FadeIn(Visual? target, double fromY = 8, int ms = 170)
    {
        if (target == null) return;
        if (target.RenderTransform is not TranslateTransform)
            target.RenderTransform = new TranslateTransform();
        var anim = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(ms),
            Easing = new CubicEaseOut(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 0d),
                        new Setter(TranslateTransform.YProperty, fromY),
                    }
                },
                new KeyFrame
                {
                    Cue = new Cue(1d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, 1d),
                        new Setter(TranslateTransform.YProperty, 0d),
                    }
                }
            }
        };
        _ = anim.RunAsync(target);
    }
}
