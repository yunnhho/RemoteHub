using System.Windows;

namespace RemoteHub.Console.Views;

/// <summary>At most one open window per key: asking again brings the open one to the front.</summary>
public sealed class SingleWindows
{
    private readonly Dictionary<string, Window> _open = new();

    public Window? Find(string key) => _open.GetValueOrDefault(key);

    public void Show(string key, Func<Window> create)
    {
        if (_open.TryGetValue(key, out var window))
        {
            if (window.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(window); // back to maximized when it was
            window.Activate();
            return;
        }
        window = create();
        _open[key] = window;
        window.Closed += (_, _) => _open.Remove(key);
        window.Show();
    }
}
