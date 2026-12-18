using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RemoteHub.Console.Views;

public enum DialogKind { Info, Error, Warning, Question }

/// <summary>
/// Fluent-style dialog in place of MessageBox (which keeps the old Win32 look): icon and message on the window
/// background, buttons on a grey footer, the main button filled with the accent. Built in code like <see cref="PromptDialog"/>.
/// </summary>
[ExcludeFromCodeCoverage]
public sealed class MessageDialog : Window
{
    private const string IconFont = "Segoe Fluent Icons, Segoe MDL2 Assets";

    private MessageDialog(string message, string title, DialogKind kind)
    {
        DialogChrome.Apply(this, title);
        var (glyph, color) = kind switch
        {
            DialogKind.Error => ("\uEA39", "#C42B1C"),
            DialogKind.Warning => ("\uE7BA", "#9D5D00"),
            DialogKind.Question => ("\uE9CE", "#005FB8"),
            _ => ("\uE946", "#005FB8"),
        };
        var body = new DockPanel { Margin = new Thickness(24, 12, 24, 20) };
        var icon = new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily(IconFont), FontSize = 28, Margin = new Thickness(0, 0, 16, 0),
            Foreground = (Brush)new BrushConverter().ConvertFromString(color)!, VerticalAlignment = VerticalAlignment.Top,
        };
        DockPanel.SetDock(icon, Dock.Left);
        body.Children.Add(icon);
        body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });

        var primary = DialogChrome.Button(kind == DialogKind.Question ? "예" : "확인", accent: true);
        primary.IsDefault = true;
        primary.Click += (_, _) => DialogResult = true;
        Button? secondary = null;
        if (kind == DialogKind.Question) { secondary = DialogChrome.Button("아니요", accent: false); secondary.IsCancel = true; }
        else primary.IsCancel = true; // Esc closes a notice too
        Content = DialogChrome.Layout(body, primary, secondary);
        Loaded += (_, _) => primary.Focus();
    }

    /// <summary>True when the main button (확인 / 예) was pressed.</summary>
    public static bool Show(Window? owner, string message, string title, DialogKind kind)
    {
        var d = new MessageDialog(message, title, kind);
        if (owner is { IsLoaded: true }) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return d.ShowDialog() == true;
    }
}

/// <summary>Tiny single-input dialog built in code (no XAML needed).</summary>
[ExcludeFromCodeCoverage]
public sealed class PromptDialog : Window
{
    private readonly TextBox? _text;
    private readonly PasswordBox? _password;

    private PromptDialog(string title, string label, string defaultValue, bool isPassword)
    {
        DialogChrome.Apply(this, title);
        var panel = new StackPanel { Margin = new Thickness(24, 12, 24, 20) };
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
        if (isPassword) { _password = new PasswordBox(); panel.Children.Add(_password); }
        else { _text = new TextBox { Text = defaultValue }; panel.Children.Add(_text); }
        var ok = DialogChrome.Button("확인", accent: true);
        ok.IsDefault = true;
        ok.Click += (_, _) => DialogResult = true;
        var cancel = DialogChrome.Button("취소", accent: false);
        cancel.IsCancel = true;
        Content = DialogChrome.Layout(panel, ok, cancel);
        Loaded += (_, _) => { (_text as UIElement ?? _password)!.Focus(); _text?.SelectAll(); };
    }

    public static string? Ask(Window? owner, string title, string label, string defaultValue, bool isPassword)
    {
        var d = new PromptDialog(title, label, defaultValue, isPassword);
        if (owner is { IsLoaded: true }) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return d.ShowDialog() == true ? (d._text?.Text ?? d._password!.Password) : null;
    }
}

/// <summary>Window settings, buttons and body/footer layout shared by the console's dialogs.</summary>
[ExcludeFromCodeCoverage]
internal static class DialogChrome
{
    public static void Apply(Window w, string title)
    {
        w.Title = title;
        w.Width = 440;
        w.SizeToContent = SizeToContent.Height;
        w.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        w.ResizeMode = ResizeMode.NoResize;
        w.ShowInTaskbar = false;
    }

    /// <summary>Accent = Fluent's filled button (AccentButtonStyle; the default look if the theme is not loaded).</summary>
    public static Button Button(string text, bool accent)
    {
        var b = new Button { Content = text, MinWidth = 96, Height = 32, Margin = new Thickness(8, 0, 0, 0) };
        if (accent && Application.Current?.TryFindResource("AccentButtonStyle") is Style s) b.Style = s;
        return b;
    }

    public static DockPanel Layout(UIElement body, Button primary, Button? secondary)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(primary);
        if (secondary != null) buttons.Children.Add(secondary);
        var footer = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x0A, 0, 0, 0)), Padding = new Thickness(24, 16, 24, 16),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x14, 0, 0, 0)), BorderThickness = new Thickness(0, 1, 0, 0),
            Child = buttons,
        };
        var root = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        root.Children.Add(body);
        return root;
    }
}
