using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace FNUpdater;

public sealed partial class EpicDialog : Window
{
    public bool Accepted { get; private set; }

    public EpicDialog()
    {
        InitializeComponent();
        if (OperatingSystem.IsLinux() && Content is Border rootBd)
        {
            rootBd.Margin = new Thickness(0);
            rootBd.BoxShadow = default;
        }
        Opened += (_, _) => UiAnim.FadeIn(Content as Visual);
    }

    public static async Task<bool> ShowAsync(
        Window owner,
        string title,
        string body,
        string primaryText = "Done",
        string? cancelText = null,
        bool danger = false)
    {
        var dlg = new EpicDialog();
        dlg.Title = title;
        dlg.TxtTitle.Text = title;
        dlg.TxtBody.Text = body;
        dlg.BtnPrimary.Content = primaryText;
        if (danger)
        {
            dlg.BtnPrimary.Classes.Remove("dialog-primary");
            dlg.BtnPrimary.Classes.Add("dialog-danger");
        }
        if (string.IsNullOrEmpty(cancelText))
        {
            dlg.BtnCancel.IsVisible = false;
        }
        else
        {
            dlg.BtnCancel.Content = cancelText;
        }
        await dlg.ShowDialog(owner);
        return dlg.Accepted;
    }

    private void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Accepted = false;
            Close();
        }
    }

    private void Drag_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void BtnPrimary_Click(object? sender, RoutedEventArgs e)
    {
        Accepted = true;
        Close();
    }

    private void BtnCancel_Click(object? sender, RoutedEventArgs e)
    {
        Accepted = false;
        Close();
    }
}
