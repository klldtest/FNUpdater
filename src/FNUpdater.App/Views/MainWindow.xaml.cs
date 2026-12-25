using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Wpf.Ui.Controls;

namespace FNUpdater;

public partial class MainWindow : FluentWindow
{
    private readonly EngineService _engine = new();
    private AppSettings _settings;

    private bool _gotTerminal, _gotCheckResult;
    private bool _hasCheck, _upToDate, _enoughSpace, _canLaunch, _freshInstall;
    private bool _launchAfterCheck;
    private long _needFiles, _needBytes, _existingFiles, _existingBytes;
    private long _selectedFiles, _selectedBytes, _freeBytes, _extrasFiles, _extrasBytes;
    private long _missingFiles, _mismatchFiles, _carriedFiles, _totalManifestFiles;
    private long _verifyMatched, _verifyBad, _verifyMissing, _verifyMismatch, _verifyRemaining;
    private int _tagsCount;
    private LoginWindow? _activeLoginWindow;
    private string _latestVersion = "", _installedVersion = "", _account = "";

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
    private ManifestFileItem? _selectedFile;
    private int _currentViewIdx;
    private DispatcherTimer? _copyTimer;
    private DispatcherTimer? _gameWatchTimer;
    private DispatcherTimer? _autoCheckTimer;
    private DateTime _lastCheckUtc = DateTime.MinValue;
    private bool _gameRunning;
    private int _checkingGame;
    private bool _hasEntered;
    private bool _closingDrawer;
    private TrayIconService? _tray;
    private DispatcherTimer? _trayTrimTimer;
    private bool _forceExit;
    private const int SparkSamples = 48;
    private readonly double[] _dlNetSamples = new double[SparkSamples];
    private readonly double[] _dlReadSamples = new double[SparkSamples];
    private readonly double[] _dlWriteSamples = new double[SparkSamples];

    public MainWindow()
    {
        InitializeComponent();
        _settings = _engine.LoadSettings();
        ComponentsList.ItemsSource = _components;
        _ = LoadInitialHeroImageAsync();

        _engine.EventReceived += el => Dispatcher.BeginInvoke(() => HandleEvent(el));
        _engine.LogReceived += line => Dispatcher.BeginInvoke(() => AppendLog(line));
        _engine.Exited += (mode, code, stopped) => Dispatcher.BeginInvoke(() => OnEngineExited(mode, code, stopped));
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                _gameWatchTimer?.Stop();
                EngineService.TrimMemory();
            }
            else
            {
                if (_gameWatchTimer != null && !_gameWatchTimer.IsEnabled && IsVisible)
                    _gameWatchTimer.Start();
                if (!_engine.IsBusy && !_gameRunning && !string.IsNullOrWhiteSpace(_account)
                    && (DateTime.UtcNow - _lastCheckUtc) >= TimeSpan.FromMinutes(15))
                {
                    BeginCheck();
                }
            }
        };

        AppendLog("FNUpdater 1.0.0 ready.");

        Loaded += (_, _) =>
        {
            if (!_hasEntered)
            {
                _hasEntered = true;
                var src = PresentationSource.FromVisual(this) as HwndSource;
                src?.RemoveHook(TitleBarHitTestHook);
                src?.AddHook(TitleBarHitTestHook);
                PlayHeroEntrance();
                _ = RefreshLiveBackgroundAsync();
                _ = RefreshServerStatusAsync(false);
                StartGameWatcher();
                StartAutoCheckTimer();
                _tray = new TrayIconService(this, RestoreFromTray, BuildTrayContextMenu);
                _tray.Initialize();
            }
            if (!_engine.EngineExists)
            {
                EpicDialog.ShowInfo(this, "Engine Not Found", "Updater engine not found:\n" + _engine.EnginePath, "Close");
                return;
            }
            if (!LoadSavedActiveAccount())
            {
                ApplySignedOutState();
                return;
            }
            BeginCheck();
        };
    }

    private bool LoadSavedActiveAccount()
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
    }

    private async Task LoadInitialHeroImageAsync()
    {
        var bmp = await LiveBackgroundService.LoadCachedImageAsync();
        if (bmp != null && HeroImg.Source == null)
        {
            HeroImg.Opacity = 0;
            HeroImg.Source = bmp;
            HeroImg.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }
    }

    private void HeroCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        HeroClip.Rect = new Rect(0, 0, Math.Max(0, HeroClipHost.ActualWidth), Math.Max(0, HeroClipHost.ActualHeight));
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_forceExit)
        {
            e.Cancel = true;
            Hide();
            if (!_engine.IsBusy)
            {
                _gameWatchTimer?.Stop();
                _autoCheckTimer?.Stop();
                HeroImg.Source = null;
            }
            ScheduleTrayHibernate();
            return;
        }
        _trayTrimTimer?.Stop();
        _autoCheckTimer?.Stop();
        _gameWatchTimer?.Stop();
        _tray?.Dispose();
        _engine.Dispose();
    }

    private void ScheduleTrayHibernate()
    {
        _trayTrimTimer?.Stop();
        _trayTrimTimer = new DispatcherTimer(DispatcherPriority.ContextIdle)
        {
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _trayTrimTimer.Tick += (_, _) =>
        {
            _trayTrimTimer?.Stop();
            if (IsVisible) return;
            if (!_engine.IsBusy) EngineService.SetEfficiencyMode(true);
            EngineService.TrimMemory();
        };
        _trayTrimTimer.Start();
    }

    public void RestoreFromTray()
    {
        _trayTrimTimer?.Stop();
        EngineService.SetEfficiencyMode(false);
        if (HeroImg.Source == null) _ = LoadInitialHeroImageAsync();
        if (_gameWatchTimer != null && !_gameWatchTimer.IsEnabled) _gameWatchTimer.Start();
        if (_autoCheckTimer != null && !_autoCheckTimer.IsEnabled) _autoCheckTimer.Start();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void ExitApplication()
    {
        _forceExit = true;
        Close();
    }

    private System.Windows.Controls.ContextMenu BuildTrayContextMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu();

        var openItem = new System.Windows.Controls.MenuItem
        {
            Header = "Open FNUpdater",
            FontWeight = FontWeights.Bold,
        };
        openItem.Click += (_, _) => RestoreFromTray();
        menu.Items.Add(openItem);

        menu.Items.Add(new System.Windows.Controls.Separator());

        var launchItem = new System.Windows.Controls.MenuItem
        {
            Header = _gameRunning ? "Fortnite Running" : "Launch Fortnite",
            IsEnabled = !_engine.IsBusy && _canLaunch && _needFiles == 0 && !_gameRunning && !string.IsNullOrWhiteSpace(_account),
        };
        launchItem.Click += (_, _) => BeginLaunch();
        menu.Items.Add(launchItem);

        var checkItem = new System.Windows.Controls.MenuItem
        {
            Header = "Check for Updates",
            IsEnabled = !_engine.IsBusy && !string.IsNullOrWhiteSpace(_account),
        };
        checkItem.Click += (_, _) => BeginCheck();
        menu.Items.Add(checkItem);

        var settingsItem = new System.Windows.Controls.MenuItem
        {
            Header = "Settings",
            IsEnabled = !_engine.IsBusy,
        };
        settingsItem.Click += (_, _) =>
        {
            RestoreFromTray();
            BtnSettings_Click(this, new RoutedEventArgs());
        };
        menu.Items.Add(settingsItem);

        menu.Items.Add(new System.Windows.Controls.Separator());

        var exitItem = new System.Windows.Controls.MenuItem
        {
            Header = "Exit",
            Style = (Style)FindResource("DangerMenuItemStyle"),
        };
        exitItem.Click += (_, _) => ExitApplication();
        menu.Items.Add(exitItem);

        return menu;
    }

    private void StartAutoCheckTimer()
    {
        _autoCheckTimer?.Stop();
        _autoCheckTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMinutes(15),
        };
        _autoCheckTimer.Tick += (_, _) =>
        {
            if (_engine.IsBusy || _gameRunning || WindowState == WindowState.Minimized) return;
            if (string.IsNullOrWhiteSpace(_account)) return;
            if ((DateTime.UtcNow - _lastCheckUtc) < TimeSpan.FromMinutes(14)) return;
            BeginCheck();
        };
        _autoCheckTimer.Start();
    }

    private static readonly HashSet<string> GameProcessExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "FortniteClient-Win64-Shipping.exe",
        "FortniteClient-Win64-Shipping_EAC_EOS.exe",
        "FortniteLauncher.exe",
        "FortniteBootstrapper.exe",
    };

    private static bool IsGameProcessRunning() => EngineService.IsAnyProcessRunning(GameProcessExeNames);

    private async Task RefreshServerStatusAsync(bool preferLightswitch)
    {
        try
        {
            var elOpt = await EngineService.GetServerStatusAsync(preferLightswitch);
            if (elOpt is not JsonElement el || !JBool(el, "ok")) return;
            string status = JStr(el, "status").ToUpperInvariant();
            string message = JStr(el, "message");
            string source = JStr(el, "source");
            bool banned = JBool(el, "banned");
            bool canPlay = JBool(el, "can_play");

            await Dispatcher.InvokeAsync(() =>
            {
                if (_engine.IsBusy || _gameRunning) return;
                if (banned)
                {
                    SetHeroStatus("BANNED", "DangerRedBrush", "Account banned from Fortnite");
                    AppendLog("Epic Lightswitch: account is banned from Fortnite.");
                    return;
                }
                if (status == "UP" && canPlay)
                {
                    string detail = string.IsNullOrWhiteSpace(message) ? "All systems operational" : message;
                    if (_hasCheck && _canLaunch)
                        SetHeroStatus("ONLINE", "OnlineGreenBrush", detail);
                }
                else if (status == "MAINTENANCE" || status == "DEGRADED")
                {
                    string detail = string.IsNullOrWhiteSpace(message) ? $"Servers {status.ToLowerInvariant()}" : message;
                    SetHeroStatus(status, "WarningAmberBrush", detail);
                    AppendLog($"Server status ({source}): {status} ({detail})");
                }
                else if (status == "DOWN")
                {
                    string detail = string.IsNullOrWhiteSpace(message) ? "Fortnite servers are offline" : message;
                    SetHeroStatus("OFFLINE", "DangerRedBrush", detail);
                    AppendLog($"Server status ({source}): DOWN ({detail})");
                }
            });
        }
        catch { }
    }

    private void StartGameWatcher()
    {
        _gameWatchTimer?.Stop();
        _gameWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _gameWatchTimer.Tick += (_, _) =>
        {
            if (Interlocked.Exchange(ref _checkingGame, 1) != 0) return;
            _ = Task.Run(() =>
            {
                try
                {
                    bool running = IsGameProcessRunning();
                    if (running == _gameRunning) return;
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (running == _gameRunning) return;
                        _gameRunning = running;
                        if (running)
                        {
                            SetHeroStatus("RUNNING", "OnlineGreenBrush", "Fortnite is currently running");
                        }
                        else if (!_engine.IsBusy && _hasCheck)
                        {
                            SetHeroStatus(_canLaunch ? "ONLINE" : "READY", "OnlineGreenBrush", "Ready to launch");
                        }
                        UpdateUiState();
                    });
                }
                finally
                {
                    Interlocked.Exchange(ref _checkingGame, 0);
                }
            });
        };
        _gameWatchTimer.Start();
        if (IsGameProcessRunning())
        {
            _gameRunning = true;
            SetHeroStatus("RUNNING", "OnlineGreenBrush", "Fortnite is currently running");
            UpdateUiState();
        }
    }

    private void TitleDrag_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private IntPtr TitleBarHitTestHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_NCHITTEST = 0x0084;
        const int HTCLIENT = 1;
        if (msg != WM_NCHITTEST) return IntPtr.Zero;

        int lp = lParam.ToInt32();
        int sx = (short)(lp & 0xFFFF);
        int sy = (short)((lp >> 16) & 0xFFFF);
        var screenPt = new Point(sx, sy);

        foreach (FrameworkElement el in new FrameworkElement[] { BtnTopSettings, BtnAvatar })
        {
            if (el == null || !el.IsVisible || el.ActualWidth <= 0 || el.ActualHeight <= 0) continue;
            try
            {
                Point local = el.PointFromScreen(screenPt);
                if (local.X >= 0 && local.X <= el.ActualWidth && local.Y >= 0 && local.Y <= el.ActualHeight)
                {
                    handled = true;
                    return (IntPtr)HTCLIENT;
                }
            }
            catch { }
        }
        return IntPtr.Zero;
    }

    private void DragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void NavTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender == TabHome) ShowView(0);
        else if (sender == TabComponents) ShowView(1);
        else if (sender == TabFiles) ShowView(2);
        else if (sender == TabTags) ShowView(3);
        else if (sender == TabConsole) ShowView(4);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && !_engine.IsBusy) { BeginCheck(); e.Handled = true; return; }
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.D1: TabHome.IsChecked = true; e.Handled = true; break;
                case Key.D2: TabComponents.IsChecked = true; e.Handled = true; break;
                case Key.D3: TabFiles.IsChecked = true; e.Handled = true; break;
                case Key.D4: TabTags.IsChecked = true; e.Handled = true; break;
                case Key.D5: TabConsole.IsChecked = true; e.Handled = true; break;
                case Key.OemComma:
                    if (!_engine.IsBusy) BtnSettings_Click(this, new RoutedEventArgs());
                    e.Handled = true;
                    break;
            }
        }
    }

    private void PlayHeroEntrance()
    {
        HeroGlassCard.Opacity = 0;
        HeroGlassY.Y = 12;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        HeroGlassCard.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(280)) { EasingFunction = ease });
        HeroGlassY.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
    }

    private async Task RefreshLiveBackgroundAsync()
    {
        var result = await LiveBackgroundService.SyncFromGameOrManifestAsync(_settings.install_path);
        if (result == null || !result.Updated || result.Image == null) return;
        await Dispatcher.InvokeAsync(() =>
        {
            HeroImg.Source = result.Image;
            HeroImg.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(280))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            string srcLabel = result.Source == "local_game" ? "local game files" : "Epic manifest CDN";
            AppendLog($"Hero artwork refreshed ({result.Asset}) from {srcLabel}.");
        });
    }

    private void ShowView(int idx)
    {
        bool changed = idx != _currentViewIdx;
        _currentViewIdx = idx;

        Grid[] views = { ViewHome, ViewComponents, ViewFiles, ViewTags, ViewConsole };
        DownloadsDrawer.Visibility = Visibility.Collapsed;

        TxtBreadcrumb.Text = idx switch
        {
            1 => "Packs",
            2 => "Files",
            3 => "Tags",
            4 => "Logs",
            _ => "",
        };

        for (int i = 0; i < views.Length; i++)
            views[i].Visibility = i == idx ? Visibility.Visible : Visibility.Collapsed;
        if (changed)
            AnimateViewEnter(views[idx]);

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

    private void BtnDownloadsDrawer_Click(object sender, RoutedEventArgs e)
    {
        if (DownloadsDrawer.Visibility == Visibility.Visible && !_closingDrawer)
        {
            CloseDownloadsDrawer();
            return;
        }
        _closingDrawer = false;
        SyncDownloadsDrawer();
        DownloadsDrawer.Visibility = Visibility.Visible;
        BtnDownloadsDrawer.Tag = "Active";
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        DownloadsBackdrop.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        DownloadsDrawerPanel.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        DownloadsDrawerX.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(-24, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    private void CloseDownloadsDrawer()
    {
        if (DownloadsDrawer.Visibility != Visibility.Visible || _closingDrawer) return;
        _closingDrawer = true;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (_closingDrawer)
            {
                DownloadsDrawer.Visibility = Visibility.Collapsed;
                BtnDownloadsDrawer.Tag = null;
                _closingDrawer = false;
            }
        };
        DownloadsBackdrop.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
        DownloadsDrawerPanel.BeginAnimation(OpacityProperty, fade);
        DownloadsDrawerX.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(0, -20, TimeSpan.FromMilliseconds(130)) { EasingFunction = ease });
    }

    private void BtnDownloadsClose_Click(object sender, RoutedEventArgs e) => CloseDownloadsDrawer();

    private void DownloadsBackdrop_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => CloseDownloadsDrawer();

    private void BtnDlStop_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.IsBusy && _engine.Mode == "update") _engine.StopUpdate();
        else if (_engine.IsBusy && _engine.Mode == "uninstall") _engine.StopUninstall();
    }

    private static void PushSample(double[] buf, double val)
    {
        Array.Copy(buf, 1, buf, 0, buf.Length - 1);
        buf[^1] = Math.Max(0, val);
    }

    private static void RenderSparkline(System.Windows.Shapes.Polyline line, System.Windows.Shapes.Polygon fill, double[] samples, double width, double height)
    {
        double max = 1.0;
        for (int i = 0; i < samples.Length; i++)
            if (samples[i] > max) max = samples[i];
        max *= 1.15;

        var linePts = new PointCollection(samples.Length);
        var fillPts = new PointCollection(samples.Length + 2) { new Point(0, height) };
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

    private void ResetDownloadTelemetry()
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

    private void PushDownloadTelemetry(string phase, double pct, long done, long total, double speed, long fd, long ft)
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

        TxtDlBytes.Text = total > 0 ? $"{Fmt.BytesShort(done)} of {Fmt.BytesShort(total)}" : "0.00 B of 0.00 B";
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
        bool active = _engine.IsBusy && (_engine.Mode is "update" or "uninstall" or "download-file" or "check");
        DownloadsActiveDot.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

        if (active)
        {
            double p = pct ?? HeroProgressBar.Value;
            DlProgressBar.Value = p;
            string verb = _engine.Mode switch
            {
                "uninstall" => "UNINSTALLING",
                "check" => "CHECKING",
                "download-file" => "DOWNLOADING",
                _ => _freshInstall ? "INSTALLING" : "UPDATING",
            };
            TxtDlHeader.Text = _engine.Mode == "check" ? "Checking" : "Updating";
            TxtDlCount.Text = "01";
            TxtDlBanner.Text = $"{verb} {p:0}%";
            TxtDlBanner.Foreground = p >= 12 ? (Brush)FindResource("CtaInkBrush") : Brushes.White;
            BtnDlStop.Foreground = p >= 90 ? (Brush)FindResource("CtaInkBrush") : new SolidColorBrush(Color.FromRgb(212, 214, 222));
            TxtDownloadsBtnSub.Text = $"{p:0}%";
            BtnDlStop.Visibility = (_engine.Mode is "update" or "uninstall") ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            DlProgressBar.Value = 0;
            TxtDlHeader.Text = "Downloads";
            TxtDlCount.Text = "00";
            TxtDownloadsBtnSub.Text = "";
            TxtDlBanner.Text = _upToDate ? "UP TO DATE" : (_needFiles > 0 ? "UPDATE AVAILABLE" : "NO ACTIVE DOWNLOADS");
            TxtDlBanner.Foreground = new SolidColorBrush(Color.FromRgb(154, 154, 154));
            BtnDlStop.Visibility = Visibility.Collapsed;
            ResetDownloadTelemetry();
        }
    }

    private static void AnimateViewEnter(UIElement view)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        view.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        if (view.RenderTransform is TranslateTransform tt)
        {
            tt.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        }
    }

    private void GoComponents_Click(object sender, RoutedEventArgs e) => TabComponents.IsChecked = true;
    private void GoFiles_Click(object sender, RoutedEventArgs e) => TabFiles.IsChecked = true;
    private void GoTags_Click(object sender, RoutedEventArgs e) => TabTags.IsChecked = true;
    private void GoConsole_Click(object sender, RoutedEventArgs e) => TabConsole.IsChecked = true;

    public static readonly DependencyProperty AvatarInitialsTextProperty =
        DependencyProperty.Register(nameof(AvatarInitialsText), typeof(string), typeof(MainWindow), new PropertyMetadata("?"));
    public static readonly DependencyProperty AvatarStatusBrushProperty =
        DependencyProperty.Register(nameof(AvatarStatusBrush), typeof(Brush), typeof(MainWindow), new PropertyMetadata(Brushes.Gray));
    public static readonly DependencyProperty AvatarImageSourceProperty =
        DependencyProperty.Register(nameof(AvatarImageSource), typeof(ImageSource), typeof(MainWindow), new PropertyMetadata(null));
    public static readonly DependencyProperty AvatarImageVisibilityProperty =
        DependencyProperty.Register(nameof(AvatarImageVisibility), typeof(Visibility), typeof(MainWindow), new PropertyMetadata(Visibility.Collapsed));

    public string AvatarInitialsText
    {
        get => (string)GetValue(AvatarInitialsTextProperty);
        set => SetValue(AvatarInitialsTextProperty, value);
    }

    public Brush AvatarStatusBrush
    {
        get => (Brush)GetValue(AvatarStatusBrushProperty);
        set => SetValue(AvatarStatusBrushProperty, value);
    }

    public ImageSource? AvatarImageSource
    {
        get => (ImageSource?)GetValue(AvatarImageSourceProperty);
        set => SetValue(AvatarImageSourceProperty, value);
    }

    public Visibility AvatarImageVisibility
    {
        get => (Visibility)GetValue(AvatarImageVisibilityProperty);
        set => SetValue(AvatarImageVisibilityProperty, value);
    }

    private void BtnAvatar_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AccountSwitcherWindow(_settings.install_path) { Owner = this };
        dlg.ShowDialog();
        if (dlg.ResultAction == AccountSwitcherAction.Switched)
        {
            _account = dlg.SelectedDisplayName;
            UpdateAvatar();
            AppendLog("Switched account to: " + _account);
            if (!_engine.IsBusy) BeginCheck();
        }
        else if (dlg.ResultAction == AccountSwitcherAction.AddAccount)
        {
            BeginLogin();
        }
        else if (dlg.RemovedActive)
        {
            var listed = EngineService.ListAccounts();
            string nextName = "";
            if (listed is JsonElement lr && lr.TryGetProperty("accounts", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("active", out var act) && act.GetBoolean())
                    {
                        nextName = a.TryGetProperty("display_name", out var dn) ? dn.GetString() ?? "" : "";
                        break;
                    }
                }
            }
            _account = nextName;
            if (string.IsNullOrWhiteSpace(_account))
            {
                ApplySignedOutState();
            }
            else
            {
                UpdateAvatar();
                if (!_engine.IsBusy) BeginCheck();
            }
        }
    }

    private void BtnPrimaryGear_Click(object sender, RoutedEventArgs e)
    {
        if (BtnPrimaryGear.ContextMenu != null)
        {
            GearLaunch.IsEnabled = !_engine.IsBusy && _canLaunch && _needFiles == 0;
            GearVerify.IsEnabled = !_engine.IsBusy && _hasCheck && !_upToDate && _enoughSpace && !_freshInstall;
            GearVerify.Header = _existingFiles > 0 ? $"Verify ({_existingFiles})" : "Verify";
            GearCheck.IsEnabled = !_engine.IsBusy;
            GearClean.IsEnabled = !_engine.IsBusy && _hasCheck && _extrasFiles > 0;
            GearClean.Header = _extrasFiles > 0
                ? $"Clean extras ({_extrasFiles} • {Fmt.BytesShort(_extrasBytes)})"
                : "Clean extras";
            string installPath = _settings.install_path?.Trim() ?? "";
            GearUninstall.IsEnabled = !_engine.IsBusy && !_gameRunning
                && installPath.Length > 0 && Directory.Exists(installPath);
            BtnPrimaryGear.ContextMenu.PlacementTarget = BtnPrimaryGear;
            BtnPrimaryGear.ContextMenu.IsOpen = true;
        }
    }

    private void BtnPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (_engine.IsBusy && _engine.Mode == "update") { _engine.StopUpdate(); return; }
        if (_engine.IsBusy && _engine.Mode == "uninstall") { _engine.StopUninstall(); return; }
        if (_engine.IsBusy) return;
        if (string.IsNullOrWhiteSpace(_account) && !_hasCheck) { BeginLogin(); return; }
        if (!_hasCheck) { BeginCheck(); return; }
        if (_canLaunch && _needFiles == 0) { BeginLaunch(); return; }
        if (_upToDate) { BeginCheck(); return; }
        BeginUpdate();
    }

    private void BtnCheck_Click(object sender, RoutedEventArgs e) => BeginCheck();
    private void MenuLaunch_Click(object sender, RoutedEventArgs e) => BeginLaunch();
    private void MenuVerifyUpdate_Click(object sender, RoutedEventArgs e) => BeginUpdate();
    private void MenuClean_Click(object sender, RoutedEventArgs e) => BeginClean();
    private void MenuUninstall_Click(object sender, RoutedEventArgs e) => BeginUninstall();
    private void BtnReloadList_Click(object sender, RoutedEventArgs e) => BeginList();

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsWindow(_settings) { Owner = this };
        if (dlg.ShowDialog() == true)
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

    private void MenuOpenInstall_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!Directory.Exists(_settings.install_path))
            {
                EpicDialog.ShowInfo(this, "Install Folder", "Install folder does not exist yet:\n" + _settings.install_path, "OK");
                return;
            }
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = EngineService.QuoteArg(_settings.install_path), UseShellExecute = true });
        }
        catch { }
    }

    private void MenuOpenConfig_Click(object sender, RoutedEventArgs e) => OpenConfigFolder();
    private void OpenConfigFolder()
    {
        try
        {
            Directory.CreateDirectory(_engine.LocalDir);
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = EngineService.QuoteArg(_engine.LocalDir), UseShellExecute = true });
        }
        catch { }
    }

    private void BtnCopyLog_Click(object sender, RoutedEventArgs e)
    {
        if (TxtLog.Text.Length == 0) return;
        Clipboard.SetText(TxtLog.Text);
        BtnCopyLog.Content = "Copied ✓";
        _copyTimer?.Stop();
        _copyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1600) };
        _copyTimer.Tick += (_, _) =>
        {
            _copyTimer.Stop();
            BtnCopyLog.Content = "Copy Log";
        };
        _copyTimer.Start();
    }

    private void BtnClearLog_Click(object sender, RoutedEventArgs e) => TxtLog.Clear();

    private void StartEngine(string mode, params string[] args)
    {
        if (_engine.IsBusy) return;
        _gotTerminal = false;
        _gotCheckResult = false;
        if (mode is "check" or "update" or "list" or "clean" or "uninstall" or "download-file" or "launch")
            _engine.SaveSettings(_settings);
        if (!_engine.Start(mode, args))
            EpicDialog.ShowInfo(this, "Engine Error", "Failed to start native engine (fn_engine.dll). Verify fn_engine.dll is present next to FNUpdater.exe.", "OK");
        UpdateUiState();
    }

    private void BeginCheck(bool forLaunch = false)
    {
        if (_engine.IsBusy) return;
        _lastCheckUtc = DateTime.UtcNow;
        _launchAfterCheck = forLaunch;
        _hasCheck = _upToDate = _canLaunch = _freshInstall = false;
        HeroProgressBar.Value = 0;
        HeroProgressBar.Foreground = (Brush)FindResource("ToggleBlueBrush");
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

    private void BeginUpdate(bool skipConfirm = false)
    {
        if (_engine.IsBusy || !_hasCheck) return;
        if (!_enoughSpace)
        {
            EpicDialog.ShowInfo(this, "Insufficient Disk Space",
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
                    : _existingFiles > 0
                        ? $"Verify SHA1 of {_existingFiles} existing files ({Fmt.Bytes(_existingBytes)}) in:\n{_settings.install_path}{cleanLine}\n\nMatching files are adopted without downloading.\n\nContinue?"
                        : $"Update installation state to:\n{_latestVersion}{cleanLine}\n\nContinue?";
            if (!EpicDialog.ShowConfirm(
                    this,
                    _freshInstall ? "Confirm Install" : "Confirm Update",
                    msg,
                    primaryText: _freshInstall ? "Install" : "Update")) return;
        }

        _verifyMatched = _verifyBad = _verifyMissing = _verifyMismatch = _verifyRemaining = 0;
        HeroProgressBar.Value = 0;
        HeroProgressBar.Foreground = (Brush)FindResource("CtaPrimaryBrush");
        TxtHeroPercent.Text = "0%";
        TxtHeroDetail.Text = "Preparing...";
        TxtHeroCounts.Text = "";
        if (_settings.clean_extras)
            StartEngine("update", "--path", _settings.install_path, "--workers", _settings.workers.ToString(), "--clean-extras");
        else
            StartEngine("update", "--path", _settings.install_path, "--workers", _settings.workers.ToString());
    }

    private void BeginClean()
    {
        if (_engine.IsBusy || !_hasCheck || _extrasFiles <= 0) return;
        string msg = $"Delete {_extrasFiles} unselected optional files ({Fmt.Bytes(_extrasBytes)}) from:\n{_settings.install_path}\n\n" +
                     ".egstore, .fnupdater, and unknown files are strictly protected.\n\nProceed?";
        if (!EpicDialog.ShowConfirm(
                this,
                "Clean Extras",
                msg,
                primaryText: "Delete Extras",
                dangerPrimary: true)) return;
        StartEngine("clean", "--path", _settings.install_path, "--apply");
    }

    private bool ShowEpicDialog(string title, string message, string primaryText = "Done",
        bool dangerPrimary = false, bool showCancel = false, string cancelText = "Cancel")
    {
        var dlg = new EpicDialog(title, message, primaryText, dangerPrimary, showCancel, cancelText) { Owner = this };
        return dlg.ShowDialog() == true;
    }

    private void BeginUninstall()
    {
        if (_engine.IsBusy) return;
        if (_gameRunning || IsGameProcessRunning())
        {
            ShowEpicDialog("Uninstall Fortnite",
                "Fortnite is currently running.\n\nClose the game before uninstalling.");
            return;
        }
        string path = _settings.install_path?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(path))
        {
            ShowEpicDialog("Uninstall Fortnite",
                "Install folder is not configured.\n\nOpen Settings to choose the Fortnite install folder.");
            return;
        }
        if (!Directory.Exists(path))
        {
            ShowEpicDialog("Uninstall Fortnite",
                $"Nothing to uninstall.\n\nThe install folder does not exist:\n{path}");
            return;
        }
        if (!LooksLikeFortniteInstall(path))
        {
            ShowEpicDialog("Uninstall Fortnite",
                $"This folder does not look like a Fortnite installation:\n{path}\n\n" +
                "Nothing was deleted. Expected FortniteGame, .egstore, or .fnupdater inside it.");
            return;
        }

        string sizePart = _hasCheck && _selectedBytes > 0
            ? $"{Fmt.BytesShort(_selectedBytes)} of installed files"
            : "the installed game files";
        string confirmMsg =
            $"This permanently deletes {sizePart} from your device. You'll need to download and reinstall Fortnite to play again.\n\n" +
            "Everything inside the Fortnite install folder is removed. Your Epic account, sign-in, and FNUpdater settings are kept.";
        if (!ShowEpicDialog("Uninstall Fortnite?", confirmMsg, "Uninstall", dangerPrimary: true, showCancel: true)) return;

        AppendLog($"Uninstalling Fortnite from: {path}");
        HeroProgressBar.Value = 0;
        HeroProgressBar.Foreground = (Brush)FindResource("DangerRedBrush");
        TxtHeroPercent.Text = "0%";
        TxtHeroCounts.Text = "Removed: 0  •  Remaining: --";
        SetHeroStatus("UNINSTALLING", "DangerRedBrush", "Validating installation folder...");
        StartEngine("uninstall", "--path", path);
    }

    private static bool LooksLikeFortniteInstall(string path) =>
        Directory.Exists(Path.Combine(path, "FortniteGame")) ||
        Directory.Exists(Path.Combine(path, ".egstore")) ||
        Directory.Exists(Path.Combine(path, ".fnupdater"));

    private void BeginList()
    {
        if (_engine.IsBusy) return;
        ResetBrowseView("Loading Live manifest file list from Epic...");
        StartEngine("list", "--path", _settings.install_path);
    }

    private void ResetBrowseView(string countText)
    {
        _manifestFiles = null; _manifestPath = ""; _selectedFile = null;
        GridFiles.ItemsSource = null;
        TxtBrowseCount.Text = countText;
    }

    private void BeginLaunch()
    {
        if (_engine.IsBusy) return;
        BeginCheck(forLaunch: true);
    }

    private void StartLaunchProcess()
    {
        if (_engine.IsBusy) return;
        SetHeroStatus("AUTH", "ToggleBlueBrush", "Verifying account & requesting exchange code...");
        StartEngine("launch", "--path", _settings.install_path, "--locale", _settings.locale, "--exe", _settings.launch_exe);
    }

    private void HandlePostLaunchCheck()
    {
        if (!_gotCheckResult || !_hasCheck) return;

        if (_canLaunch && _needFiles == 0 && _existingFiles == 0)
        {
            AppendLog("Pre-launch check passed. Launching Fortnite...");
            StartLaunchProcess();
            return;
        }

        if (_needFiles > 0)
        {
            AppendLog($"Launch aborted: {_needFiles} missing/outdated file(s) ({Fmt.Bytes(_needBytes)}).");
            if (!_enoughSpace)
            {
                EpicDialog.ShowInfo(this, "Insufficient Disk Space",
                    $"Cannot repair before launch.\nRequired: {Fmt.Bytes(_needBytes)}\nAvailable: {Fmt.Bytes(_freeBytes)}", "OK");
                return;
            }
            string detail = _missingFiles > 0 && _mismatchFiles > 0
                ? $"{_missingFiles} missing and {_mismatchFiles} outdated file(s)"
                : _missingFiles > 0
                    ? $"{_missingFiles} missing file(s)"
                    : $"{_needFiles} outdated file(s)";
            if (EpicDialog.ShowConfirm(
                    this,
                    "Missing or Outdated Files",
                    $"Found {detail} ({Fmt.Bytes(_needBytes)}) before launch.\n\nRepair and download them now?",
                    primaryText: "Repair",
                    cancelText: "Cancel"))
            {
                BeginUpdate(skipConfirm: true);
            }
            return;
        }

        if (_existingFiles > 0)
        {
            AppendLog($"Launch aborted: {_existingFiles} file(s) need SHA1 verification ({Fmt.Bytes(_existingBytes)}).");
            if (EpicDialog.ShowConfirm(
                    this,
                    "Verify Modified Files",
                    $"{_existingFiles} file(s) ({Fmt.Bytes(_existingBytes)}) changed on disk and need SHA1 verification before launch.\n\nVerify them now?",
                    primaryText: "Verify Files",
                    cancelText: "Cancel"))
            {
                BeginUpdate(skipConfirm: true);
            }
            return;
        }

        AppendLog("Launch aborted: installation is not ready to launch.");
        EpicDialog.ShowInfo(this, "Cannot Launch",
            "Game files are incomplete or the Fortnite executable is missing.\n\nClick Update / Verify to repair your installation.",
            "OK");
    }

    private void BeginLogin()
    {
        if (_engine.IsBusy) return;
        var dlg = new LoginWindow(
            retryAction: () => { if (!_engine.IsBusy) StartEngine("login-device"); },
            cancelAction: () => { if (_engine.IsBusy && _engine.Mode == "login-device") _engine.CancelCurrent(); },
            installDir: _settings.install_path)
        { Owner = this };
        _activeLoginWindow = dlg;
        StartEngine("login-device");
        try { dlg.ShowDialog(); }
        finally { _activeLoginWindow = null; }
    }

    private void OnEngineExited(string mode, int exitCode, bool stopped)
    {
        if (!_gotTerminal)
        {
            if (mode == "update" && (stopped || exitCode == 3))
            {
                AppendLog(_freshInstall
                    ? "Install paused. Progress is saved. Click INSTALL to resume."
                    : "Update paused. Progress is saved. Click UPDATE to resume.");
                SetHeroStatus("PAUSED", "WarningAmberBrush", _freshInstall ? "Progress saved. Click INSTALL" : "Progress saved. Click UPDATE");
            }
            else if (mode == "login-device" && (stopped || exitCode == 3))
            {
                AppendLog("Sign-in canceled.");
            }
            else
            {
                AppendLog($"Engine exited without a result (exit code {exitCode}).");
                if (mode == "check") { SetHeroStatus("OFFLINE", "DangerRedBrush", "Check failed (see Logs)"); _hasCheck = false; }
                else if (mode == "update") SetHeroStatus("ERROR", "DangerRedBrush", _freshInstall ? "Install stopped (see Logs)" : "Update stopped (see Logs)");
                else if (mode == "uninstall") SetHeroStatus("ERROR", "DangerRedBrush", "Uninstall stopped (see Logs)");
            }
        }
        else if (mode == "update" && (stopped || exitCode == 3))
        {
            AppendLog(_freshInstall ? "Install paused. Progress is saved." : "Update paused. Progress is saved.");
            SetHeroStatus("PAUSED", "WarningAmberBrush", _freshInstall ? "Progress saved. Click INSTALL" : "Progress saved. Click UPDATE");
        }

        bool launchAfterCheck = mode == "check" && _launchAfterCheck;
        if (launchAfterCheck) _launchAfterCheck = false;

        UpdateUiState();

        if ((mode == "set-tags" || mode == "clean" || mode == "uninstall" || mode == "login" || mode == "login-device") && _gotTerminal)
        {
            _manifestFiles = null; _manifestPath = "";
            BeginCheck();
        }
        else if (mode == "check" && !_gotCheckResult) { _hasCheck = false; UpdateUiState(); }

        if (launchAfterCheck)
        {
            HandlePostLaunchCheck();
            if (_engine.IsBusy) return;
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
                else if (mode == "login-device") _activeLoginWindow?.SetPhase(pm);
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
                _activeLoginWindow?.SetDeviceCodeReady(JStr(e, "url"));
                break;
            case "login_done":
                _gotTerminal = true;
                _account = JStr(e, "account");
                UpdateAvatar();
                AppendLog("Signed in as: " + _account);
                _activeLoginWindow?.CompleteSuccess(_account);
                break;
            case "launch_done":
                _gotTerminal = true;
                string exe = JStr(e, "exe_name");
                long pid = JLong(e, "pid");
                bool dry = JBool(e, "dry_run");
                SetHeroStatus(dry ? "ONLINE" : "RUNNING", "OnlineGreenBrush",
                    dry ? $"Dry-run OK ({exe})" : $"Launched {exe} (PID {pid})");
                if (!dry)
                {
                    _gameRunning = true;
                    UpdateUiState();
                }
                break;
            case "manifest":
                _gotTerminal = true;
                ApplyManifest(e);
                break;
            case "clean_done":
                _gotTerminal = true;
                long rem = JLong(e, "removed_files"), remB = JLong(e, "removed_bytes"), fail = JLong(e, "failed_files");
                AppendLog($"Cleanup complete: removed {rem} optional files ({Fmt.Bytes(remB)})" + (fail > 0 ? $", failed: {fail}" : ""));
                _extrasFiles = 0; _extrasBytes = 0;
                EpicDialog.ShowInfo(this, "Cleanup Complete",
                    $"Removed {rem} optional files ({Fmt.Bytes(remB)})." +
                    (fail > 0 ? $"\nFailed: {fail}" : "") + "\n\n.egstore and .fnupdater were left untouched.",
                    "Done");
                break;
            case "uninstall_done":
                _gotTerminal = true;
                ApplyUninstallDone(e);
                break;
            case "verify":
                _verifyMatched = JLong(e, "matched"); _verifyBad = JLong(e, "bad");
                _verifyMissing = JLong(e, "missing"); _verifyMismatch = JLong(e, "mismatch");
                _verifyRemaining = JLong(e, "remaining");
                UpdateVerifyStats();
                break;
            case "plan":
                if (mode != "download-file")
                    TxtHeroDetail.Text = $"{JLong(e, "files")} files ({Fmt.Bytes(JLong(e, "bytes"))})";
                break;
            case "file_start":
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
                if (mode == "download-file") ApplyFileDone(e); else ApplyUpdateDone(e);
                break;
            case "error":
                _gotTerminal = true;
                string err = JStr(e, "message");
                AppendLog("✗ Error: " + err);
                if (mode == "list") TxtBrowseCount.Text = "Failed to load manifest (see Logs).";
                else if (mode == "login-device" && _activeLoginWindow != null)
                {
                    _activeLoginWindow.SetError(err);
                    break;
                }
                else if (mode == "uninstall")
                {
                    SetHeroStatus("ERROR", "DangerRedBrush", "Uninstall failed (see Logs)");
                    ShowEpicDialog("Uninstall Fortnite", err);
                    break;
                }
                else if (err.Contains("Sign in", StringComparison.OrdinalIgnoreCase)
                    || err.Contains("Epic session", StringComparison.OrdinalIgnoreCase))
                {
                    ApplySignedOutState();
                    if (EpicDialog.ShowConfirm(this, "Sign In Required", err, primaryText: "Sign In", cancelText: "Later"))
                        BeginLogin();
                    break;
                }
                else SetHeroStatus("ERROR", "DangerRedBrush", "Operation failed (see Logs)");
                EpicDialog.ShowInfo(this, "Error", err, "OK");
                break;
            case "cancelled":
                _gotTerminal = true;
                AppendLog(mode == "uninstall"
                    ? "Uninstall canceled. Remaining files were left in place."
                    : JStr(e, "message"));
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
        _totalManifestFiles = JLong(e, "total_manifest_files");
        _freshInstall = _needFiles > 0 && _existingFiles == 0 && _carriedFiles == 0;
        _tagsCount = (int)JLong(e, "tags_count");
        _latestVersion = JStr(e, "version"); _installedVersion = JStr(e, "installed_version");
        _account = JStr(e, "account");

        LoadTagsAndComponents(e, "available_tags");
        _verifyMatched = _verifyBad = _verifyMissing = _verifyMismatch = _verifyRemaining = 0;

        string sv = Fmt.ShortenBuild(_latestVersion);
        string sc = Fmt.ShortenBuildCompact(_latestVersion);
        TxtHeroSub.ToolTip = $"Build {sv}";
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
        StatBad.Foreground = (Brush)FindResource("TextPrimaryBrush");
        StatMissing.Foreground = (Brush)FindResource((_missingFiles + _mismatchFiles) > 0 ? "WarningAmberBrush" : "TextPrimaryBrush");

        if (_upToDate)
        {
            HeroProgressBar.Value = 100; HeroProgressBar.Foreground = (Brush)FindResource("CtaPrimaryBrush"); TxtHeroPercent.Text = "100%";
            SetHeroStatus("ONLINE", "OnlineGreenBrush", "All selected files are up to date");
            TxtHeroCounts.Text = $"Build {sc}  •  {_selectedFiles} files  •  {_extrasFiles} extras";
        }
        else if (!_enoughSpace)
        {
            HeroProgressBar.Value = 0; HeroProgressBar.Foreground = (Brush)FindResource("DangerRedBrush"); TxtHeroPercent.Text = "0%";
            SetHeroStatus("LOW SPACE", "DangerRedBrush", $"Need {Fmt.BytesShort(_needBytes)}, free {Fmt.BytesShort(_freeBytes)}");
            TxtHeroCounts.Text = $"Need: {_needFiles}  •  Verify: {_existingFiles}  •  Extras: {_extrasFiles}";
        }
        else if (_needFiles > 0 && _freshInstall)
        {
            HeroProgressBar.Value = 0; HeroProgressBar.Foreground = (Brush)FindResource("WarningAmberBrush"); TxtHeroPercent.Text = "0%";
            SetHeroStatus("INSTALL", "WarningAmberBrush", $"Download {_needFiles} files ({Fmt.BytesShort(_needBytes)})");
            TxtHeroCounts.Text = $"Download: {_needFiles} files  •  {Fmt.BytesShort(_needBytes)}";
        }
        else if (_needFiles > 0)
        {
            HeroProgressBar.Value = 0; HeroProgressBar.Foreground = (Brush)FindResource("WarningAmberBrush"); TxtHeroPercent.Text = "0%";
            SetHeroStatus("UPDATE", "WarningAmberBrush", $"Download {_needFiles} files ({Fmt.BytesShort(_needBytes)})");
            TxtHeroCounts.Text = $"Need: {_needFiles}  •  Verify: {_existingFiles}  •  Extras: {_extrasFiles}";
        }
        else if (_existingFiles > 0)
        {
            HeroProgressBar.Value = 0;
            HeroProgressBar.Foreground = (Brush)FindResource(_canLaunch ? "CtaPrimaryBrush" : "ToggleBlueBrush");
            TxtHeroPercent.Text = "0%";
            SetHeroStatus(_canLaunch ? "ONLINE" : "VERIFY", _canLaunch ? "OnlineGreenBrush" : "ToggleBlueBrush",
                _canLaunch ? $"Ready to launch ({_existingFiles} to verify)" : $"{_existingFiles} files pending SHA1");
            TxtHeroCounts.Text = $"Build {sc}  •  {_selectedFiles} files  •  {_extrasFiles} extras";
        }
        else
        {
            HeroProgressBar.Value = 0; HeroProgressBar.Foreground = (Brush)FindResource("CtaPrimaryBrush"); TxtHeroPercent.Text = "0%";
            SetHeroStatus("READY", "OnlineGreenBrush", "Ready to launch");
            TxtHeroCounts.Text = $"Build {sc}  •  {_selectedFiles} files  •  {_extrasFiles} extras";
        }
        UpdateUiState();
    }

    private void ApplyUpdateDone(JsonElement e)
    {
        HeroProgressBar.Value = 100; HeroProgressBar.Foreground = (Brush)FindResource("CtaPrimaryBrush"); TxtHeroPercent.Text = "100%";
        string ver = JStr(e, "version");
        bool installedFresh = _freshInstall;
        _freshInstall = false;
        _installedVersion = ver; _upToDate = _hasCheck = _canLaunch = true;
        _needFiles = _needBytes = _existingFiles = _existingBytes = 0;
        long dl = JLong(e, "files_downloaded"), dlB = JLong(e, "bytes_downloaded");
        long vm = JLong(e, "verify_matched"), vb = JLong(e, "verify_bad");
        long xr = JLong(e, "extras_removed"), xb = JLong(e, "extras_bytes");
        double secs = JDouble(e, "seconds");
        if (xr > 0) { _extrasFiles = 0; _extrasBytes = 0; }
        _verifyMatched = vm; _verifyBad = vb; _verifyRemaining = 0;

        SetHeroStatus("ONLINE", "OnlineGreenBrush", installedFresh ? $"Installed ({secs:0.0}s)" : $"Up to date ({secs:0.0}s)");
        TxtHeroSub.ToolTip = $"Build {Fmt.ShortenBuild(ver)}";
        TxtHeroSub.Text = $"Build {Fmt.ShortenBuildCompact(ver)}  •  {_selectedFiles} files";
        TxtHeroCounts.Text = "";
        StatMatched.Text = vm.ToString(); StatBad.Text = vb.ToString(); StatMissing.Text = "0"; StatExtras.Text = _extrasFiles.ToString();
        _manifestFiles = null; _manifestPath = "";
        AppendLog(installedFresh
            ? $"Install complete: {ver} ({dl} downloaded, {vm} verified, {vb} repaired, {xr} cleaned)."
            : $"Update complete: {ver} ({dl} downloaded, {vm} verified, {vb} repaired, {xr} cleaned).");
        string body = installedFresh
            ? dl > 0
                ? $"Fortnite installed:\n{ver}\n\nDownloaded {dl} files ({Fmt.Bytes(dlB)})."
                : $"Fortnite installed:\n{ver}\n\nAll {vm} files passed SHA1 verification."
            : dl > 0
                ? $"Fortnite updated to:\n{ver}\n\nDownloaded {dl} files ({Fmt.Bytes(dlB)})."
                : $"All {vm} existing files passed SHA1 verification.\nNo downloads needed.";
        if (xr > 0) body += $"\nRemoved {xr} unused optional files ({Fmt.Bytes(xb)}).";
        EpicDialog.ShowInfo(this, installedFresh ? "Install Complete" : "Update Complete", body, "Done");
        UpdateUiState();
    }

    private void ApplyUninstallDone(JsonElement e)
    {
        long removed = JLong(e, "removed_files"), removedBytes = JLong(e, "removed_bytes");
        long failed = JLong(e, "failed_files");
        bool folderRemoved = JBool(e, "folder_removed");

        _hasCheck = _upToDate = _canLaunch = _freshInstall = false;
        _needFiles = _needBytes = _existingFiles = _existingBytes = 0;
        _selectedFiles = _selectedBytes = 0;
        _extrasFiles = _extrasBytes = 0;
        _carriedFiles = _missingFiles = _mismatchFiles = 0;
        _installedVersion = "";
        ResetBrowseView("Click Refresh List to load the Live Fortnite manifest.");

        HeroProgressBar.Value = 100;
        HeroProgressBar.Foreground = (Brush)FindResource("DangerRedBrush");
        TxtHeroPercent.Text = "100%";
        TxtHeroSub.Text = "Not installed on this PC";
        TxtHeroCounts.Text = "";
        string detail = failed > 0
            ? $"{failed} items could not be removed"
            : folderRemoved ? "Fortnite was uninstalled" : "Install folder could not be fully removed";
        SetHeroStatus("NOT INSTALLED", "DangerRedBrush", detail);
        StatMatched.Text = "0"; StatBad.Text = "0"; StatMissing.Text = "-"; StatExtras.Text = "0";
        StatBad.Foreground = (Brush)FindResource("TextPrimaryBrush");
        StatMissing.Foreground = (Brush)FindResource("TextPrimaryBrush");
        UpdateUiState();

        AppendLog($"Uninstall complete: removed {removed} files ({Fmt.Bytes(removedBytes)})" +
                  (failed > 0 ? $", failed: {failed}" : "") +
                  (folderRemoved ? "" : ", install folder not fully removed") +
                  $" in {JDouble(e, "seconds"):0.0}s.");

        bool clean = failed == 0 && folderRemoved;
        string keptLine = "Your Epic account, sign-in, and FNUpdater settings were kept.";
        string body = clean
            ? $"Fortnite was uninstalled.\n\nRemoved {removed} files ({Fmt.Bytes(removedBytes)}) from:\n{_settings.install_path}\n\n{keptLine}"
            : failed > 0
                ? $"Removed {removed} files ({Fmt.Bytes(removedBytes)}) from:\n{_settings.install_path}\n\n" +
                  $"{failed} items could not be removed. Close any app using this folder, then delete it manually.\n\n{keptLine}"
                : $"Removed {removed} files ({Fmt.Bytes(removedBytes)}) from:\n{_settings.install_path}\n\n" +
                  $"Some empty folders could not be removed. Close any app using this folder, then delete it manually.\n\n{keptLine}";
        ShowEpicDialog(clean ? "Uninstall Complete" : "Uninstall Incomplete", body);
    }

    private void ApplyFileDone(JsonElement e)
    {
        string file = JStr(e, "file");
        bool already = JBool(e, "already_present");
        long size = JLong(e, "size");
        string msg = already ? $"Already intact (SHA1 matched): {file}" : $"Downloaded & verified ✓ ({Fmt.Bytes(size)}): {file}";
        AppendLog(msg);
        if (_manifestFiles != null)
        {
            var mf = _manifestFiles.FirstOrDefault(x => x.Name == file);
            if (mf != null) mf.OnDisk = true;
            ApplyFileFilter();
        }
        EpicDialog.ShowInfo(this, "Download Complete", msg, "Done");
    }

    private void ApplyProgress(JsonElement e, string mode)
    {
        double pct = JDouble(e, "percent");
        long done = JLong(e, "done"), total = JLong(e, "total");
        double speed = JDouble(e, "speed");
        long fd = JLong(e, "files_done"), ft = JLong(e, "files_total");
        string phase = JStr(e, "phase");
        string eta = Fmt.Eta(speed, total, done);

        if (mode == "download-file")
        {
            PushDownloadTelemetry("download", pct, done, total, speed, 0, 1);
            return;
        }
        PushDownloadTelemetry(phase, pct, done, total, speed, fd, ft);
        if (mode == "uninstall")
        {
            HeroProgressBar.Value = pct;
            HeroCtaBar.Value = pct;
            HeroCtaBar.Foreground = (Brush)FindResource("DangerRedBrush");
            TxtHeroCtaProgress.Text = $"UNINSTALLING {pct:0}%";
            TxtHeroCtaProgress.Foreground = Brushes.White;
            TxtHeroPercent.Text = $"{pct:0.0}%";
            SetHeroStatus("UNINSTALLING", "DangerRedBrush", $"{Fmt.BytesShort(done)} / {Fmt.BytesShort(total)}");
            TxtHeroSub.Text = $"{Fmt.BytesShort(done)} / {Fmt.BytesShort(total)}";
            return;
        }
        HeroProgressBar.Value = pct;
        HeroCtaBar.Value = pct;
        TxtHeroPercent.Text = $"{pct:0.0}%";
        if (phase == "verify")
        {
            HeroCtaBar.Foreground = (Brush)FindResource("ToggleBlueBrush");
            TxtHeroCtaProgress.Text = $"VERIFYING {pct:0}%";
            TxtHeroCtaProgress.Foreground = pct >= 55 ? (Brush)FindResource("CtaInkBrush") : Brushes.White;
            _verifyMatched = JLong(e, "matched"); _verifyBad = JLong(e, "bad");
            SetHeroStatus("VERIFYING", "ToggleBlueBrush", $"{fd} / {ft} files");
            TxtHeroSub.Text = $"Verifying {fd} / {ft} files";
            UpdateVerifyStats(updateHeroLine: false);
        }
        else
        {
            HeroCtaBar.Foreground = (Brush)FindResource("CtaPrimaryBrush");
            string verb = _freshInstall ? "INSTALLING" : "UPDATING";
            TxtHeroCtaProgress.Text = $"{verb} {pct:0}%";
            TxtHeroCtaProgress.Foreground = pct >= 55 ? (Brush)FindResource("CtaInkBrush") : Brushes.White;
            string etaPart = !string.IsNullOrEmpty(eta) && eta != "--" ? $"  •  {eta} left" : "";
            SetHeroStatus(verb, "CtaPrimaryBrush", $"{Fmt.BytesShort(done)} / {Fmt.BytesShort(total)}");
            TxtHeroSub.Text = $"{Fmt.BytesShort(done)} / {Fmt.BytesShort(total)}  •  {Fmt.BytesShort(speed)}/s{etaPart}";
        }
    }

    private void UpdateVerifyStats(bool updateHeroLine = true)
    {
        if (updateHeroLine)
            TxtHeroCounts.Text = _verifyRemaining == 1 ? "1 file left to verify" : $"{_verifyRemaining} files left to verify";
        StatMatched.Text = _verifyMatched.ToString();
        StatBad.Text = _verifyBad.ToString();
        StatBad.Foreground = (Brush)FindResource(_verifyBad > 0 ? "DangerRedBrush" : "TextPrimaryBrush");
        StatMissing.Text = (_verifyMissing + _verifyMismatch).ToString();
        StatMissing.Foreground = (Brush)FindResource((_verifyMissing + _verifyMismatch) > 0 ? "WarningAmberBrush" : "TextPrimaryBrush");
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

    private void ComponentToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_compUpdating || sender is not FrameworkElement fe || fe.Tag is not ComponentItem comp || comp.Required) return;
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

    private void BtnCompReset_Click(object sender, RoutedEventArgs e)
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

    private void BtnCompApply_Click(object sender, RoutedEventArgs e)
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
        TxtCompDirty.Text = _compDirty
            ? "Unsaved changes. Click Apply Changes to update."
            : "";
        TxtCompDirty.Foreground = (Brush)FindResource(_compDirty ? "WarningAmberBrush" : "TextMutedBrush");
        BtnCompApply.IsEnabled = !_engine.IsBusy && _compDirty && _pendingTags.Count > 0;
        BtnCompReset.IsEnabled = !_engine.IsBusy && _components.Count > 0;
    }

    private void TagFilter_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) ApplyTagFilter(); }
    private void RawTagCheck_Click(object sender, RoutedEventArgs e) => UpdateTagsFooter();
    private void BtnTagsReset_Click(object sender, RoutedEventArgs e) { foreach (var t in _allTags) t.IsChecked = t.Default; UpdateTagsFooter(); }
    private void BtnTagsAll_Click(object sender, RoutedEventArgs e) { foreach (var t in _allTags) t.IsChecked = true; UpdateTagsFooter(); }

    private void BtnTagsApply_Click(object sender, RoutedEventArgs e)
    {
        var sel = _allTags.Where(t => t.IsChecked).Select(t => t.Tag).ToList();
        if (sel.Count == 0) { EpicDialog.ShowInfo(this, "Tags", "Select at least one tag.", "OK"); return; }
        StartEngine("set-tags", "--tags", string.Join(",", sel));
    }

    private void ApplyTagFilter()
    {
        string q = TxtTagSearch.Text.Trim();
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
        TxtTagsSummary.Foreground = (Brush)FindResource(dirty ? "WarningAmberBrush" : "TextPrimaryBrush");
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
        CboTagFilter.Items.Clear(); _cboTagValues.Clear();
        int valid = _manifestTags.Count(t => !string.IsNullOrEmpty(t.Tag) && t.Files > 0);
        CboTagFilter.Items.Add($"All Tags ({valid})");
        foreach (var t in _manifestTags.Where(t => !string.IsNullOrEmpty(t.Tag) && t.Files > 0))
        {
            _cboTagValues.Add(t.Tag);
            CboTagFilter.Items.Add($"{t.Tag} ({t.Files})");
        }
        CboTagFilter.SelectedIndex = 0;
        _suppressFilter = false;
        ApplyFileFilter();
    }

    private void FileFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_suppressFilter) ApplyFileFilter();
    }

    private void ApplyFileFilter()
    {
        if (_manifestFiles == null) { GridFiles.ItemsSource = null; return; }
        string q = TxtFileSearch.Text.Trim();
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

    private void GridFiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _selectedFile = GridFiles.SelectedItem as ManifestFileItem;
        UpdateUiState();
    }

    private void SetHeroStatus(string badge, string brushKey, string detail)
    {
        var br = (Brush)FindResource(brushKey);
        TxtHeroStatus.Text = badge;
        TxtHeroStatus.Foreground = br;
        HeroStatusDot.Fill = br;
        TxtHeroDetail.Text = detail;
    }

    private void UpdateAvatar()
    {
        AvatarInitialsText = Fmt.GetInitials(_account);
        bool online = !string.IsNullOrEmpty(_account);
        AvatarStatusBrush = (Brush)FindResource(online ? "OnlineGreenBrush" : "TextDisabledBrush");
        if (online)
        {
            TryShowInstantActiveAvatar();
            _ = RefreshActiveAvatarAsync();
        }
        else
        {
            AvatarImageSource = null;
            AvatarImageVisibility = Visibility.Collapsed;
        }
    }

    private void TryShowInstantActiveAvatar()
    {
        try
        {
            string? activeId = AvatarCacheService.GetActiveAccountId();
            var bmp = string.IsNullOrEmpty(activeId) ? null : AvatarCacheService.LoadCached(activeId, 64);
            if (bmp != null)
            {
                AvatarImageSource = bmp;
                AvatarImageVisibility = Visibility.Visible;
            }
        }
        catch { }
    }

    private async Task RefreshActiveAvatarAsync()
    {
        try
        {
            var (bmp, _) = await AvatarCacheService.RefreshAsync("", _settings.install_path, 64);
            if (bmp == null) return;
            await Dispatcher.InvokeAsync(() =>
            {
                AvatarImageSource = bmp;
                AvatarImageVisibility = Visibility.Visible;
            });
        }
        catch { }
    }

    private void UpdateUiState()
    {
        bool idle = !_engine.IsBusy;
        BtnTopSettings.IsEnabled = idle;
        BtnAvatar.IsEnabled = true;
        BtnReloadList.IsEnabled = idle;
        UpdateComponentsFooter();
        UpdateTagsFooter();

        bool activeProgressCta = _engine.IsBusy && (_engine.Mode == "update" || _engine.Mode == "uninstall");
        HeroIdleCta.Visibility = activeProgressCta ? Visibility.Collapsed : Visibility.Visible;
        HeroActiveCta.Visibility = activeProgressCta ? Visibility.Visible : Visibility.Collapsed;
        if (!activeProgressCta) HeroCtaBar.Value = 0;

        if (activeProgressCta)
        {
            if (HeroCtaBar.Value <= 0)
            {
                HeroCtaBar.Foreground = (Brush)FindResource(_engine.Mode == "uninstall" ? "DangerRedBrush" : "CtaPrimaryBrush");
                TxtHeroCtaProgress.Text = _engine.Mode == "uninstall"
                    ? "UNINSTALLING..."
                    : (_freshInstall ? "INSTALLING..." : "UPDATING...");
                TxtHeroCtaProgress.Foreground = Brushes.White;
            }
        }
        else if (_engine.IsBusy)
        {
            BtnPrimary.Content = _engine.Mode == "check"
                ? (_launchAfterCheck ? "VERIFYING..." : "CHECKING...")
                : (_engine.Mode == "launch" ? "LAUNCHING..." : "WORKING...");
            BtnPrimary.Background = (Brush)FindResource("CtaPrimaryBrush");
            BtnPrimary.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimaryGear.Background = (Brush)FindResource("CtaGearBrush");
            BtnPrimaryGearIcon.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimary.IsEnabled = false;
        }
        else if (_gameRunning)
        {
            BtnPrimary.Content = "RUNNING";
            BtnPrimary.Background = (Brush)FindResource("OnlineGreenBrush");
            BtnPrimary.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimaryGear.Background = (Brush)FindResource("OnlineGreenBrush");
            BtnPrimaryGearIcon.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimary.IsEnabled = false;
        }
        else if (!_hasCheck)
        {
            BtnPrimary.Content = string.IsNullOrWhiteSpace(_account) ? "SIGN IN" : "CHECK NOW";
            BtnPrimary.Background = (Brush)FindResource("CtaPrimaryBrush");
            BtnPrimary.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimaryGear.Background = (Brush)FindResource("CtaGearBrush");
            BtnPrimaryGearIcon.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimary.IsEnabled = true;
        }
        else if (_canLaunch && _needFiles == 0)
        {
            BtnPrimary.Content = "LAUNCH";
            BtnPrimary.Background = (Brush)FindResource("CtaPrimaryBrush");
            BtnPrimary.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimaryGear.Background = (Brush)FindResource("CtaGearBrush");
            BtnPrimaryGearIcon.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimary.IsEnabled = true;
        }
        else if (_upToDate)
        {
            BtnPrimary.Content = "UP TO DATE";
            BtnPrimary.Background = (Brush)FindResource("CtaPrimaryBrush");
            BtnPrimary.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimaryGear.Background = (Brush)FindResource("CtaGearBrush");
            BtnPrimaryGearIcon.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimary.IsEnabled = true;
        }
        else if (!_enoughSpace)
        {
            BtnPrimary.Content = "LOW SPACE";
            BtnPrimary.Foreground = (Brush)FindResource("TextDisabledBrush");
            BtnPrimaryGearIcon.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimary.IsEnabled = false;
        }
        else if (_needFiles > 0)
        {
            BtnPrimary.Content = _freshInstall ? "INSTALL" : "UPDATE";
            BtnPrimary.Background = (Brush)FindResource("CtaPrimaryBrush");
            BtnPrimary.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimaryGear.Background = (Brush)FindResource("CtaGearBrush");
            BtnPrimaryGearIcon.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimary.IsEnabled = true;
        }
        else
        {
            BtnPrimary.Content = "VERIFY FILES";
            BtnPrimary.Background = (Brush)FindResource("CtaPrimaryBrush");
            BtnPrimary.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimaryGear.Background = (Brush)FindResource("CtaGearBrush");
            BtnPrimaryGearIcon.Foreground = (Brush)FindResource("CtaInkBrush");
            BtnPrimary.IsEnabled = true;
        }

        HeroProgressSection.Visibility = Visibility.Collapsed;
        StageLoadBar.Visibility = _engine.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        SyncDownloadsDrawer();
    }

    private const int MaxLogChars = 180_000;
    private const int TrimLogChars = 60_000;

    private void AppendLog(string line)
    {
        if (string.IsNullOrEmpty(line)) return;
        TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        if (TxtLog.Text.Length > MaxLogChars)
        {
            string text = TxtLog.Text;
            int cut = text.IndexOf('\n', TrimLogChars);
            TxtLog.Text = cut >= 0 && cut + 1 < text.Length ? text[(cut + 1)..] : text[TrimLogChars..];
        }
        TxtLog.ScrollToEnd();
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
}
