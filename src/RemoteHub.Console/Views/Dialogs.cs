using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using RemoteHub.Console.Models;
using RemoteHub.Console.Services;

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

    internal MessageDialog(string message, string title, DialogKind kind, bool modal = true, bool defaultNo = false)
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

        defaultNo &= kind == DialogKind.Question;
        // the coloured button is the one Enter presses
        var primary = DialogChrome.Button(kind == DialogKind.Question ? "예" : "확인", accent: !defaultNo);
        primary.Click += (_, _) =>
        {
            if (modal) DialogResult = true;
            else Close();
        };
        Button? secondary = null;
        if (kind == DialogKind.Question) { secondary = DialogChrome.Button("아니요", accent: defaultNo); secondary.IsCancel = true; }
        else primary.IsCancel = true; // Esc closes a notice too
        var initial = defaultNo && secondary != null ? secondary : primary;
        initial.IsDefault = true;
        Content = DialogChrome.Layout(body, primary, secondary);
        Loaded += (_, _) => initial.Focus();
    }

    /// <summary>True when the main button (확인 / 예) was pressed.</summary>
    public static bool Show(Window? owner, string message, string title, DialogKind kind, bool defaultNo = false)
    {
        var d = new MessageDialog(message, title, kind, defaultNo: defaultNo);
        if (owner is { IsLoaded: true }) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return d.ShowDialog() == true;
    }

    /// <summary>Does not block or take the keyboard (the user may be typing into a remote screen); stays on top until closed.</summary>
    public static void Notify(string message, string title, DialogKind kind) =>
        new MessageDialog(message, title, kind, modal: false)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true, ShowActivated = false,
        }.Show();
}

/// <summary>Tiny single-input dialog built in code (no XAML needed).</summary>
[ExcludeFromCodeCoverage]
public sealed class PromptDialog : Window
{
    private readonly TextBox? _text;
    private readonly PasswordBox? _password;
    private string Value => _text?.Text ?? _password!.Password;

    internal PromptDialog(string title, string label, string defaultValue, bool isPassword, Func<string, Task<string?>>? check = null)
    {
        DialogChrome.Apply(this, title);
        var panel = new StackPanel { Margin = new Thickness(24, 12, 24, 20) };
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
        if (isPassword) { _password = Sized(new PasswordBox()); panel.Children.Add(_password); }
        else { _text = Sized(new TextBox { Text = defaultValue }); panel.Children.Add(_text); }
        var error = new TextBlock { Foreground = Brushes.Firebrick, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        panel.Children.Add(error);
        var ok = DialogChrome.Button("확인", accent: true);
        ok.IsDefault = true;
        ok.Click += async (_, _) =>
        {
            if (check != null)
            {
                panel.IsEnabled = ok.IsEnabled = false;
                var problem = await check(Value);
                if (!IsVisible) return; // cancelled, or closed by a logout, meanwhile
                panel.IsEnabled = ok.IsEnabled = true;
                if (problem != null)
                {
                    error.Text = problem;
                    error.Visibility = Visibility.Visible;
                    _password?.Clear();
                    (_text as UIElement ?? _password)!.Focus();
                    return;
                }
            }
            DialogResult = true;
        };
        var cancel = DialogChrome.Button("취소", accent: false);
        cancel.IsCancel = true;
        Content = DialogChrome.Layout(panel, ok, cancel);
        Loaded += (_, _) => { (_text as UIElement ?? _password)!.Focus(); _text?.SelectAll(); };
    }

    /// <summary>Same size as FormText in Theme.xaml.</summary>
    private static T Sized<T>(T box) where T : Control
    {
        box.MinHeight = 0;
        box.Height = 30;
        box.Padding = new Thickness(10, 0, 10, 0);
        box.VerticalContentAlignment = VerticalAlignment.Center;
        return box;
    }

    public static string? Ask(Window? owner, string title, string label, string defaultValue, bool isPassword,
        Func<string, Task<string?>>? check = null)
    {
        var d = new PromptDialog(title, label, defaultValue, isPassword, check);
        if (owner is { IsLoaded: true }) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return d.ShowDialog() == true ? d.Value : null;
    }
}

/// <summary>덮어쓰기 / 건너뛰기 / 취소 for a file that already exists. Closing the window (Esc, X) cancels.</summary>
[ExcludeFromCodeCoverage]
public sealed class ConflictDialog : Window
{
    private ConflictChoice _choice = ConflictChoice.Cancel;
    private readonly CheckBox _forAll = new() { Content = "나머지 중복 파일에도 모두 적용", Margin = new Thickness(0, 12, 0, 0) };

    internal ConflictDialog(string path, bool several)
    {
        DialogChrome.Apply(this, "같은 이름의 파일");
        var body = new StackPanel { Margin = new Thickness(24, 12, 24, 20) };
        body.Children.Add(new TextBlock { Text = "'" + System.IO.Path.GetFileName(path) + "' 파일이 이미 있습니다.", FontSize = 14, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = path, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        if (several) body.Children.Add(_forAll);
        var skip = Button("건너뛰기", ConflictChoice.Skip);
        var cancel = DialogChrome.Button("취소", accent: false);
        cancel.IsCancel = true;
        Content = DialogChrome.Layout(body, Button("덮어쓰기", ConflictChoice.Overwrite), skip, cancel);
        Loaded += (_, _) => skip.Focus(); // a stray Enter must not overwrite
    }

    private Button Button(string text, ConflictChoice choice)
    {
        var b = DialogChrome.Button(text, accent: choice == ConflictChoice.Overwrite);
        b.Click += (_, _) => { _choice = choice; DialogResult = true; };
        return b;
    }

    public static (ConflictChoice Choice, bool ForAll) Ask(Window? owner, string path, bool several)
    {
        var d = new ConflictDialog(path, several);
        if (owner is { IsLoaded: true }) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        d.ShowDialog();
        return (d._choice, d._forAll.IsChecked == true);
    }
}

/// <summary>Checkboxes for 전체 and every group. 전체 covers the groups, so they cannot be picked next to it.</summary>
[ExcludeFromCodeCoverage]
public sealed class ReleaseTargetDialog : Window
{
    private readonly CheckBox _all;
    private readonly List<CheckBox> _groups;

    internal ReleaseTargetDialog(IReadOnlyList<NamedItem> groups, ReleaseTarget current)
    {
        DialogChrome.Apply(this, "배포 대상");
        _all = new CheckBox { Content = ReleaseTarget.EveryoneName, IsChecked = current.AllGroups };
        // TextBlock: a string would turn "_" in a group name into an access key.
        _groups = groups.Select(g => new CheckBox { Content = new TextBlock { Text = g.Name }, Tag = g.Id, IsChecked = current.GroupIds.Contains(g.Id) }).ToList();
        var list = new StackPanel { Margin = new Thickness(20, 0, 0, 0), IsEnabled = !current.AllGroups };
        foreach (var g in _groups) list.Children.Add(g);
        _all.Click += (_, _) => list.IsEnabled = _all.IsChecked != true;

        var body = new StackPanel { Margin = new Thickness(24, 12, 24, 20) };
        body.Children.Add(_all);
        body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(new TextBlock
        {
            Text = "아무것도 선택하지 않으면 배포하지 않습니다. 이미 업데이트된 PC는 대상에서 빼도 이전 버전으로 돌아가지 않습니다.",
            Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
        });
        var ok = DialogChrome.Button("확인", accent: true);
        ok.IsDefault = true;
        ok.Click += (_, _) => DialogResult = true;
        var cancel = DialogChrome.Button("취소", accent: false);
        cancel.IsCancel = true;
        Content = DialogChrome.Layout(body, ok, cancel);
        Loaded += (_, _) => _all.Focus();
    }

    private ReleaseTarget Value => _all.IsChecked == true
        ? ReleaseTarget.Everyone
        : new(false, _groups.Where(g => g.IsChecked == true).Select(g => (int)g.Tag).ToList());

    public static ReleaseTarget? Ask(Window? owner, IReadOnlyList<NamedItem> groups, ReleaseTarget current)
    {
        var d = new ReleaseTargetDialog(groups, current);
        if (owner is { IsLoaded: true }) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return d.ShowDialog() == true ? d.Value : null;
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
        var b = new Button { Content = text, MinWidth = 96, Height = 30, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(4, 0, 0, 0) };
        if (accent && Application.Current?.TryFindResource("AccentButtonStyle") is Style s) b.Style = s;
        return b;
    }

    public static DockPanel Layout(UIElement body, Button primary, params Button?[] others)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(primary);
        foreach (var b in others) if (b != null) buttons.Children.Add(b);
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
