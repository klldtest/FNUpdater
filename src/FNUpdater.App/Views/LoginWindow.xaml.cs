using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace FNUpdater;

public partial class LoginWindow : Window
{
    private readonly Action _retryAction;
    private readonly Action _cancelAction;
    private readonly string _installDir;
    private string _verifyUrl = "";
    private bool _autoOpened;
    private bool _completed;
    private DispatcherTimer? _copyTimer;

    public LoginWindow(Action retryAction, Action cancelAction, string installDir = "")
    {
        InitializeComponent();
        _retryAction = retryAction;
        _cancelAction = cancelAction;
        _installDir = installDir ?? "";
        Loaded += (_, _) =>
        {
            PlayEntrance();
            _ = LoadLiveArtAsync();
        };
        Closing += (_, _) =>
        {
            _copyTimer?.Stop();
            if (!_completed) _cancelAction();
        };
    }

    private async Task LoadLiveArtAsync()
    {
        try
        {
            var bmp = await LiveBackgroundService.LoadCachedLoginArtAsync();
            if (bmp == null)
            {
                bmp = await LiveBackgroundService.SyncLoginArtAsync(_installDir);
            }
            if (bmp != null && IsLoaded)
            {
                ArtBrush.ImageSource = bmp;
                ArtLayer.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
            }
        }
        catch { }
    }

    private void PlayEntrance()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootHost.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
        RootShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    public void SetDeviceCodeReady(string url)
    {
        _verifyUrl = url;
        TxtUrl.Text = url;
        TxtUrl.ToolTip = url;
        BtnOpenBrowser.IsEnabled = true;
        BtnCopyLink.IsEnabled = true;
        ErrorBox.Visibility = Visibility.Collapsed;
        BtnRetry.Visibility = Visibility.Collapsed;
        StatusRow.Visibility = Visibility.Visible;
        WaitRing.IsIndeterminate = true;
        TxtStatus.Text = "Waiting for you to click Confirm in the browser...";

        if (!_autoOpened)
        {
            _autoOpened = true;
            OpenUrlInBrowser();
        }
    }

    public void SetPhase(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            TxtStatus.Text = message;
    }

    public void SetError(string message)
    {
        StatusRow.Visibility = Visibility.Collapsed;
        ErrorBox.Visibility = Visibility.Visible;
        TxtError.Text = message;
        BtnRetry.Visibility = Visibility.Visible;
    }

    public void CompleteSuccess(string account)
    {
        _completed = true;
        ErrorBox.Visibility = Visibility.Collapsed;
        StatusRow.Visibility = Visibility.Visible;
        WaitRing.Visibility = Visibility.Collapsed;
        TxtStatus.Text = $"Signed in as {account}.";
        DialogResult = true;
        Close();
    }

    public void ResetForRetry()
    {
        _autoOpened = false;
        _verifyUrl = "";
        TxtUrl.Text = "Requesting link from Epic...";
        BtnOpenBrowser.IsEnabled = false;
        BtnCopyLink.IsEnabled = false;
        ErrorBox.Visibility = Visibility.Collapsed;
        BtnRetry.Visibility = Visibility.Collapsed;
        StatusRow.Visibility = Visibility.Visible;
        WaitRing.Visibility = Visibility.Visible;
        WaitRing.IsIndeterminate = true;
        TxtStatus.Text = "Requesting Epic login link...";
        _retryAction();
    }

    private void OpenUrlInBrowser()
    {
        if (!IsAllowedLoginUrl(_verifyUrl)) return;
        try { Process.Start(new ProcessStartInfo { FileName = _verifyUrl, UseShellExecute = true }); }
        catch { }
    }

    private static bool IsAllowedLoginUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        string host = uri.Host;
        return string.Equals(host, "epicgames.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".epicgames.com", StringComparison.OrdinalIgnoreCase);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; DialogResult = false; Close(); }
    }

    private void BtnOpenBrowser_Click(object sender, RoutedEventArgs e) => OpenUrlInBrowser();

    private void BtnCopyLink_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_verifyUrl)) return;
        Clipboard.SetText(_verifyUrl);
        BtnCopyLink.Content = "Copied";
        _copyTimer?.Stop();
        _copyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _copyTimer.Tick += (_, _) =>
        {
            _copyTimer.Stop();
            BtnCopyLink.Content = "Copy Link";
        };
        _copyTimer.Start();
    }

    private void BtnRetry_Click(object sender, RoutedEventArgs e) => ResetForRetry();
    private void BtnCancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }
}
