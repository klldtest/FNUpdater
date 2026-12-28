using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace FNUpdater;

public sealed partial class LoginWindow : Window
{
    private readonly Action _retryAction;
    private readonly Action _cancelAction;
    private readonly string _installDir;
    private string _verifyUrl = "";
    private bool _autoOpened;
    private bool _completed;

    public bool SignedIn { get; private set; }

    public LoginWindow() : this(() => { }, () => { }, "") { }

    public LoginWindow(Action retryAction, Action cancelAction, string installDir = "")
    {
        InitializeComponent();
        if (OperatingSystem.IsLinux() && Content is Border rootBd)
        {
            rootBd.Margin = new Thickness(0);
            rootBd.BoxShadow = default;
        }
        _retryAction = retryAction;
        _cancelAction = cancelAction;
        _installDir = installDir ?? "";
        Opened += (_, _) =>
        {
            UiAnim.FadeIn(Content as Visual);
            _ = LoadArtAsync();
        };
        Closing += (_, _) => { if (!_completed) _cancelAction(); };
    }

    private async Task LoadArtAsync()
    {
        try
        {
            var bmp = await KeyArt.LoadLoginAsync() ?? await KeyArt.SyncLoginAsync(_installDir);
            if (bmp != null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    ArtLayer.Background = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
                    ArtLayer.Opacity = 1;
                });
            }
        }
        catch { }
    }

    public void SetDeviceCodeReady(string url)
    {
        _verifyUrl = url;
        TxtUrl.Text = url;
        ToolTip.SetTip(TxtUrl, url);
        BtnOpenBrowser.IsEnabled = true;
        BtnCopyLink.IsEnabled = true;
        ErrorBox.IsVisible = false;
        BtnRetry.IsVisible = false;
        StatusRow.IsVisible = true;
        WaitRing.IsVisible = true;
        TxtStatus.Text = "Waiting for you to click Confirm in the browser...";

        if (!_autoOpened)
        {
            _autoOpened = true;
            OpenBrowser();
        }
    }

    public void SetPhase(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            TxtStatus.Text = message;
    }

    public void SetError(string message)
    {
        StatusRow.IsVisible = false;
        ErrorBox.IsVisible = true;
        TxtError.Text = message;
        BtnRetry.IsVisible = true;
    }

    public void CompleteSuccess(string account)
    {
        _completed = true;
        SignedIn = true;
        ErrorBox.IsVisible = false;
        StatusRow.IsVisible = true;
        WaitRing.IsVisible = false;
        TxtStatus.Text = $"Signed in as {account}.";
        Close();
    }

    public void ResetForRetry()
    {
        _autoOpened = false;
        _verifyUrl = "";
        TxtUrl.Text = "Requesting link from Epic...";
        BtnOpenBrowser.IsEnabled = false;
        BtnCopyLink.IsEnabled = false;
        ErrorBox.IsVisible = false;
        BtnRetry.IsVisible = false;
        StatusRow.IsVisible = true;
        WaitRing.IsVisible = true;
        TxtStatus.Text = "Requesting Epic login link...";
        _retryAction();
    }

    private void OpenBrowser()
    {
        if (!IsAllowedUrl(_verifyUrl)) return;
        try
        {
            if (OperatingSystem.IsLinux())
                Process.Start(new ProcessStartInfo("xdg-open", _verifyUrl) { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo { FileName = _verifyUrl, UseShellExecute = true });
        }
        catch { }
    }

    private static bool IsAllowedUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        string host = uri.Host;
        return string.Equals(host, "epicgames.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".epicgames.com", StringComparison.OrdinalIgnoreCase);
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

    private void BtnOpenBrowser_Click(object? sender, RoutedEventArgs e) => OpenBrowser();

    private async void BtnCopyLink_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_verifyUrl)) return;
        var clip = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clip != null)
        {
            await clip.SetTextAsync(_verifyUrl);
            BtnCopyLink.Content = "Copied";
            await Task.Delay(1500);
            BtnCopyLink.Content = "Copy Link";
        }
    }

    private void BtnRetry_Click(object? sender, RoutedEventArgs e) => ResetForRetry();
    private void BtnCancel_Click(object? sender, RoutedEventArgs e) => Close();
}
