using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

namespace FNUpdater;

public sealed partial class MainWindow : Window
{
    private readonly EngineService _engine = new();
    private AppSettings _settings;
    private readonly StringBuilder _logBuf = new();

    private bool _gotTerminal, _gotCheckResult;
    private bool _hasCheck, _upToDate, _enoughSpace, _canLaunch, _freshInstall;
    private bool _launchAfterCheck;
    private long _needFiles, _needBytes, _existingFiles, _existingBytes;
    private long _selectedFiles, _selectedBytes, _freeBytes, _extrasFiles, _extrasBytes;
    private long _missingFiles, _mismatchFiles, _carriedFiles;
    private long _verifyMatched, _verifyBad, _verifyMissing, _verifyMismatch;
    private string _latestVersion = "", _installedVersion = "", _account = "";

    private LoginWindow? _loginWin;
    private List<string> _activeTags = new();
    private List<TagItem> _allTags = new();
    private readonly ObservableCollection<ComponentItem> _components = new();
    private readonly HashSet<string> _pendingTags = new(StringComparer.Ordinal);
    private bool _compUpdating, _compDirty;

    private List<ManifestFileItem>? _manifestFiles;
    private List<TagItem> _manifestTags = new();
    private readonly List<string> _cboTagValues = new();
    private string _manifestPath = "";
    private bool _suppressFilter;
    private bool _isLoaded;
    private bool _gameRunning;
    private AppUpdate? _appUpdate;
    private DispatcherTimer? _gameWatchTimer;
    private int _launchedPid;
    private DateTime _launchedAtUtc;
    private TrayIcon? _trayIcon;
    private DispatcherTimer? _trayTrimTimer;
    private bool _forceExit;

    private const int SparkSamples = 48;
    private readonly double[] _dlNetSamples = new double[SparkSamples];
    private readonly double[] _dlReadSamples = new double[SparkSamples];
    private readonly double[] _dlWriteSamples = new double[SparkSamples];

    public MainWindow()
    {
        InitializeComponent();
        if (OperatingSystem.IsLinux())
            SystemDecorations = SystemDecorations.BorderOnly;
        _settings = _engine.LoadSettings();
        ComponentsList.ItemsSource = _components;

        _engine.EventReceived += el => Dispatcher.UIThread.Post(() => HandleEvent(el));
        _engine.LogReceived += line => Dispatcher.UIThread.Post(() => AppendLog(line));
        _engine.Exited += (mode, code, stopped) => Dispatcher.UIThread.Post(() => OnEngineExited(mode, code, stopped));

        AppendLog("FNUpdater 1.1.0 ready.");
        Opened += OnOpened;
        Closing += OnWindowClosing;
        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty && WindowState == WindowState.Minimized)
                EngineService.TrimMemory();
        };
    }

    private void InitTrayIcon()
    {
        if (_trayIcon != null) return;
        try
        {
            using var iconStream = AssetLoader.Open(new Uri("avares://FNUpdater/Assets/fnupdater.ico"));
            var menu = new NativeMenu();

            var openItem = new NativeMenuItem("Open FNUpdater");
            openItem.Click += (_, _) => RestoreFromTray();
            menu.Add(openItem);
            menu.Add(new NativeMenuItemSeparator());

            var launchItem = new NativeMenuItem("Launch Fortnite");
            launchItem.Click += (_, _) => { if (!_engine.IsBusy && _canLaunch && _needFiles == 0 && !_gameRunning) BeginLaunch(); };
            menu.Add(launchItem);

            var checkItem = new NativeMenuItem("Check for Updates");
            checkItem.Click += (_, _) => { if (!_engine.IsBusy && !string.IsNullOrWhiteSpace(_account)) BeginCheck(); };
            menu.Add(checkItem);

            var settingsItem = new NativeMenuItem("Settings");
            settingsItem.Click += (_, _) => { RestoreFromTray(); BtnSettings_Click(this, new RoutedEventArgs()); };
            menu.Add(settingsItem);

            menu.Add(new NativeMenuItemSeparator());

            var exitItem = new NativeMenuItem("Exit");
            exitItem.Click += (_, _) => ExitApplication();
            menu.Add(exitItem);

            _trayIcon = new TrayIcon
            {
                Icon = new WindowIcon(iconStream),
                ToolTipText = "FNUpdater",
                IsVisible = true,
                Menu = menu,
            };
            _trayIcon.Clicked += (_, _) => RestoreFromTray();
        }
        catch { }
    }

    private void SetHeroImage(Bitmap? next)
    {
        var prev = HeroImg.Source as Bitmap;
        HeroImg.Source = next;
        if (prev != null && !ReferenceEquals(prev, next))
        {
            try { prev.Dispose(); } catch { }
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (!_forceExit)
        {
            e.Cancel = true;
            Hide();
            if (!_engine.IsBusy)
            {
                SetHeroImage(null);
                _manifestFiles = null;
                GridFiles.ItemsSource = null;
            }
            ScheduleTrim();
            return;
        }
        _trayTrimTimer?.Stop();
        if (_trayIcon != null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _engine.Dispose();
    }

    private void ScheduleTrim()
    {
        _trayTrimTimer?.Stop();
        _trayTrimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _trayTrimTimer.Tick += (_, _) =>
        {
            _trayTrimTimer?.Stop();
            if (IsVisible) return;
            if (!_engine.IsBusy) EngineService.SetEfficiencyMode(true);
            EngineService.TrimMemory();
        };
        _trayTrimTimer.Start();
    }

    private async void RestoreFromTray()
    {
        _trayTrimTimer?.Stop();
        EngineService.SetEfficiencyMode(false);
        if (HeroImg.Source == null)
        {
            var hero = await KeyArt.LoadCachedAsync();
            if (hero != null) SetHeroImage(hero);
        }
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApplication()
    {
        _forceExit = true;
        Close();
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        _ = CheckAppUpdateAsync();
        if (_isLoaded) return;
        _isLoaded = true;
        InitTrayIcon();
        UiAnim.FadeIn(HeroGlassCard, 12, 280);
        var hero = await KeyArt.LoadCachedAsync();
        if (hero != null) SetHeroImage(hero);
        _ = RefreshKeyArtAsync();
        _ = RefreshServerStatusAsync(false);
        if (OperatingSystem.IsLinux())
            _ = EnsureLinuxRunnerAsync();

        if (!_engine.EngineExists)
        {
            await EpicDialog.ShowAsync(this, "Engine Not Found", "Updater engine library (fn_engine) not found next to FNUpdater.", "Close");
            return;
        }
        if (!LoadActiveAccount())
        {
            ApplySignedOutState();
            return;
        }
        BeginCheck();
    }

    private static IBrush ResBrush(string key) =>
        (Application.Current?.TryFindResource(key, out var val) == true && val is IBrush b) ? b : Brushes.White;

    private bool LoadActiveAccount()
    {
        try
        {
            var data = EngineService.ListAccounts();
            if (data is JsonElement root && root.TryGetProperty("accounts", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("active", out var act) && act.GetBoolean())
                    {
                        _account = a.TryGetProperty("display_name", out var dn) ? dn.GetString() ?? "" : "";
                        if (!string.IsNullOrWhiteSpace(_account))
                        {
                            UpdateAvatar();
                            return true;
                        }
                    }
                }
            }
        }
        catch { }
        _account = "";
        return false;
    }

    private void ApplySignedOutState()
    {
        _account = "";
        _hasCheck = _upToDate = _canLaunch = _freshInstall = false;
        HeroProgressBar.Value = 0;
        TxtHeroPercent.Text = "";
        TxtHeroSub.Text = "Sign in to check Fortnite updates and launch.";
        TxtHeroCounts.Text = "";
        SetHeroStatus("SIGN IN", "ToggleBlueBrush", "Sign in with your Epic Games account to get started");
        UpdateAvatar();
        UpdateUiState();
        if (HeroImg.Source == null) _ = RefreshKeyArtAsync();
    }

    private async Task EnsureLinuxRunnerAsync()
    {
        try
        {
            var readiness = EngineService.LinuxReadiness();
            bool missing = false;
            if (readiness is JsonElement root && root.TryGetProperty("checks", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in arr.EnumerateArray())
                {
                    if (JStr(c, "id") == "runner" && JStr(c, "status") != "ok")
                    {
                        missing = true;
                        break;
                    }
                }
            }
            if (!missing) return;
            var res = await EngineService.InstallLinuxRunnerAsync();
            if (res is JsonElement el && JBool(el, "ok"))
            {
                string ver = JStr(el, "version");
                string path = JStr(el, "path");
                Dispatcher.UIThread.Post(() => AppendLog($"Proton runner ready: umu-launcher {ver} ({path})."));
            }
        }
        catch { }
    }

    private async Task RefreshKeyArtAsync()
    {
        var bmp = await KeyArt.SyncHeroAsync(_settings.install_path);
        if (bmp != null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                SetHeroImage(bmp);
                AppendLog("Hero artwork refreshed.");
            });
        }
        _ = KeyArt.PrewarmLoginAsync(_settings.install_path);
    }

    private async Task RefreshServerStatusAsync(bool preferLightswitch)
    {
        try
        {
            var elOpt = await EngineService.GetServerStatusAsync(preferLightswitch);
            if (elOpt is not JsonElement el || !JBool(el, "ok")) return;
            string status = JStr(el, "status").ToUpperInvariant();
            string message = JStr(el, "message");
            bool banned = JBool(el, "banned");
            bool canPlay = JBool(el, "can_play");

            Dispatcher.UIThread.Post(() =>
            {
                if (_engine.IsBusy || _gameRunning) return;
                if (banned)
                {
                    SetHeroStatus("BANNED", "DangerRedBrush", "Account banned from Fortnite");
                    return;
                }
                if (status == "UP" && canPlay && _hasCheck && _canLaunch)
                {
                    SetHeroStatus("ONLINE", "OnlineGreenBrush", string.IsNullOrWhiteSpace(message) ? "All systems operational" : message);
                }
                else if (status == "MAINTENANCE" || status == "DEGRADED")
                {
                    SetHeroStatus(status, "WarningAmberBrush", string.IsNullOrWhiteSpace(message) ? $"Servers {status.ToLowerInvariant()}" : message);
                }
                else if (status == "DOWN")
                {
                    SetHeroStatus("OFFLINE", "DangerRedBrush", string.IsNullOrWhiteSpace(message) ? "Fortnite servers are offline" : message);
                }
            });
        }
        catch { }
    }

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DownloadsDrawer.IsVisible)
        {
            CloseDownloadsDrawer();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F5 && !_engine.IsBusy) { BeginCheck(); e.Handled = true; return; }
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            switch (e.Key)
            {
                case Key.D1: TabHome.IsChecked = true; ShowView(0); e.Handled = true; break;
                case Key.D2: TabComponents.IsChecked = true; ShowView(1); e.Handled = true; break;
                case Key.D3: TabFiles.IsChecked = true; ShowView(2); e.Handled = true; break;
                case Key.D4: TabTags.IsChecked = true; ShowView(3); e.Handled = true; break;
                case Key.D5: TabConsole.IsChecked = true; ShowView(4); e.Handled = true; break;
                case Key.OemComma:
                    if (!_engine.IsBusy) BtnSettings_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
            }
        }
    }

    private void NavTab_Click(object? sender, RoutedEventArgs e)
    {
        if (sender == TabHome) ShowView(0);
        else if (sender == TabComponents) ShowView(1);
        else if (sender == TabFiles) ShowView(2);
        else if (sender == TabTags) ShowView(3);
        else if (sender == TabConsole) ShowView(4);
    }

    private static void PlayDrawerSlide(Visual panel, Visual backdrop, bool open, Action? onDone = null)
    {
        var panelAnim = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(open ? 180 : 130),
            Easing = open ? (Easing)new CubicEaseOut() : new CubicEaseIn(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame
                {
                    Cue = new Cue(0d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, open ? 0d : 1d),
                        new Setter(TranslateTransform.XProperty, open ? -24d : 0d),
                    }
                },
                new KeyFrame
                {
                    Cue = new Cue(1d),
                    Setters =
                    {
                        new Setter(Visual.OpacityProperty, open ? 1d : 0d),
                        new Setter(TranslateTransform.XProperty, open ? 0d : -20d),
                    }
                }
            }
        };
        var backAnim = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(open ? 160 : 130),
            Easing = open ? (Easing)new CubicEaseOut() : new CubicEaseIn(),
            FillMode = FillMode.Forward,
            Children =
            {
                new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(Visual.OpacityProperty, open ? 0d : 1d) } },
                new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(Visual.OpacityProperty, open ? 1d : 0d) } },
            }
        };
        _ = backAnim.RunAsync(backdrop);
        _ = panelAnim.RunAsync(panel).ContinueWith(_ =>
        {
            if (onDone != null) Dispatcher.UIThread.Post(onDone);
        });
    }

    private void ShowView(int idx)
    {
        DownloadsDrawer.IsVisible = false;
        BtnDownloadsDrawer.Classes.Remove("active");
        TxtBreadcrumb.Text = idx switch { 1 => "Packs", 2 => "Files", 3 => "Tags", 4 => "Logs", _ => "" };

        Grid[] views = { ViewHome, ViewComponents, ViewFiles, ViewTags, ViewConsole };
        for (int i = 0; i < views.Length; i++)
            views[i].IsVisible = i == idx;
        UiAnim.FadeIn(views[idx], 8, 170);

        if (idx == 2 && (_manifestFiles == null || _manifestPath != _settings.install_path))
        {
            if (!_engine.IsBusy) BeginList();
            else TxtBrowseCount.Text = "Wait for the current operation to finish, then click Refresh List.";
        }
        else if (idx == 3 && _allTags.Count == 0 && !_engine.IsBusy)
        {
            StartEngine("tags");
        }
    }

    private void BtnDownloadsDrawer_Click(object? sender, RoutedEventArgs e)
    {
        if (DownloadsDrawer.IsVisible) { CloseDownloadsDrawer(); return; }
        SyncDownloadsDrawer();
        DownloadsDrawer.IsVisible = true;
        BtnDownloadsDrawer.Classes.Add("active");
        PlayDrawerSlide(DownloadsDrawerPanel, DownloadsBackdrop, open: true);
    }

    private void HeroActiveCta_PointerPressed(object? sender, PointerPressedEventArgs e) => BtnDownloadsDrawer_Click(sender, new RoutedEventArgs());

    private void CloseDownloadsDrawer()
    {
        if (!DownloadsDrawer.IsVisible) return;
        BtnDownloadsDrawer.Classes.Remove("active");
        PlayDrawerSlide(DownloadsDrawerPanel, DownloadsBackdrop, open: false, onDone: () => DownloadsDrawer.IsVisible = false);
    }

    private void BtnDownloadsClose_Click(object? sender, RoutedEventArgs e) => CloseDownloadsDrawer();
    private void DownloadsBackdrop_PointerPressed(object? sender, PointerPressedEventArgs e) => CloseDownloadsDrawer();

    private void BtnDlStop_Click(object? sender, RoutedEventArgs e)
    {
        if (_engine.IsBusy && (_engine.Mode == "update" || _engine.Mode == "uninstall"))
            _engine.CancelCurrent();
    }

    private static void PushSample(double[] buf, double val)
    {
        Array.Copy(buf, 1, buf, 0, buf.Length - 1);
        buf[^1] = Math.Max(0, val);
    }

    private static void RenderSparkline(Polyline line, Polygon fill, double[] samples, double width, double height)
    {
        double max = 1.0;
        for (int i = 0; i < samples.Length; i++)
            if (samples[i] > max) max = samples[i];
        max *= 1.15;

        var linePts = new List<Point>(samples.Length);
        var fillPts = new List<Point>(samples.Length + 2) { new Point(0, height) };
        double step = width / Math.Max(1, samples.Length - 1);
        for (int i = 0; i < samples.Length; i++)
        {
            double x = i * step;
            double y = height - 1.0 - (samples[i] / max) * (height - 4.0);
            var pt = new Point(x, y);
            linePts.Add(pt);
            fillPts.Add(pt);
        }
        fillPts.Add(new Point(width, height));
        line.Points = linePts;
        fill.Points = fillPts;
    }

    private void ResetTelemetry()
    {
        Array.Clear(_dlNetSamples);
        Array.Clear(_dlReadSamples);
        Array.Clear(_dlWriteSamples);
        RenderSparkline(LineDlNet, PolyDlNetFill, _dlNetSamples, 312, 44);
        RenderSparkline(LineDlRead, PolyDlReadFill, _dlReadSamples, 312, 42);
        RenderSparkline(LineDlWrite, PolyDlWriteFill, _dlWriteSamples, 312, 42);
        TxtDlBytes.Text = "0.00 B of 0.00 B";
        TxtDlNetSpeed.Text = "0.00 B/s";
        TxtDlReadSpeed.Text = "0.00 B/s";
        TxtDlWriteSpeed.Text = "0.00 B/s";
        TxtDlOps.Text = "";
        DlOpsBar.Value = 0;
    }

    private void UpdateTelemetry(string phase, double pct, long done, long total, double speed, long fd, long ft)
    {
        bool isVerify = phase.Contains("verify", StringComparison.OrdinalIgnoreCase)
            || phase.Contains("scan", StringComparison.OrdinalIgnoreCase);
        double netSpd = isVerify ? 0 : speed;
        double readSpd = isVerify ? speed : 0;
        double writeSpd = isVerify ? 0 : speed;

        PushSample(_dlNetSamples, netSpd);
        PushSample(_dlReadSamples, readSpd);
        PushSample(_dlWriteSamples, writeSpd);

        RenderSparkline(LineDlNet, PolyDlNetFill, _dlNetSamples, 312, 44);
        RenderSparkline(LineDlRead, PolyDlReadFill, _dlReadSamples, 312, 42);
        RenderSparkline(LineDlWrite, PolyDlWriteFill, _dlWriteSamples, 312, 42);

        TxtDlBytes.Text = total > 0
            ? $"{Fmt.BytesShort(done)} of {Fmt.BytesShort(total)}"
            : (done > 0 ? Fmt.BytesShort(done) : "0.00 B of 0.00 B");
        TxtDlNetSpeed.Text = netSpd > 0 ? $"{Fmt.BytesShort(netSpd)}/s" : "0.00 B/s";
        TxtDlReadSpeed.Text = readSpd > 0 ? $"{Fmt.BytesShort(readSpd)}/s" : "0.00 B/s";
        TxtDlWriteSpeed.Text = writeSpd > 0 ? $"{Fmt.BytesShort(writeSpd)}/s" : "0.00 B/s";

        double opsPct = ft > 0 ? Math.Clamp((double)fd / ft * 100.0, 0, 100) : Math.Clamp(pct, 0, 100);
        DlOpsBar.Value = opsPct;
        TxtDlOps.Text = ft > 0 ? $"{fd} / {ft}" : $"{opsPct:0}%";
        SyncDownloadsDrawer(pct);
    }

    private void SyncDownloadsDrawer(double? pct = null)
    {
        bool active = _engine.IsBusy && (_engine.Mode is "update" or "uninstall" or "download-file" or "check" or "launch");
        DownloadsActiveDot.IsVisible = active;

        if (active)
        {
            double p = pct ?? HeroProgressBar.Value;
            DlProgressBar.Value = p;
            string verb = _engine.Mode switch
            {
                "uninstall" => "UNINSTALLING",
                "check" => "CHECKING",
                "download-file" => "DOWNLOADING",
                "launch" => "DOWNLOADING",
                _ => _freshInstall ? "INSTALLING" : "UPDATING",
            };
            TxtDlHeader.Text = _engine.Mode == "check" ? "Checking" : (_engine.Mode == "launch" ? "GE-Proton" : "Updating");
            TxtDlCount.Text = "01";
            TxtDlBanner.Text = $"{verb} {p:0}%";
            TxtDlBanner.Foreground = p >= 12 ? ResBrush("CtaInkBrush") : Brushes.White;
            BtnDlStop.Foreground = p >= 90 ? ResBrush("CtaInkBrush") : new SolidColorBrush(Color.FromRgb(212, 214, 222));
            TxtDownloadsBtnSub.Text = $"{p:0}%";
            BtnDlStop.IsVisible = _engine.Mode is "update" or "uninstall";
        }
        else
        {
            DlProgressBar.Value = 0;
            TxtDlHeader.Text = "Downloads";
            TxtDlCount.Text = "00";
            TxtDownloadsBtnSub.Text = "";
            TxtDlBanner.Text = _upToDate ? "UP TO DATE" : (_needFiles > 0 ? "UPDATE AVAILABLE" : "NO ACTIVE DOWNLOADS");
            TxtDlBanner.Foreground = new SolidColorBrush(Color.FromRgb(154, 154, 154));
            BtnDlStop.IsVisible = false;
            ResetTelemetry();
        }
    }

    private void GoComponents_Click(object? sender, RoutedEventArgs e) { TabComponents.IsChecked = true; ShowView(1); }
    private void GoFiles_Click(object? sender, RoutedEventArgs e) { TabFiles.IsChecked = true; ShowView(2); }

    private async void BtnAvatar_Click(object? sender, RoutedEventArgs e)
    {
        var dlg = new AccountSwitcherWindow(_settings.install_path);
        await dlg.ShowDialog(this);
        if (dlg.ResultAction == AccountSwitcherAction.Switched)
        {
            _account = dlg.SelectedDisplayName;
            UpdateAvatar();
            AppendLog("Switched account to: " + _account);
            if (!_engine.IsBusy) BeginCheck();
        }
        else if (dlg.ResultAction == AccountSwitcherAction.AddAccount)
        {
            await BeginLoginAsync();
        }
        else if (dlg.RemovedActive)
        {
            if (!LoadActiveAccount()) ApplySignedOutState();
            else if (!_engine.IsBusy) BeginCheck();
        }
    }

    private void BtnPrimaryGear_Click(object? sender, RoutedEventArgs e)
    {
        GearLaunch.IsEnabled = !_engine.IsBusy && _canLaunch && _needFiles == 0;
        GearVerify.IsEnabled = !_engine.IsBusy && _hasCheck && !_upToDate && _enoughSpace && !_freshInstall;
        GearVerify.Header = _existingFiles > 0 ? $"Verify ({_existingFiles})" : "Verify";
        GearCheck.IsEnabled = !_engine.IsBusy;
        GearClean.IsEnabled = !_engine.IsBusy && _hasCheck && _extrasFiles > 0;
        GearClean.Header = _extrasFiles > 0 ? $"Clean extras ({_extrasFiles} • {Fmt.BytesShort(_extrasBytes)})" : "Clean extras";
        string installPath = _settings.install_path?.Trim() ?? "";
        GearUninstall.IsEnabled = !_engine.IsBusy && !_gameRunning && installPath.Length > 0 && Directory.Exists(installPath);
        LaunchGearMenu.Open(BtnPrimaryGear);
    }

    private async void BtnPrimary_Click(object? sender, RoutedEventArgs e)
    {
        if (_engine.IsBusy && (_engine.Mode == "update" || _engine.Mode == "uninstall")) { _engine.CancelCurrent(); return; }
        if (_engine.IsBusy) return;
        if (string.IsNullOrWhiteSpace(_account) && !_hasCheck) { await BeginLoginAsync(); return; }
        if (!_hasCheck) { BeginCheck(); return; }
        if (_canLaunch && _needFiles == 0) { BeginLaunch(); return; }
        if (_upToDate) { BeginCheck(); return; }
        await BeginUpdateAsync();
    }

    private void BtnCheck_Click(object? sender, RoutedEventArgs e) => BeginCheck();
    private void MenuLaunch_Click(object? sender, RoutedEventArgs e) => BeginLaunch();
    private async void MenuVerifyUpdate_Click(object? sender, RoutedEventArgs e) => await BeginUpdateAsync();
    private async void MenuClean_Click(object? sender, RoutedEventArgs e) => await BeginCleanAsync();
    private async void MenuUninstall_Click(object? sender, RoutedEventArgs e) => await BeginUninstallAsync();
    private void BtnReloadList_Click(object? sender, RoutedEventArgs e) => BeginList();

    private async void BtnSettings_Click(object? sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow(_settings, _appUpdate);
        await dlg.ShowDialog(this);
        if (dlg.Saved)
        {
            bool pathChanged = !string.Equals(_settings.install_path, dlg.ResultSettings.install_path, StringComparison.OrdinalIgnoreCase);
            _settings = dlg.ResultSettings;
            _engine.SaveSettings(_settings);
            if (pathChanged)
            {
                _hasCheck = false;
                _manifestFiles = null;
                _manifestPath = "";
                if (!_engine.IsBusy) BeginCheck();
            }
            UpdateUiState();
        }
    }

    private static void OpenFolder(string path)
    {
        try
        {
            if (OperatingSystem.IsLinux())
                Process.Start(new ProcessStartInfo("xdg-open", path) { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    private async void MenuOpenInstall_Click(object? sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(_settings.install_path))
        {
            await EpicDialog.ShowAsync(this, "Install Folder", "Install folder does not exist yet:\n" + _settings.install_path, "OK");
            return;
        }
        OpenFolder(_settings.install_path);
    }

    private void MenuOpenConfig_Click(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_engine.LocalDir);
        OpenFolder(_engine.LocalDir);
    }

    private async void BtnCopyLog_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TxtLog.Text)) return;
        var clip = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clip != null)
        {
            await clip.SetTextAsync(TxtLog.Text);
            BtnCopyLog.Content = "Copied ✓";
            await Task.Delay(1600);
            BtnCopyLog.Content = "Copy Log";
        }
    }

    private void BtnClearLog_Click(object? sender, RoutedEventArgs e) { _logBuf.Clear(); TxtLog.Text = ""; }

    private void StartEngine(string mode, params string[] args)
    {
        if (_engine.IsBusy) return;
        _gotTerminal = false;
        _gotCheckResult = false;
        if (mode is "check" or "update" or "list" or "clean" or "uninstall" or "download-file" or "launch")
            _engine.SaveSettings(_settings);
        if (!_engine.Start(mode, args))
            _ = EpicDialog.ShowAsync(this, "Engine Error", "Failed to start native engine.", "OK");
        UpdateUiState();
        if (HeroImg.Source == null) _ = RefreshKeyArtAsync();
    }

    private void BeginCheck(bool forLaunch = false)
    {
        if (_engine.IsBusy) return;
        _launchAfterCheck = forLaunch;
        _hasCheck = _upToDate = _canLaunch = _freshInstall = false;
        HeroProgressBar.Value = 0;
        HeroProgressBar.Foreground = ResBrush("ToggleBlueBrush");
        TxtHeroPercent.Text = "0%";
        TxtHeroCounts.Text = "";
        if (forLaunch)
        {
            AppendLog("Verifying game files before launch...");
            SetHeroStatus("VERIFYING", "ToggleBlueBrush", "Checking game files before launch...");
        }
        else
        {
            SetHeroStatus("CHECKING", "TextMutedBrush", "Contacting Epic Games...");
        }
        StartEngine("check", "--path", _settings.install_path);
        if (!_engine.IsBusy) _launchAfterCheck = false;
    }

    private async Task BeginUpdateAsync(bool skipConfirm = false)
    {
        if (_engine.IsBusy || !_hasCheck) return;
        if (!_enoughSpace)
        {
            await EpicDialog.ShowAsync(this, "Insufficient Disk Space",
                $"Insufficient disk space.\nRequired: {Fmt.Bytes(_needBytes)}\nAvailable: {Fmt.Bytes(_freeBytes)}", "OK");
            return;
        }
        if (!skipConfirm)
        {
            string verifyLine = _existingFiles > 0 ? $"\nExisting files to SHA1-verify first: {_existingFiles} ({Fmt.Bytes(_existingBytes)})" : "";
            string cleanLine = _extrasFiles > 0 && _settings.clean_extras ? $"\nUnselected extras removed afterward: {_extrasFiles} ({Fmt.Bytes(_extrasBytes)})" : "";
            string msg = _freshInstall
                ? $"Download and install {_needFiles} files ({Fmt.Bytes(_needBytes)}) to:\n{_settings.install_path}{cleanLine}\n\nAvailable space: {Fmt.Bytes(_freeBytes)}\n\nContinue?"
                : _needFiles > 0
                    ? $"Download {_needFiles} files ({Fmt.Bytes(_needBytes)}) to:\n{_settings.install_path}{verifyLine}{cleanLine}\n\nAvailable space: {Fmt.Bytes(_freeBytes)}\n\nContinue?"
                    : $"Verify SHA1 of {_existingFiles} existing files ({Fmt.Bytes(_existingBytes)}) in:\n{_settings.install_path}{cleanLine}\n\nContinue?";
            bool ok = await EpicDialog.ShowAsync(this, _freshInstall ? "Confirm Install" : "Confirm Update", msg,
                _freshInstall ? "Install" : "Update", "Cancel");
            if (!ok) return;
        }

        _verifyMatched = _verifyBad = _verifyMissing = _verifyMismatch = 0;
        HeroProgressBar.Value = 0;
        HeroProgressBar.Foreground = ResBrush("CtaPrimaryBrush");
        TxtHeroPercent.Text = "0%";
        TxtHeroDetail.Text = "Preparing...";
        TxtHeroCounts.Text = "";
        if (_settings.clean_extras)
            StartEngine("update", "--path", _settings.install_path, "--workers", _settings.workers.ToString(), "--clean-extras");
        else
            StartEngine("update", "--path", _settings.install_path, "--workers", _settings.workers.ToString());
    }

    private async Task BeginCleanAsync()
    {
        if (_engine.IsBusy || !_hasCheck || _extrasFiles <= 0) return;
        string msg = $"Delete {_extrasFiles} unselected optional files ({Fmt.Bytes(_extrasBytes)}) from:\n{_settings.install_path}\n\n.egstore, .fnupdater, and unknown files are strictly protected.\n\nProceed?";
        if (!await EpicDialog.ShowAsync(this, "Clean Extras", msg, "Delete Extras", "Cancel", danger: true)) return;
        StartEngine("clean", "--path", _settings.install_path, "--apply");
    }

    private async Task BeginUninstallAsync()
    {
        if (_engine.IsBusy) return;
        string path = _settings.install_path?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            await EpicDialog.ShowAsync(this, "Uninstall Fortnite", $"The install folder does not exist:\n{path}", "OK");
            return;
        }
        bool looksValid = Directory.Exists(System.IO.Path.Combine(path, "FortniteGame")) ||
                          Directory.Exists(System.IO.Path.Combine(path, ".egstore")) ||
                          Directory.Exists(System.IO.Path.Combine(path, ".fnupdater"));
        if (!looksValid)
        {
            await EpicDialog.ShowAsync(this, "Uninstall Fortnite", $"This folder does not look like a Fortnite installation:\n{path}", "OK");
            return;
        }
        string sizePart = _hasCheck && _selectedBytes > 0 ? $"{Fmt.BytesShort(_selectedBytes)} of installed files" : "the installed game files";
        string confirmMsg = $"This permanently deletes {sizePart} from your device. You'll need to download and reinstall Fortnite to play again.\n\nEverything inside the Fortnite install folder is removed. Your Epic account, sign-in, and FNUpdater settings are kept.";
        if (!await EpicDialog.ShowAsync(this, "Uninstall Fortnite?", confirmMsg, "Uninstall", "Cancel", danger: true)) return;
        SetHeroStatus("UNINSTALLING", "DangerRedBrush", "Validating installation folder...");
        StartEngine("uninstall", "--path", path);
    }

    private void BeginList()
    {
        if (_engine.IsBusy) return;
        _manifestFiles = null; _manifestPath = "";
        GridFiles.ItemsSource = null;
        TxtBrowseCount.Text = "Loading Live manifest file list from Epic...";
        StartEngine("list", "--path", _settings.install_path);
    }

    private void BeginLaunch()
    {
        if (_engine.IsBusy) return;
        if (IsFortniteRunning(_launchedPid))
        {
            MarkGameRunning();
            return;
        }
        BeginCheck(forLaunch: true);
    }

    private void RunLaunch()
    {
        if (_engine.IsBusy) return;
        if (IsFortniteRunning(_launchedPid))
        {
            MarkGameRunning();
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            var blocked = LinuxBlockers();
            if (blocked.Count > 0)
            {
                string list = string.Join("\n", blocked.Select(b => "• " + b));
                _ = EpicDialog.ShowAsync(
                    this,
                    "Unsupported Linux System",
                    $"Fortnite (EAC Linux v2) cannot run on this Linux system.\n\nRequirements not met:\n{list}",
                    "OK");
                return;
            }
        }
        SetHeroStatus("AUTH", "ToggleBlueBrush", "Verifying account & requesting exchange code...");
        StartEngine("launch", "--path", _settings.install_path, "--locale", _settings.locale, "--exe", _settings.launch_exe);
        if (OperatingSystem.IsLinux() && !DownloadsDrawer.IsVisible)
            BtnDownloadsDrawer_Click(this, new RoutedEventArgs());
    }

    private static List<string> LinuxBlockers()
    {
        var blockers = new List<string>();
        var data = EngineService.LinuxReadiness();
        if (data is not JsonElement root ||
            !root.TryGetProperty("checks", out var checks) ||
            checks.ValueKind != JsonValueKind.Array)
            return blockers;

        foreach (var c in checks.EnumerateArray())
        {
            string id = JStr(c, "id");
            string status = JStr(c, "status");
            if (id is "runner" or "signed_kernel" or "measured_boot") continue;
            if (status == "ok") continue;
            string label = JStr(c, "label");
            if (string.IsNullOrEmpty(label)) label = id;
            string detail = JStr(c, "detail");
            blockers.Add(string.IsNullOrEmpty(detail) ? label : $"{label}: {detail}");
        }
        return blockers;
    }

    private async Task BeginLoginAsync()
    {
        if (_engine.IsBusy) return;
        var dlg = new LoginWindow(
            retryAction: () => { if (!_engine.IsBusy) StartEngine("login-device"); },
            cancelAction: () => { if (_engine.IsBusy && _engine.Mode == "login-device") _engine.CancelCurrent(); },
            installDir: _settings.install_path);
        _loginWin = dlg;
        StartEngine("login-device");
        try { await dlg.ShowDialog(this); }
        finally { _loginWin = null; }
    }

    private async void OnEngineExited(string mode, int exitCode, bool stopped)
    {
        if (!_gotTerminal)
        {
            if (mode == "update" && (stopped || exitCode == 3))
            {
                AppendLog(_freshInstall ? "Install paused." : "Update paused.");
                SetHeroStatus("PAUSED", "WarningAmberBrush", _freshInstall ? "Progress saved. Click INSTALL" : "Progress saved. Click UPDATE");
            }
            else if (mode != "login-device")
            {
                AppendLog($"Engine exited without a result (exit code {exitCode}).");
                if (mode == "check") { SetHeroStatus("OFFLINE", "DangerRedBrush", "Check failed (see Logs)"); _hasCheck = false; }
            }
        }

        bool launchAfterCheck = mode == "check" && _launchAfterCheck;
        if (launchAfterCheck) _launchAfterCheck = false;

        UpdateUiState();

        if ((mode is "set-tags" or "clean" or "uninstall" or "login" or "login-device") && _gotTerminal)
        {
            _manifestFiles = null; _manifestPath = "";
            BeginCheck();
        }
        else if (mode == "check" && !_gotCheckResult) { _hasCheck = false; UpdateUiState(); }

        if (launchAfterCheck && _gotCheckResult && _hasCheck)
        {
            if (_canLaunch && _needFiles == 0 && _existingFiles == 0)
            {
                RunLaunch();
                return;
            }
            if (_needFiles > 0 && await EpicDialog.ShowAsync(this, "Missing or Outdated Files",
                $"Found {_needFiles} missing/outdated file(s) ({Fmt.Bytes(_needBytes)}).\n\nRepair and download them now?", "Repair", "Cancel"))
            {
                await BeginUpdateAsync(skipConfirm: true);
                return;
            }
        }

        if (mode is "check" or "update" or "list" or "clean" or "uninstall" or "tags" or "download-file")
            EngineService.TrimMemory();
        if (mode == "check" && _gotCheckResult)
            _ = RefreshServerStatusAsync(true);
    }

    private void HandleEvent(JsonElement e)
    {
        string type = JStr(e, "type");
        string mode = _engine.Mode;
        switch (type)
        {
            case "phase":
                string pm = JStr(e, "message");
                if (mode == "list") TxtBrowseCount.Text = pm;
                else if (mode == "login-device") _loginWin?.SetPhase(pm);
                else TxtHeroDetail.Text = pm;
                break;
            case "log":
                AppendLog(JStr(e, "message"));
                break;
            case "result":
                _gotCheckResult = _gotTerminal = true;
                ApplyCheckResult(e);
                break;
            case "tags":
                _gotTerminal = true;
                LoadTagsAndComponents(e, "tags");
                break;
            case "tags_saved":
                _gotTerminal = true;
                break;
            case "device_code_ready":
                _loginWin?.SetDeviceCodeReady(JStr(e, "url"));
                break;
            case "login_done":
                _gotTerminal = true;
                _account = JStr(e, "account");
                UpdateAvatar();
                AppendLog("Signed in as: " + _account);
                _loginWin?.CompleteSuccess(_account);
                if (HeroImg.Source == null) _ = RefreshKeyArtAsync();
                break;
            case "launch_done":
                _gotTerminal = true;
                string exe = JStr(e, "exe_name");
                long pid = JLong(e, "pid");
                bool dry = JBool(e, "dry_run");
                SetHeroStatus(dry ? "ONLINE" : "RUNNING", "OnlineGreenBrush", dry ? $"Dry-run OK ({exe})" : $"Launched {exe} (PID {pid})");
                if (!dry)
                {
                    _gameRunning = true;
                    StartGameWatch((int)pid);
                    UpdateUiState();
                }
                break;
            case "manifest":
                _gotTerminal = true;
                ApplyManifest(e);
                break;
            case "clean_done":
                _gotTerminal = true;
                _extrasFiles = 0; _extrasBytes = 0;
                _ = EpicDialog.ShowAsync(this, "Cleanup Complete", $"Removed {JLong(e, "removed_files")} optional files ({Fmt.Bytes(JLong(e, "removed_bytes"))}).", "Done");
                break;
            case "uninstall_done":
                _gotTerminal = true;
                _hasCheck = _upToDate = _canLaunch = _freshInstall = false;
                TxtHeroSub.Text = "Not installed on this PC";
                SetHeroStatus("NOT INSTALLED", "DangerRedBrush", "Fortnite was uninstalled");
                UpdateUiState();
                break;
            case "verify":
                _verifyMatched = JLong(e, "matched"); _verifyBad = JLong(e, "bad");
                _verifyMissing = JLong(e, "missing"); _verifyMismatch = JLong(e, "mismatch");
                UpdateVerifyStats();
                break;
            case "progress":
                ApplyProgress(e, mode);
                break;
            case "file_done":
                if (mode != "download-file")
                    AppendLog($"✓ [{JLong(e, "index")}/{JLong(e, "total")}] {JStr(e, "file")}");
                break;
            case "done":
                _gotTerminal = true;
                ApplyUpdateDone(e);
                break;
            case "error":
                _gotTerminal = true;
                string err = JStr(e, "message");
                AppendLog("✗ Error: " + err);
                if (mode == "login-device" && _loginWin != null) { _loginWin.SetError(err); break; }
                SetHeroStatus("ERROR", "DangerRedBrush", "Operation failed (see Logs)");
                _ = EpicDialog.ShowAsync(this, "Error", err, "OK");
                break;
            case "cancelled":
                _gotTerminal = true;
                AppendLog(JStr(e, "message"));
                break;
        }
    }

    private void ApplyCheckResult(JsonElement e)
    {
        if (!JBool(e, "ok")) { SetHeroStatus("OFFLINE", "DangerRedBrush", "Check failed"); return; }
        _hasCheck = true;
        _upToDate = JBool(e, "up_to_date");
        _enoughSpace = JBool(e, "enough_space");
        _canLaunch = JBool(e, "can_launch");
        _needFiles = JLong(e, "need_files"); _needBytes = JLong(e, "need_bytes");
        _existingFiles = JLong(e, "existing_files"); _existingBytes = JLong(e, "existing_bytes");
        _selectedFiles = JLong(e, "selected_files"); _selectedBytes = JLong(e, "selected_bytes");
        _freeBytes = JLong(e, "free_bytes");
        _extrasFiles = JLong(e, "extras_files"); _extrasBytes = JLong(e, "extras_bytes");
        _carriedFiles = JLong(e, "carried_files");
        _missingFiles = JLong(e, "missing_files"); _mismatchFiles = JLong(e, "mismatch_files");
        _freshInstall = _needFiles > 0 && _existingFiles == 0 && _carriedFiles == 0;
        _latestVersion = JStr(e, "version"); _installedVersion = JStr(e, "installed_version");
        _account = JStr(e, "account");

        LoadTagsAndComponents(e, "available_tags");
        string sc = Fmt.ShortBuild(_latestVersion);
        TxtHeroSub.Text = _freshInstall
            ? $"Not installed  •  {Fmt.BytesShort(_needBytes)} download"
            : string.IsNullOrEmpty(_installedVersion)
                ? $"Build {sc}  •  {_selectedFiles} files"
                : _needFiles > 0
                    ? $"Update available  •  {Fmt.BytesShort(_needBytes)} ({_needFiles} files)"
                    : $"Build {sc}  •  {_selectedFiles} files";
        UpdateAvatar();

        StatMatched.Text = _carriedFiles.ToString();
        StatBad.Text = "0";
        StatMissing.Text = (_missingFiles + _mismatchFiles).ToString();
        StatExtras.Text = _extrasFiles.ToString();
        StatBad.Foreground = ResBrush("TextPrimaryBrush");
        StatMissing.Foreground = ResBrush((_missingFiles + _mismatchFiles) > 0 ? "WarningAmberBrush" : "TextPrimaryBrush");

        if (_upToDate)
            SetHeroStatus("ONLINE", "OnlineGreenBrush", "All selected files are up to date");
        else if (!_enoughSpace)
            SetHeroStatus("LOW SPACE", "DangerRedBrush", $"Need {Fmt.BytesShort(_needBytes)}, free {Fmt.BytesShort(_freeBytes)}");
        else if (_needFiles > 0)
            SetHeroStatus(_freshInstall ? "INSTALL" : "UPDATE", "WarningAmberBrush", $"Download {_needFiles} files ({Fmt.BytesShort(_needBytes)})");
        else if (_existingFiles > 0)
            SetHeroStatus(_canLaunch ? "ONLINE" : "VERIFY", _canLaunch ? "OnlineGreenBrush" : "ToggleBlueBrush", "Ready");
        else
            SetHeroStatus("READY", "OnlineGreenBrush", "Ready to launch");

        UpdateUiState();
        if (HeroImg.Source == null) _ = RefreshKeyArtAsync();
    }

    private void ApplyUpdateDone(JsonElement e)
    {
        string ver = JStr(e, "version");
        _freshInstall = false;
        _installedVersion = ver; _upToDate = _hasCheck = _canLaunch = true;
        _needFiles = _needBytes = _existingFiles = _existingBytes = 0;
        SetHeroStatus("ONLINE", "OnlineGreenBrush", $"Up to date ({JDouble(e, "seconds"):0.0}s)");
        TxtHeroSub.Text = $"Build {Fmt.ShortBuild(ver)}  •  {_selectedFiles} files";
        _manifestFiles = null; _manifestPath = "";
        UpdateUiState();
        if (HeroImg.Source == null) _ = RefreshKeyArtAsync();
    }

    private void ApplyProgress(JsonElement e, string mode)
    {
        double pct = JDouble(e, "percent");
        long done = JLong(e, "done"), total = JLong(e, "total");
        double speed = JDouble(e, "speed");
        long fd = JLong(e, "files_done"), ft = JLong(e, "files_total");
        string phase = JStr(e, "phase");
        string eta = Fmt.Eta(speed, total, done);

        UpdateTelemetry(phase, pct, done, total, speed, fd, ft);
        HeroProgressBar.Value = pct;
        HeroCtaBar.Value = pct;
        TxtHeroPercent.Text = $"{pct:0.0}%";

        if (mode == "uninstall")
        {
            HeroCtaBar.Foreground = ResBrush("DangerRedBrush");
            TxtHeroCtaProgress.Text = $"UNINSTALLING {pct:0}%";
            TxtHeroCtaProgress.Foreground = Brushes.White;
            TxtHeroSub.Text = $"{Fmt.BytesShort(done)} / {Fmt.BytesShort(total)}";
            return;
        }
        if (phase == "verify")
        {
            HeroCtaBar.Foreground = ResBrush("ToggleBlueBrush");
            TxtHeroCtaProgress.Text = $"VERIFYING {pct:0}%";
            TxtHeroCtaProgress.Foreground = pct >= 55 ? ResBrush("CtaInkBrush") : Brushes.White;
            _verifyMatched = JLong(e, "matched"); _verifyBad = JLong(e, "bad");
            SetHeroStatus("VERIFYING", "ToggleBlueBrush", $"{fd} / {ft} files");
            TxtHeroSub.Text = $"Verifying {fd} / {ft} files";
            UpdateVerifyStats();
        }
        else
        {
            HeroCtaBar.Foreground = ResBrush("CtaPrimaryBrush");
            string verb = mode == "launch" ? "DOWNLOADING" : (_freshInstall ? "INSTALLING" : "UPDATING");
            TxtHeroCtaProgress.Text = $"{verb} {pct:0}%";
            TxtHeroCtaProgress.Foreground = pct >= 55 ? ResBrush("CtaInkBrush") : Brushes.White;
            string etaPart = !string.IsNullOrEmpty(eta) && eta != "--" ? $"  •  {eta} left" : "";
            string sizeText = total > 0 ? $"{Fmt.BytesShort(done)} / {Fmt.BytesShort(total)}" : Fmt.BytesShort(done);
            SetHeroStatus(verb, "CtaPrimaryBrush", mode == "launch" ? $"GE-Proton  {sizeText}" : sizeText);
            TxtHeroSub.Text = $"{sizeText}  •  {Fmt.BytesShort(speed)}/s{etaPart}";
        }
    }

    private void UpdateVerifyStats()
    {
        StatMatched.Text = _verifyMatched.ToString();
        StatBad.Text = _verifyBad.ToString();
        StatBad.Foreground = ResBrush(_verifyBad > 0 ? "DangerRedBrush" : "TextPrimaryBrush");
        StatMissing.Text = (_verifyMissing + _verifyMismatch).ToString();
        StatMissing.Foreground = ResBrush((_verifyMissing + _verifyMismatch) > 0 ? "WarningAmberBrush" : "TextPrimaryBrush");
        StatExtras.Text = _extrasFiles.ToString();
    }

    private void LoadTagsAndComponents(JsonElement e, string tagArrayKey)
    {
        _allTags = ParseTags(e, tagArrayKey);
        if (e.TryGetProperty("tags", out var sa) && sa.ValueKind == JsonValueKind.Array)
            _activeTags = sa.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();
        else if (e.TryGetProperty("selected", out var sb) && sb.ValueKind == JsonValueKind.Array)
            _activeTags = sb.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList();

        var activeSet = new HashSet<string>(_activeTags, StringComparer.Ordinal);
        foreach (var t in _allTags) t.IsChecked = activeSet.Contains(t.Tag);

        _compUpdating = true;
        _components.Clear();
        _pendingTags.Clear();
        foreach (var t in _activeTags) _pendingTags.Add(t);
        if (e.TryGetProperty("components", out var ca) && ca.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in ca.EnumerateArray())
            {
                var item = new ComponentItem
                {
                    Id = JStr(c, "id"),
                    Name = JStr(c, "name"),
                    Description = JStr(c, "description"),
                    Category = JStr(c, "category"),
                    Required = JBool(c, "required"),
                    Default = JBool(c, "default"),
                    Partial = JBool(c, "partial"),
                    Files = JLong(c, "files"),
                    Bytes = JLong(c, "bytes"),
                    IsEnabled = JBool(c, "required") || JBool(c, "enabled"),
                };
                if (c.TryGetProperty("tags", out var ct) && ct.ValueKind == JsonValueKind.Array)
                    foreach (var t in ct.EnumerateArray()) if (t.ValueKind == JsonValueKind.String) item.Tags.Add(t.GetString()!);
                if (c.TryGetProperty("includes", out var ci) && ci.ValueKind == JsonValueKind.Array)
                    foreach (var inc in ci.EnumerateArray()) if (inc.ValueKind == JsonValueKind.String) item.Includes.Add(inc.GetString()!);
                _components.Add(item);
            }
        }
        _compDirty = false;
        _compUpdating = false;
        UpdateComponentsFooter();
        ApplyTagFilter();
    }

    private void ComponentToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (_compUpdating || sender is not Control fe || fe.Tag is not ComponentItem comp || comp.Required) return;
        _compUpdating = true;
        try
        {
            if (comp.IsEnabled)
            {
                foreach (var inc in comp.Includes)
                {
                    var incC = _components.FirstOrDefault(x => x.Id == inc);
                    if (incC != null) { incC.IsEnabled = true; foreach (var t in incC.Tags) _pendingTags.Add(t); }
                }
                foreach (var t in comp.Tags) _pendingTags.Add(t);
            }
            else
            {
                foreach (var other in _components)
                {
                    if (other.Includes.Contains(comp.Id) && other.IsEnabled)
                    {
                        other.IsEnabled = false;
                        foreach (var t in other.Tags) _pendingTags.Remove(t);
                    }
                }
                foreach (var t in comp.Tags) _pendingTags.Remove(t);
            }
            var core = _components.FirstOrDefault(x => x.Required);
            if (core != null) foreach (var t in core.Tags) _pendingTags.Add(t);
        }
        finally { _compUpdating = false; }
        _compDirty = !new HashSet<string>(_activeTags, StringComparer.Ordinal).SetEquals(_pendingTags);
        UpdateComponentsFooter();
    }

    private void BtnCompReset_Click(object? sender, RoutedEventArgs e)
    {
        _compUpdating = true;
        _pendingTags.Clear();
        foreach (var c in _components)
        {
            c.IsEnabled = c.Required || c.Default;
            if (c.IsEnabled) foreach (var t in c.Tags) _pendingTags.Add(t);
        }
        _compUpdating = false;
        _compDirty = !new HashSet<string>(_activeTags, StringComparer.Ordinal).SetEquals(_pendingTags);
        UpdateComponentsFooter();
    }

    private void BtnCompApply_Click(object? sender, RoutedEventArgs e)
    {
        if (_engine.IsBusy || _pendingTags.Count == 0) return;
        StartEngine("set-tags", "--tags", string.Join(",", _pendingTags));
    }

    private void UpdateComponentsFooter()
    {
        long bytes = _components.Where(c => c.IsEnabled).Sum(c => c.Bytes);
        long files = _components.Where(c => c.IsEnabled).Sum(c => c.Files);
        if (_components.Count > 0)
            TxtCompSummary.Text = $"Selected: {files} files ({Fmt.BytesShort(bytes)})  •  Disk Free: {Fmt.BytesShort(_freeBytes)}";
        TxtCompDirty.Text = _compDirty ? "Unsaved changes. Click Apply Changes to update." : "";
        TxtCompDirty.Foreground = ResBrush(_compDirty ? "WarningAmberBrush" : "TextMutedBrush");
        BtnCompApply.IsEnabled = !_engine.IsBusy && _compDirty && _pendingTags.Count > 0;
        BtnCompReset.IsEnabled = !_engine.IsBusy && _components.Count > 0;
    }

    private void TagFilter_TextChanged(object? sender, TextChangedEventArgs e) { if (_isLoaded) ApplyTagFilter(); }
    private void TagFilter_SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (_isLoaded) ApplyTagFilter(); }
    private void RawTagCheck_Click(object? sender, RoutedEventArgs e) => UpdateTagsFooter();
    private void BtnTagsReset_Click(object? sender, RoutedEventArgs e) { foreach (var t in _allTags) t.IsChecked = t.Default; UpdateTagsFooter(); }
    private void BtnTagsAll_Click(object? sender, RoutedEventArgs e) { foreach (var t in _allTags) t.IsChecked = true; UpdateTagsFooter(); }

    private async void BtnTagsApply_Click(object? sender, RoutedEventArgs e)
    {
        var sel = _allTags.Where(t => t.IsChecked).Select(t => t.Tag).ToList();
        if (sel.Count == 0) { await EpicDialog.ShowAsync(this, "Tags", "Select at least one tag.", "OK"); return; }
        StartEngine("set-tags", "--tags", string.Join(",", sel));
    }

    private void ApplyTagFilter()
    {
        string q = TxtTagSearch.Text?.Trim() ?? "";
        int mode = CboTagMode.SelectedIndex;
        var filtered = _allTags.Where(t => !string.IsNullOrEmpty(t.Tag) && t.Files > 0)
            .Where(t => mode switch { 1 => t.Default, 2 => !t.Default, 3 => t.IsChecked, _ => true })
            .Where(t => q.Length == 0 || t.Tag.Contains(q, StringComparison.OrdinalIgnoreCase) || t.Description.Contains(q, StringComparison.OrdinalIgnoreCase))
            .ToList();
        GridTags.ItemsSource = filtered;
        UpdateTagsFooter();
    }

    private void UpdateTagsFooter()
    {
        int total = _allTags.Count(t => !string.IsNullOrEmpty(t.Tag) && t.Files > 0);
        var checkedSet = _allTags.Where(t => t.IsChecked).Select(t => t.Tag).ToHashSet(StringComparer.Ordinal);
        bool dirty = !checkedSet.SetEquals(_activeTags);
        TxtTagsSummary.Text = dirty ? $"{checkedSet.Count} of {total} tags checked (unsaved changes)" : $"{checkedSet.Count} of {total} tags active";
        TxtTagsSummary.Foreground = ResBrush(dirty ? "WarningAmberBrush" : "TextPrimaryBrush");
        BtnTagsApply.IsEnabled = !_engine.IsBusy && checkedSet.Count > 0 && dirty;
    }

    private void ApplyManifest(JsonElement e)
    {
        _manifestPath = _settings.install_path;
        _manifestTags = ParseTags(e, "tags");
        var list = new List<ManifestFileItem>();
        if (e.TryGetProperty("files", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in arr.EnumerateArray())
            {
                var mf = new ManifestFileItem
                {
                    Name = JStr(f, "name"),
                    Size = JLong(f, "size"),
                    Sha1 = JStr(f, "sha1"),
                    Selected = JBool(f, "selected"),
                    OnDisk = JBool(f, "on_disk"),
                };
                if (f.TryGetProperty("tags", out var ta) && ta.ValueKind == JsonValueKind.Array)
                    foreach (var t in ta.EnumerateArray()) if (t.ValueKind == JsonValueKind.String) mf.Tags.Add(t.GetString()!);
                list.Add(mf);
            }
        }
        _manifestFiles = list;
        _suppressFilter = true;
        var items = new List<string>();
        _cboTagValues.Clear();
        int valid = _manifestTags.Count(t => !string.IsNullOrEmpty(t.Tag) && t.Files > 0);
        items.Add($"All Tags ({valid})");
        foreach (var t in _manifestTags.Where(t => !string.IsNullOrEmpty(t.Tag) && t.Files > 0))
        {
            _cboTagValues.Add(t.Tag);
            items.Add($"{t.Tag} ({t.Files})");
        }
        CboTagFilter.ItemsSource = items;
        CboTagFilter.SelectedIndex = 0;
        _suppressFilter = false;
        ApplyFileFilter();
    }

    private void FileFilter_TextChanged(object? sender, TextChangedEventArgs e) { if (_isLoaded && !_suppressFilter) ApplyFileFilter(); }
    private void FileFilter_SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (_isLoaded && !_suppressFilter) ApplyFileFilter(); }
    private void FileFilter_CheckClick(object? sender, RoutedEventArgs e) { if (_isLoaded && !_suppressFilter) ApplyFileFilter(); }

    private void ApplyFileFilter()
    {
        if (_manifestFiles == null) { GridFiles.ItemsSource = null; return; }
        string q = TxtFileSearch.Text?.Trim() ?? "";
        string? tag = (CboTagFilter.SelectedIndex > 0 && CboTagFilter.SelectedIndex - 1 < _cboTagValues.Count)
            ? _cboTagValues[CboTagFilter.SelectedIndex - 1] : null;
        bool selOnly = ChkSelectedOnly.IsChecked == true;
        bool diskOnly = ChkOnDiskOnly.IsChecked == true;

        var filtered = _manifestFiles
            .Where(f => !selOnly || f.Selected)
            .Where(f => !diskOnly || f.OnDisk)
            .Where(f => tag == null || f.Tags.Contains(tag))
            .Where(f => q.Length == 0 || f.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || f.Tags.Any(t => t.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        GridFiles.ItemsSource = filtered;
        TxtBrowseCount.Text = $"Showing {filtered.Count} of {_manifestFiles.Count} files  •  Selected: {_manifestFiles.Count(x => x.Selected)}  •  On Disk: {_manifestFiles.Count(x => x.OnDisk)}";
    }

    private async Task CheckAppUpdateAsync()
    {
        try
        {
            var info = await AppUpdater.CheckAsync();
            _appUpdate = info;
            if (info.HasUpdate)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    SettingsUpdateDot.IsVisible = true;
                    ToolTip.SetTip(BtnTopSettings, $"Settings (Update v{info.Latest} available)");
                });
            }
        }
        catch { }
    }

    private void StartGameWatch(int pid)
    {
        StopGameWatch();
        _launchedPid = pid;
        _launchedAtUtc = DateTime.UtcNow;
        _gameWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _gameWatchTimer.Tick += (_, _) =>
        {
            if (!_gameRunning)
            {
                StopGameWatch();
                return;
            }
            if ((DateTime.UtcNow - _launchedAtUtc).TotalSeconds < 6)
                return;
            if (IsFortniteRunning(_launchedPid))
                return;

            StopGameWatch();
            _gameRunning = false;
            _launchedPid = 0;
            SetHeroStatus(_upToDate ? "ONLINE" : "UPDATE AVAILABLE",
                _upToDate ? "OnlineGreenBrush" : "WarningAmberBrush",
                "Fortnite exited");
            UpdateUiState();
        };
        _gameWatchTimer.Start();
    }

    private void StopGameWatch()
    {
        if (_gameWatchTimer != null)
        {
            _gameWatchTimer.Stop();
            _gameWatchTimer = null;
        }
    }

    private void MarkGameRunning()
    {
        _gameRunning = true;
        StartGameWatch(_launchedPid);
        SetHeroStatus("RUNNING", "OnlineGreenBrush", "Fortnite is running");
        UpdateUiState();
    }

    private void SyncGameRunning()
    {
        if (_engine.IsBusy) return;
        if (IsFortniteRunning(_launchedPid))
        {
            if (!_gameRunning)
            {
                _gameRunning = true;
                StartGameWatch(_launchedPid);
            }
            SetHeroStatus("RUNNING", "OnlineGreenBrush", "Fortnite is running");
            return;
        }
        if (_gameRunning)
        {
            _gameRunning = false;
            _launchedPid = 0;
            StopGameWatch();
        }
    }

    private static bool IsFortniteRunning(int launchedPid)
    {
        if (launchedPid > 0)
        {
            try
            {
                using var p = Process.GetProcessById(launchedPid);
                if (!p.HasExited) return true;
            }
            catch { }
        }
        if (OperatingSystem.IsLinux() && LinuxGameRunning())
            return true;
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    var name = p.ProcessName;
                    if (name.StartsWith("FortniteClient", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("FortniteLauncher", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("FortniteLaunche", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("FortniteBoot", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    private static bool LinuxGameRunning()
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                string id = System.IO.Path.GetFileName(dir);
                if (id.Length == 0 || id[0] < '0' || id[0] > '9') continue;
                string raw;
                try { raw = File.ReadAllText(System.IO.Path.Combine(dir, "cmdline")); }
                catch { continue; }
                foreach (var part in raw.Split('\0'))
                {
                    if (part.Length == 0) continue;
                    string file = System.IO.Path.GetFileName(part.Replace('\\', '/'));
                    if (file.Equals("FortniteClient-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase) ||
                        file.Equals("FortniteClient-Win64-Shipping_EAC_EOS.exe", StringComparison.OrdinalIgnoreCase) ||
                        file.Equals("FortniteLauncher.exe", StringComparison.OrdinalIgnoreCase) ||
                        file.Equals("FortniteBootstrapper.exe", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch { }
        return false;
    }

    private void SetHeroStatus(string badge, string brushKey, string detail)
    {
        var br = ResBrush(brushKey);
        TxtHeroStatus.Text = badge;
        TxtHeroStatus.Foreground = br;
        HeroStatusDot.Fill = br;
        TxtHeroDetail.Text = detail;
    }

    private void UpdateAvatar()
    {
        TxtAvatarInitials.Text = Fmt.Initials(_account);
        bool online = !string.IsNullOrEmpty(_account);
        ToolTip.SetTip(BtnAvatar, online ? _account : "Sign in");
        DotAvatarStatus.Fill = ResBrush(online ? "OnlineGreenBrush" : "TextDisabledBrush");
        if (online)
        {
            _ = RefreshAvatarAsync();
        }
        else
        {
            ImgAvatar.Source = null;
            AvatarImgHost.IsVisible = false;
            TxtAvatarInitials.IsVisible = true;
        }
    }

    private async Task RefreshAvatarAsync()
    {
        try
        {
            var listed = EngineService.ListAccounts();
            string activeId = "";
            if (listed is JsonElement lr && lr.TryGetProperty("accounts", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("active", out var act) && act.GetBoolean())
                    {
                        activeId = a.TryGetProperty("account_id", out var idEl) ? idEl.GetString() ?? "" : "";
                        break;
                    }
                }
            }
            if (!string.IsNullOrEmpty(activeId))
            {
                var cached = AvatarCache.LoadCached(activeId);
                if (cached != null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        ImgAvatar.Source = cached;
                        AvatarImgHost.IsVisible = true;
                        TxtAvatarInitials.IsVisible = false;
                    });
                }
            }
            var res = await EngineService.FetchAvatarAsync(activeId, _settings.install_path);
            if (res is JsonElement el && el.TryGetProperty("ok", out var okEl) && okEl.GetBoolean())
            {
                string path = el.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? "" : "";
                if (File.Exists(path))
                {
                    var bmp = AvatarCache.Decode(path);
                    if (bmp != null)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            ImgAvatar.Source = bmp;
                            AvatarImgHost.IsVisible = true;
                            TxtAvatarInitials.IsVisible = false;
                        });
                    }
                }
            }
        }
        catch { }
    }

    private void UpdateUiState()
    {
        SyncGameRunning();
        bool idle = !_engine.IsBusy;
        BtnTopSettings.IsEnabled = idle;
        BtnReloadList.IsEnabled = idle;
        UpdateComponentsFooter();
        UpdateTagsFooter();

        bool activeProgressCta = _engine.IsBusy && (_engine.Mode == "update" || _engine.Mode == "uninstall");
        HeroIdleCta.IsVisible = !activeProgressCta;
        HeroActiveCta.IsVisible = activeProgressCta;
        if (!activeProgressCta) HeroCtaBar.Value = 0;

        if (activeProgressCta)
        {
            if (HeroCtaBar.Value <= 0)
            {
                HeroCtaBar.Foreground = ResBrush(_engine.Mode == "uninstall" ? "DangerRedBrush" : "CtaPrimaryBrush");
                TxtHeroCtaProgress.Text = _engine.Mode == "uninstall" ? "UNINSTALLING..." : (_freshInstall ? "INSTALLING..." : "UPDATING...");
                TxtHeroCtaProgress.Foreground = Brushes.White;
            }
        }
        else if (_engine.IsBusy)
        {
            BtnPrimary.Content = _engine.Mode == "check" ? (_launchAfterCheck ? "VERIFYING..." : "CHECKING...")
                : (_engine.Mode == "launch" ? "LAUNCHING..." : "WORKING...");
            BtnPrimary.IsEnabled = false;
        }
        else if (_gameRunning)
        {
            BtnPrimary.Content = "RUNNING";
            BtnPrimary.IsEnabled = false;
        }
        else if (!_hasCheck)
        {
            BtnPrimary.Content = string.IsNullOrWhiteSpace(_account) ? "SIGN IN" : "CHECK NOW";
            BtnPrimary.IsEnabled = true;
        }
        else if (_canLaunch && _needFiles == 0)
        {
            BtnPrimary.Content = "LAUNCH";
            BtnPrimary.IsEnabled = true;
        }
        else if (_upToDate)
        {
            BtnPrimary.Content = "UP TO DATE";
            BtnPrimary.IsEnabled = true;
        }
        else if (!_enoughSpace)
        {
            BtnPrimary.Content = "LOW SPACE";
            BtnPrimary.IsEnabled = false;
        }
        else if (_needFiles > 0)
        {
            BtnPrimary.Content = _freshInstall ? "INSTALL" : "UPDATE";
            BtnPrimary.IsEnabled = true;
        }
        else
        {
            BtnPrimary.Content = "VERIFY FILES";
            BtnPrimary.IsEnabled = true;
        }

        StageLoadBar.IsVisible = _engine.IsBusy;
        SyncDownloadsDrawer();
    }

    private void AppendLog(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        _logBuf.Append('[').Append(DateTime.Now.ToString("HH:mm:ss")).Append("] ").AppendLine(line);
        if (_logBuf.Length > 180_000) _logBuf.Remove(0, _logBuf.Length - 120_000);
        TxtLog.Text = _logBuf.ToString();
        TxtLog.CaretIndex = TxtLog.Text.Length;
    }

    private static string JStr(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static long JLong(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? (v.TryGetInt64(out long l) ? l : (long)v.GetDouble()) : 0;
    private static double JDouble(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    private static bool JBool(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;

    private static List<TagItem> ParseTags(JsonElement e, string k)
    {
        var list = new List<TagItem>();
        if (!e.TryGetProperty(k, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var t in arr.EnumerateArray())
            list.Add(new TagItem
            {
                Tag = JStr(t, "tag"),
                Description = JStr(t, "description"),
                Files = JLong(t, "files"),
                Bytes = JLong(t, "bytes"),
                Default = JBool(t, "default"),
                Selected = JBool(t, "selected"),
            });
        return list;
    }

    private void TitleDrag_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void BtnMin_Click(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void BtnMax_Click(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void BtnClose_Click(object? sender, RoutedEventArgs e) => Close();
}
