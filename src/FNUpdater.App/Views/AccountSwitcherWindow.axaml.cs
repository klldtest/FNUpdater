using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace FNUpdater;

public enum AccountSwitcherAction
{
    None,
    Switched,
    AddAccount,
}

public sealed partial class AccountSwitcherWindow : Window
{
    public AccountSwitcherAction ResultAction { get; private set; } = AccountSwitcherAction.None;
    public string SelectedDisplayName { get; private set; } = "";
    public bool RemovedActive { get; private set; }
    private readonly string _installDir;

    public AccountSwitcherWindow() : this("") { }

    public AccountSwitcherWindow(string installDir)
    {
        _installDir = installDir ?? "";
        InitializeComponent();
        if (OperatingSystem.IsLinux() && Content is Border rootBd)
        {
            rootBd.Margin = new Thickness(0);
            rootBd.BoxShadow = default;
        }
        BuildCards();
        Opened += (_, _) => UiAnim.FadeIn(Content as Visual);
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
            Cursor = new Cursor(StandardCursorType.Hand),
            Padding = new Thickness(10),
        };

        var root = new Grid();

        var removeBtn = new Button
        {
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            Opacity = 0,
            Content = new TextBlock
            {
                Text = "\u2715",
                FontSize = 10,
                Foreground = new SolidColorBrush(Color.FromRgb(166, 166, 166)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        ToolTip.SetTip(removeBtn, "Remove account");
        removeBtn.Click += async (_, e) =>
        {
            e.Handled = true;
            bool ok = await EpicDialog.ShowAsync(
                this,
                "Remove Account",
                $"Remove saved account \"{displayName}\" from FNUpdater?",
                primaryText: "Remove",
                cancelText: "Cancel",
                danger: true);
            if (ok)
            {
                EngineService.RemoveAccount(accountId);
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
        var initialsTxt = new TextBlock
        {
            Text = Fmt.Initials(displayName),
            FontSize = 15.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        avatarGrid.Children.Add(initialsTxt);

        var imgHost = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(23),
            ClipToBounds = true,
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var avatarImg = new Image { Width = 46, Height = 46, Stretch = Stretch.UniformToFill };
        imgHost.Child = avatarImg;
        avatarGrid.Children.Add(imgHost);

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

        var instantBmp = AvatarCache.LoadCached(accountId);
        if (instantBmp != null)
        {
            avatarImg.Source = instantBmp;
            imgHost.IsVisible = true;
            initialsTxt.IsVisible = false;
        }
        _ = LoadCardAvatarAsync(accountId, avatarImg, imgHost, initialsTxt);

        var nameTxt = new TextBlock
        {
            Text = displayName,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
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
        statusRow.Children.Add(new TextBlock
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

        border.PointerEntered += (_, _) =>
        {
            removeBtn.Opacity = 1;
            if (!active)
            {
                border.Background = hoverBg;
                border.BorderBrush = hoverBorder;
            }
        };
        border.PointerExited += (_, _) =>
        {
            removeBtn.Opacity = 0;
            if (!active)
            {
                border.Background = idleBg;
                border.BorderBrush = idleBorder;
            }
        };
        border.PointerPressed += (_, e) =>
        {
            if (e.Source == removeBtn || !e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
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

    private async Task LoadCardAvatarAsync(string accountId, Image target, Border host, TextBlock initials)
    {
        try
        {
            var res = await EngineService.FetchAvatarAsync(accountId, _installDir);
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
                            target.Source = bmp;
                            host.IsVisible = true;
                            initials.IsVisible = false;
                        });
                    }
                }
            }
        }
        catch { }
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
            Cursor = new Cursor(StandardCursorType.Hand),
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
                Symbol = Symbol.Add,
                IconVariant = IconVariant.Regular,
                FontSize = 20,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            }
        });
        stack.Children.Add(new TextBlock
        {
            Text = "Add Account",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(242, 242, 242)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        });
        stack.Children.Add(new TextBlock
        {
            Text = "Sign in with Epic",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(154, 154, 154)),
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        border.Child = stack;

        border.PointerEntered += (_, _) =>
        {
            border.Background = hoverBg;
            border.BorderBrush = hoverBorder;
        };
        border.PointerExited += (_, _) =>
        {
            border.Background = idleBg;
            border.BorderBrush = idleBorder;
        };
        border.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
            ResultAction = AccountSwitcherAction.AddAccount;
            Close();
        };

        return border;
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

    private void BtnClose_Click(object? sender, RoutedEventArgs e) => Close();
}
