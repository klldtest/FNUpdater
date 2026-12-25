using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Wpf.Ui.Controls;

namespace FNUpdater;

public enum AccountSwitcherAction
{
    None,
    Switched,
    AddAccount,
}

public partial class AccountSwitcherWindow : Window
{
    public AccountSwitcherAction ResultAction { get; private set; } = AccountSwitcherAction.None;
    public string SelectedDisplayName { get; private set; } = "";
    public bool RemovedActive { get; private set; }
    private readonly string _installDir;

    public AccountSwitcherWindow(string installDir = "")
    {
        _installDir = installDir ?? "";
        InitializeComponent();
        BuildCards();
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

    private void BuildCards()
    {
        CardsPanel.Children.Clear();
        var data = EngineService.ListAccounts();
        if (data is JsonElement root && root.TryGetProperty("accounts", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var acc in arr.EnumerateArray())
            {
                string id = acc.TryGetProperty("account_id", out var idEl) ? idEl.GetString() ?? "" : "";
                string name = acc.TryGetProperty("display_name", out var nEl) ? nEl.GetString() ?? id : id;
                bool active = acc.TryGetProperty("active", out var aEl) && aEl.GetBoolean();
                if (string.IsNullOrEmpty(id)) continue;
                CardsPanel.Children.Add(CreateAccountCard(id, name, active));
            }
        }
        CardsPanel.Children.Add(CreateAddAccountCard());
    }

    private Border CreateAccountCard(string accountId, string displayName, bool active)
    {
        var idleBg = new SolidColorBrush(active ? Color.FromRgb(38, 38, 38) : Color.FromRgb(29, 29, 29));
        var hoverBg = new SolidColorBrush(Color.FromRgb(44, 44, 44));
        var idleBorder = new SolidColorBrush(active ? Color.FromRgb(38, 187, 255) : Color.FromRgb(42, 42, 42));
        var hoverBorder = new SolidColorBrush(active ? Color.FromRgb(76, 201, 255) : Color.FromRgb(64, 64, 64));

        var border = new Border
        {
            Width = 136,
            Height = 144,
            Margin = new Thickness(5),
            CornerRadius = new CornerRadius(8),
            Background = idleBg,
            BorderBrush = idleBorder,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Padding = new Thickness(10),
        };

        var root = new Grid();

        var removeBtn = CreateMiniCloseButton();
        removeBtn.Opacity = 0;
        removeBtn.ToolTip = "Remove account";
        removeBtn.Click += (_, e) =>
        {
            e.Handled = true;
            if (EpicDialog.ShowConfirm(
                    this,
                    "Remove Account",
                    $"Remove saved account \"{displayName}\" from FNUpdater?",
                    primaryText: "Remove",
                    dangerPrimary: true))
            {
                EngineService.RemoveAccount(accountId);
                AvatarCacheService.Invalidate(accountId);
                if (active) RemovedActive = true;
                BuildCards();
            }
        };

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0),
        };

        var avatarGrid = new Grid();
        var initialsTxt = new System.Windows.Controls.TextBlock
        {
            Text = Fmt.GetInitials(displayName),
            FontSize = 15.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        avatarGrid.Children.Add(initialsTxt);
        var avatarImgEllipse = new Ellipse
        {
            Width = 46,
            Height = 46,
            Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        avatarGrid.Children.Add(avatarImgEllipse);

        var avatar = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(24),
            Background = new SolidColorBrush(Color.FromRgb(50, 50, 50)),
            BorderBrush = new SolidColorBrush(active ? Color.FromArgb(140, 255, 255, 255) : Color.FromArgb(36, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
            Child = avatarGrid,
        };

        var instantBmp = AvatarCacheService.LoadCached(accountId);
        if (instantBmp != null)
        {
            avatarImgEllipse.Fill = new ImageBrush(instantBmp) { Stretch = Stretch.UniformToFill };
            avatarImgEllipse.Visibility = Visibility.Visible;
            initialsTxt.Visibility = Visibility.Collapsed;
        }

        _ = LoadCardAvatarAsync(accountId, avatarImgEllipse, initialsTxt);

        var nameTxt = new System.Windows.Controls.TextBlock
        {
            Text = displayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(242, 242, 242)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 112,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        };

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        statusRow.Children.Add(new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = new SolidColorBrush(active ? Color.FromRgb(108, 203, 95) : Color.FromRgb(128, 128, 128)),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        statusRow.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = active ? "Active" : "Saved",
            FontSize = 11,
            Foreground = new SolidColorBrush(active ? Color.FromRgb(108, 203, 95) : Color.FromRgb(154, 154, 154)),
        });

        stack.Children.Add(avatar);
        stack.Children.Add(nameTxt);
        stack.Children.Add(statusRow);
        root.Children.Add(stack);
        root.Children.Add(removeBtn);
        border.Child = root;

        border.MouseEnter += (_, _) =>
        {
            removeBtn.Opacity = 1;
            if (!active)
            {
                border.Background = hoverBg;
                border.BorderBrush = hoverBorder;
            }
        };
        border.MouseLeave += (_, _) =>
        {
            removeBtn.Opacity = 0;
            if (!active)
            {
                border.Background = idleBg;
                border.BorderBrush = idleBorder;
            }
        };
        border.MouseLeftButtonUp += (_, _) =>
        {
            if (active) { Close(); return; }
            var sw = EngineService.SwitchAccount(accountId);
            if (sw is JsonElement r && r.TryGetProperty("ok", out var okEl) && okEl.GetBoolean())
            {
                SelectedDisplayName = r.TryGetProperty("display_name", out var dEl) ? dEl.GetString() ?? displayName : displayName;
                ResultAction = AccountSwitcherAction.Switched;
                Close();
            }
        };

        return border;
    }

    private async Task LoadCardAvatarAsync(string accountId, Ellipse target, System.Windows.Controls.TextBlock initials)
    {
        try
        {
            var (bmp, cached) = await AvatarCacheService.RefreshAsync(accountId, _installDir);
            if (bmp == null) return;
            if (cached && target.Visibility == Visibility.Visible) return;
            await Dispatcher.InvokeAsync(() =>
            {
                target.Fill = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
                target.Visibility = Visibility.Visible;
                initials.Visibility = Visibility.Collapsed;
            });
        }
        catch { }
    }

    private static System.Windows.Controls.Button CreateMiniCloseButton()
    {
        var btn = new System.Windows.Controls.Button
        {
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
        };
        var tpl = new ControlTemplate(typeof(System.Windows.Controls.Button));
        var bg = new FrameworkElementFactory(typeof(Border), "Bg");
        bg.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bg.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        var txt = new FrameworkElementFactory(typeof(System.Windows.Controls.TextBlock));
        txt.SetValue(System.Windows.Controls.TextBlock.TextProperty, "\u2715");
        txt.SetValue(System.Windows.Controls.TextBlock.FontSizeProperty, 10.0);
        txt.SetValue(System.Windows.Controls.TextBlock.ForegroundProperty, new SolidColorBrush(Color.FromRgb(166, 166, 166)));
        txt.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        txt.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bg.AppendChild(txt);
        tpl.VisualTree = bg;
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)), "Bg"));
        tpl.Triggers.Add(hover);
        btn.Template = tpl;
        return btn;
    }

    private Border CreateAddAccountCard()
    {
        var idleBg = new SolidColorBrush(Color.FromRgb(29, 29, 29));
        var hoverBg = new SolidColorBrush(Color.FromRgb(42, 42, 42));
        var idleBorder = new SolidColorBrush(Color.FromRgb(42, 42, 42));
        var hoverBorder = new SolidColorBrush(Color.FromRgb(64, 64, 64));

        var border = new Border
        {
            Width = 136,
            Height = 144,
            Margin = new Thickness(5),
            CornerRadius = new CornerRadius(8),
            Background = idleBg,
            BorderBrush = idleBorder,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Padding = new Thickness(10),
        };

        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        stack.Children.Add(new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(24),
            Background = new SolidColorBrush(Color.FromRgb(46, 46, 46)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10),
            Child = new SymbolIcon
            {
                Symbol = SymbolRegular.Add24,
                FontSize = 20,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            }
        });
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Add Account",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(242, 242, 242)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        });
        stack.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = "Sign in with Epic",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(154, 154, 154)),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        border.Child = stack;

        border.MouseEnter += (_, _) =>
        {
            border.Background = hoverBg;
            border.BorderBrush = hoverBorder;
        };
        border.MouseLeave += (_, _) =>
        {
            border.Background = idleBg;
            border.BorderBrush = idleBorder;
        };
        border.MouseLeftButtonUp += (_, _) =>
        {
            ResultAction = AccountSwitcherAction.AddAccount;
            Close();
        };

        return border;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; Close(); }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
