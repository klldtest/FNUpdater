using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace FNUpdater;

public sealed partial class SettingsWindow : Window
{
    private static readonly string[] Locales = { "en", "ar", "de", "fr", "es", "es-419", "it", "pl", "ru", "zh-CN" };

    public AppSettings ResultSettings { get; private set; }
    public bool Saved { get; private set; }
    private AppUpdate? _update;
    private bool _updating;

    public SettingsWindow() : this(new AppSettings(), null) { }

    public SettingsWindow(AppSettings current, AppUpdate? cachedUpdate = null)
    {
        InitializeComponent();
        ResultSettings = new AppSettings
        {
            install_path = current.install_path,
            workers = current.workers,
            clean_extras = current.clean_extras,
            locale = current.locale,
            launch_exe = current.launch_exe,
            library_enabled = current.library_enabled,
            linux_runner = current.linux_runner,
            linux_prefix = current.linux_prefix,
            linux_proton = current.linux_proton,
        };

        TxtPath.Text = current.install_path;
        TxtWorkers.Text = Math.Clamp(current.workers, 1, 32).ToString();
        CboLocale.ItemsSource = Locales;
        int li = Array.FindIndex(Locales, x => string.Equals(x, current.locale, StringComparison.OrdinalIgnoreCase));
        CboLocale.SelectedIndex = li >= 0 ? li : 0;

        CboExe.SelectedIndex = current.launch_exe switch
        {
            "FortniteBootstrapper.exe" => 1,
            "FortniteLauncher.exe" => 2,
            "FortniteClient-Win64-Shipping_EAC_EOS.exe" => 3,
            _ => 0,
        };
        ChkClean.IsChecked = current.clean_extras;

        TxtAppVersion.Text = $"App updates (v{AppUpdater.CurrentVersion()})";
        if (cachedUpdate != null)
            ApplyUpdate(cachedUpdate);
        else
            _ = CheckUpdateAsync();
        if (OperatingSystem.IsLinux())
        {
            if (Content is Border rootBd)
            {
                rootBd.Margin = new Thickness(0);
                rootBd.BoxShadow = default;
            }
            CardLinux.IsVisible = true;
            string defPrefix = System.IO.Path.Combine(EngineService.GetLocalDir(), "prefix");
            string runnerPath = System.IO.Path.Combine(EngineService.GetLocalDir(), "bin", "umu-run");
            TxtLinuxRunner.Text = string.IsNullOrWhiteSpace(current.linux_runner)
                ? (File.Exists(runnerPath) ? runnerPath : "umu-run")
                : current.linux_runner;
            TxtLinuxPrefix.Text = string.IsNullOrWhiteSpace(current.linux_prefix)
                ? defPrefix
                : current.linux_prefix;
            CboLinuxProton.ItemsSource = new[] { "GE-Proton" };
            CboLinuxProton.SelectedIndex = 0;
            RefreshLinuxReadiness();
        }
        Opened += (_, _) => UiAnim.FadeIn(Content as Visual);
    }

    private static IBrush ResBrush(string key) =>
        (Application.Current?.TryFindResource(key, out var val) == true && val is IBrush b) ? b : Brushes.White;

    private void RefreshLinuxReadiness()
    {
        LinuxChecksPanel.Children.Clear();
        var data = EngineService.LinuxReadiness();
        if (data is not JsonElement root)
        {
            TxtLinuxSummary.Text = "Could not query Linux readiness from fn_engine.";
            return;
        }
        bool ready = root.TryGetProperty("ready", out var rEl) && rEl.GetBoolean();
        TxtLinuxSummary.Text = ready
            ? "All automated EAC Linux v2 checks passed."
            : "One or more EAC Linux v2 requirements need attention.";
        TxtLinuxSummary.Foreground = ResBrush(ready ? "OnlineGreenBrush" : "WarningAmberBrush");

        if (!root.TryGetProperty("checks", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;

        bool missing = false;
        foreach (var c in arr.EnumerateArray())
        {
            string id = c.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            string label = c.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
            string status = c.TryGetProperty("status", out var s) ? s.GetString() ?? "warn" : "warn";
            string detail = c.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "";
            if (id == "runner" && status != "ok") missing = true;
            string brushKey = status switch { "ok" => "OnlineGreenBrush", "fail" => "DangerRedBrush", _ => "WarningAmberBrush" };

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,168,*"), ColumnSpacing = 8 };
            var dot = new Ellipse { Width = 7, Height = 7, Fill = ResBrush(brushKey), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(dot, 0);
            row.Children.Add(dot);

            var lbl = new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeight.Medium, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(lbl, 1);
            row.Children.Add(lbl);

            var det = new TextBlock { Text = detail, FontSize = 11, Foreground = ResBrush("TextMutedBrush"), TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(det, 2);
            row.Children.Add(det);
            LinuxChecksPanel.Children.Add(row);
        }
        BtnInstallRunner.IsVisible = missing;
    }

    private async void BtnInstallRunner_Click(object? sender, RoutedEventArgs e)
    {
        BtnInstallRunner.IsEnabled = false;
        BtnInstallRunner.Content = "Installing...";
        TxtLinuxSummary.Text = "Downloading official umu-launcher (Proton runner) from GitHub...";
        TxtLinuxSummary.Foreground = ResBrush("CtaPrimaryBrush");
        try
        {
            var res = await EngineService.InstallLinuxRunnerAsync();
            if (res is JsonElement el && el.TryGetProperty("ok", out var okEl) && okEl.GetBoolean())
            {
                RefreshLinuxReadiness();
            }
            else
            {
                string err = res is JsonElement errEl && errEl.TryGetProperty("error", out var msgEl)
                    ? msgEl.GetString() ?? "Failed to install umu-launcher."
                    : "Failed to install umu-launcher.";
                await EpicDialog.ShowAsync(this, "Install Runner", err, "OK");
                RefreshLinuxReadiness();
            }
        }
        finally
        {
            BtnInstallRunner.Content = "Install Runner";
            BtnInstallRunner.IsEnabled = true;
        }
    }

    private async void BtnBrowse_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Fortnite installation folder",
            AllowMultiple = false
        });
        if (folders.Count > 0)
            TxtPath.Text = folders[0].Path.LocalPath;
    }

    private int ParseWorkers() =>
        int.TryParse(TxtWorkers.Text?.Trim(), out int v) ? Math.Clamp(v, 1, 32) : 16;

    private void BtnWorkersUp_Click(object? sender, RoutedEventArgs e) =>
        TxtWorkers.Text = Math.Clamp(ParseWorkers() + 1, 1, 32).ToString();

    private void BtnWorkersDown_Click(object? sender, RoutedEventArgs e) =>
        TxtWorkers.Text = Math.Clamp(ParseWorkers() - 1, 1, 32).ToString();

    private void BtnRecheckLinux_Click(object? sender, RoutedEventArgs e) => RefreshLinuxReadiness();

    private void ApplyUpdate(AppUpdate info)
    {
        _update = info;
        if (info.HasUpdate)
        {
            TxtAppUpdateStatus.Text = $"Version v{info.Latest} is available";
            BtnAppUpdate.Content = $"Update to v{info.Latest}";
            BtnAppUpdate.IsVisible = true;
        }
        else
        {
            TxtAppUpdateStatus.Text = "You are up to date";
            BtnAppUpdate.IsVisible = false;
        }
    }

    private async Task CheckUpdateAsync()
    {
        try
        {
            ApplyUpdate(await AppUpdater.CheckAsync());
        }
        catch
        {
            TxtAppUpdateStatus.Text = "Could not check GitHub Releases";
            BtnAppUpdate.IsVisible = false;
        }
    }

    private async void BtnAppUpdate_Click(object? sender, RoutedEventArgs e)
    {
        if (_updating || _update is not { HasUpdate: true } upd) return;
        _updating = true;
        BtnAppUpdate.IsEnabled = false;
        try
        {
            TxtAppUpdateStatus.Text = $"Downloading v{upd.Latest}...";
            BarAppUpdate.Value = 0;
            BarAppUpdate.IsVisible = true;
            var prog = new Progress<(long Done, long Total, double Speed)>(p =>
            {
                double pct = p.Total > 0 ? Math.Clamp(p.Done * 100.0 / p.Total, 0, 100) : 0;
                BarAppUpdate.Value = pct;
                string dlMb = (p.Done / 1048576.0).ToString("0.0");
                string totMb = (p.Total / 1048576.0).ToString("0.0");
                string spd = p.Speed >= 1048576
                    ? $"{p.Speed / 1048576.0:0.0} MB/s"
                    : $"{p.Speed / 1024.0:0} KB/s";
                TxtAppUpdateStatus.Text = $"Downloading v{upd.Latest}: {pct:0}% ({dlMb} / {totMb} MB, {spd})";
            });
            string? msg = await AppUpdater.ApplyAsync(upd, prog);
            if (!string.IsNullOrEmpty(msg))
                TxtAppUpdateStatus.Text = msg;
        }
        catch (Exception ex)
        {
            BarAppUpdate.IsVisible = false;
            TxtAppUpdateStatus.Text = $"Update failed: {ex.Message}";
        }
        finally
        {
            _updating = false;
            BtnAppUpdate.IsEnabled = true;
        }
    }

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
    }

    private void Drag_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void BtnCancel_Click(object? sender, RoutedEventArgs e) => Close();

    private async void BtnSave_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtPath.Text))
        {
            await EpicDialog.ShowAsync(this, "Settings", "Enter a valid installation directory.", "OK");
            return;
        }
        ResultSettings = new AppSettings
        {
            install_path = TxtPath.Text.Trim(),
            workers = ParseWorkers(),
            locale = CboLocale.SelectedItem?.ToString() ?? "en",
            launch_exe = CboExe.SelectedIndex switch
            {
                1 => "FortniteBootstrapper.exe",
                2 => "FortniteLauncher.exe",
                3 => "FortniteClient-Win64-Shipping_EAC_EOS.exe",
                _ => "auto",
            },
            clean_extras = ChkClean.IsChecked == true,
            library_enabled = ResultSettings.library_enabled,
            linux_runner = OperatingSystem.IsLinux() ? (TxtLinuxRunner.Text?.Trim() ?? "") : ResultSettings.linux_runner,
            linux_prefix = OperatingSystem.IsLinux() ? (TxtLinuxPrefix.Text?.Trim() ?? "") : ResultSettings.linux_prefix,
            linux_proton = OperatingSystem.IsLinux() ? "GE-Proton" : ResultSettings.linux_proton,
        };
        Saved = true;
        Close();
    }
}
