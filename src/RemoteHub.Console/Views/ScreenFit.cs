using System.Windows;

namespace RemoteHub.Console.Views;

/// <summary>
/// Opens a window no larger than the work area. A higher one is centred with its title bar above the screen (Windows cuts the
/// height but does not move it), so it could not be moved or closed with the mouse.
/// </summary>
internal static class ScreenFit
{
    /// <summary>Replaced in tests.</summary>
    internal static Func<Size>? WorkArea { get; set; }

    /// <summary>Called by each window after InitializeComponent.</summary>
    // ponytail: the primary screen's work area; per-monitor sizes if the console is ever used on a smaller second screen
    public static void Limit(Window window) => Limit(window, WorkArea?.Invoke() ?? SystemParameters.WorkArea.Size);

    internal static void Limit(Window window, Size area)
    {
        window.MinWidth = Math.Min(window.MinWidth, area.Width);
        window.MinHeight = Math.Min(window.MinHeight, area.Height);
        window.Width = Math.Min(window.Width, area.Width);
        window.Height = Math.Min(window.Height, area.Height);
    }
}
