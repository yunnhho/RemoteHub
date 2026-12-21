using System.Windows;
using System.Windows.Threading;
using RemoteHub.Console.Views;

namespace RemoteHub.Console.Tests;

public sealed class SingleWindowsTests
{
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
