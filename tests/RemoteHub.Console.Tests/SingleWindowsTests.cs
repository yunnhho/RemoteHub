using System.Windows;
using System.Windows.Threading;
using RemoteHub.Console.Views;

namespace RemoteHub.Console.Tests;

public sealed class SingleWindowsTests
{
    /// <summary>A window higher than the work area keeps its title bar above the screen: Windows cuts the height but does not move it.</summary>
    [Fact]
    public void Windows_OpenNoLargerThanTheWorkArea() => LocalTimeTests.RunSta(() =>
    {
        var area = new Size(1093, 582); // 1366x768 at 125 %
        var small = new Window { Width = 400, Height = 300 };
        ScreenFit.Limit(small, area);
        (small.Width, small.Height).Should().Be((400, 300));
        var large = new Window { Width = 1360, Height = 820, MinWidth = 1200, MinHeight = 700 };
        ScreenFit.Limit(large, area);
        (large.Width, large.Height, large.MinWidth, large.MinHeight).Should().Be((1093, 582, 1093, 582), "a larger minimum would win over the height");

        ScreenFit.WorkArea = () => area;
        try
        {
            foreach (var w in new Window[] { new MainWindow(null!), new AdminWindow(null!) })
                (w.Width <= area.Width && w.Height <= area.Height).Should().BeTrue(w.Title);
        }
        finally { ScreenFit.WorkArea = null; }
    });

    /// <summary>Not every window loads without the App, so the call itself is looked up.</summary>
    [Fact]
    public void EveryResizableWindow_IsLimited()
    {
        var views = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "src", "RemoteHub.Console", "Views");
        var windows = Directory.GetFiles(views, "*Window.xaml")
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), "^<Window [^>]* Height=\"[0-9]{3,}\"")).ToList();
        windows.Select(Path.GetFileNameWithoutExtension).Should()
            .Contain(["MainWindow", "ViewerWindow", "MonitoringWindow", "FileTransferWindow", "AdminWindow"]);
        windows.Where(f => !File.ReadAllText(f + ".cs").Contains("ScreenFit.Limit(this)")).Should().BeEmpty();
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    [Fact]
    public void Same_key_reuses_and_restores_the_open_window_until_it_is_closed()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var windows = new SingleWindows();
                int created = 0;
                Window Make() { created++; return new Window { ShowInTaskbar = false, Width = 1, Height = 1 }; }

                windows.Show("terminal:d1", Make);
                windows.Show("terminal:d2", Make);
                created.Should().Be(2, "one per PC");

                var first = windows.Find("terminal:d1")!;
                first.WindowState = WindowState.Minimized;
                windows.Show("terminal:d1", Make);
                created.Should().Be(2);
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); // the restore is a posted window message
                first.WindowState.Should().Be(WindowState.Normal);

                first.Close();
                windows.Show("terminal:d1", Make);
                created.Should().Be(3, "a closed window can be opened again");
                windows.Find("terminal:d1")!.Close();
                windows.Find("terminal:d2")!.Close();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA); // WPF windows need it
        thread.Start();
        thread.Join();
        failure.Should().BeNull();
    }
}
