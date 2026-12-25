using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FNUpdater;

public partial class EpicDialog : Window
{
    private readonly bool _showCancel;

    public EpicDialog(
        string title,
        string message,
        string primaryText = "Done",
        bool dangerPrimary = false,
        bool showCancel = false,
        string cancelText = "Cancel")
    {
        InitializeComponent();
        Title = title;
        TxtTitle.Text = title;
        TxtBody.Text = message;
        BtnPrimary.Content = primaryText;
        BtnPrimary.Style = (Style)FindResource(dangerPrimary ? "DialogDangerBtn" : "DialogPrimaryBtn");
        BtnCancel.Content = cancelText;
        BtnCancel.Visibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        _showCancel = showCancel;
        Loaded += (_, _) => PlayEntrance();
    }

    private void PlayEntrance()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RootHost.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
        RootShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        (_showCancel ? BtnCancel : BtnPrimary).Focus();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    public static void ShowInfo(Window? owner, string title, string message, string primaryText = "OK")
    {
        var dlg = new EpicDialog(title, message, primaryText, dangerPrimary: false, showCancel: false);
        if (owner != null)
        {
            dlg.Owner = owner;
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.ShowInTaskbar = true;
        }
        dlg.ShowDialog();
    }

    public static bool ShowConfirm(
        Window? owner,
        string title,
        string message,
        string primaryText = "Continue",
        bool dangerPrimary = false,
        string cancelText = "Cancel")
    {
        var dlg = new EpicDialog(title, message, primaryText, dangerPrimary, showCancel: true, cancelText);
        if (owner != null)
        {
            dlg.Owner = owner;
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dlg.ShowInTaskbar = true;
        }
        return dlg.ShowDialog() == true;
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();
    private void BtnPrimary_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
