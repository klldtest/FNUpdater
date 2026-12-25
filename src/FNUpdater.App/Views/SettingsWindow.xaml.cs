using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace FNUpdater;

public partial class SettingsWindow : Window
{
    private readonly string[] _locales = { "en", "ar", "de", "fr", "es", "es-419", "it", "pl", "ru", "zh-CN" };
    public AppSettings ResultSettings { get; private set; }

    public SettingsWindow(AppSettings current)
    {
        InitializeComponent();
        ResultSettings = new AppSettings
        {
            install_path = current.install_path,
            workers = current.workers,
            clean_extras = current.clean_extras,
            locale = current.locale,
            launch_exe = current.launch_exe,
        };

        TxtPath.Text = current.install_path;
        NumWorkers.Value = Math.Clamp(current.workers, 1, 32);
        CboLocale.ItemsSource = _locales;
        int li = Array.FindIndex(_locales, x => string.Equals(x, current.locale, StringComparison.OrdinalIgnoreCase));
        CboLocale.SelectedIndex = li >= 0 ? li : 0;

        CboExe.SelectedIndex = current.launch_exe switch
        {
            "FortniteBootstrapper.exe" => 1,
            "FortniteLauncher.exe" => 2,
            "FortniteClient-Win64-Shipping_EAC_EOS.exe" => 3,
            _ => 0,
        };
        ChkClean.IsChecked = current.clean_extras;
        Loaded += (_, _) => PlayEntrance();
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

    private void BtnBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select Fortnite Windows installation folder" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            TxtPath.Text = dlg.FolderName;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; DialogResult = false; Close(); }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) { DialogResult = false; Close(); }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TxtPath.Text))
        {
            EpicDialog.ShowInfo(this, "Settings", "Enter a valid installation directory.", "OK");
            return;
        }
        ResultSettings = new AppSettings
        {
            install_path = TxtPath.Text.Trim(),
            workers = (int)Math.Clamp(NumWorkers.Value ?? 16, 1, 32),
            locale = CboLocale.SelectedItem?.ToString() ?? "en",
            launch_exe = CboExe.SelectedIndex switch
            {
                1 => "FortniteBootstrapper.exe",
                2 => "FortniteLauncher.exe",
                3 => "FortniteClient-Win64-Shipping_EAC_EOS.exe",
                _ => "auto",
            },
            clean_extras = ChkClean.IsChecked == true,
        };
        DialogResult = true;
        Close();
    }
}
