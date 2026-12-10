using System.Drawing;
using RemoteHub.Protocol;
using Xunit;

namespace RemoteHub.Agent.Helper.Tests
{
    public class InputBuilderTests
    {
        private static readonly Rectangle Virt = new Rectangle(-1920, 0, 3840, 1080);
        private static readonly Rectangle Right = new Rectangle(0, 0, 1920, 1080);

        [Fact]
        public void MapsMonitorPixelsToNormalizedVirtualDesktop()
        {
            Assert.Equal(new Point(0, 0), InputBuilder.ToAbsolute(-1920, 0, Virt));
            Assert.Equal(new Point(65535, 65535), InputBuilder.ToAbsolute(1919, 1079, Virt));
            var p = InputBuilder.ToAbsolute(0, 540, Virt);
            Assert.InRange(p.X, 32760, 32776);
            Assert.InRange(p.Y, 32790, 32800); // 540 * 65535 / 1079
        }

        [Fact]
        public void MouseMoveIsAbsoluteVirtualDeskAndClampedToMonitor()
        {
            var input = InputBuilder.Mouse(new MouseEvent { Action = MouseAction.Move, X = 5000, Y = -3 }, Right, Virt);
            Assert.Equal(NativeMethods.INPUT_MOUSE, input.type);
            Assert.Equal(NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                input.u.mi.dwFlags);
            Assert.Equal(InputBuilder.ToAbsolute(1919, 0, Virt), new Point(input.u.mi.dx, input.u.mi.dy));
        }

        [Theory]
        [InlineData(MouseAction.Down, MouseButton.Left, NativeMethods.MOUSEEVENTF_LEFTDOWN, 0)]
        [InlineData(MouseAction.Up, MouseButton.Left, NativeMethods.MOUSEEVENTF_LEFTUP, 0)]
        [InlineData(MouseAction.Down, MouseButton.Right, NativeMethods.MOUSEEVENTF_RIGHTDOWN, 0)]
        [InlineData(MouseAction.Up, MouseButton.Right, NativeMethods.MOUSEEVENTF_RIGHTUP, 0)]
        [InlineData(MouseAction.Down, MouseButton.Middle, NativeMethods.MOUSEEVENTF_MIDDLEDOWN, 0)]
        [InlineData(MouseAction.Up, MouseButton.Middle, NativeMethods.MOUSEEVENTF_MIDDLEUP, 0)]
        [InlineData(MouseAction.Down, MouseButton.X1, NativeMethods.MOUSEEVENTF_XDOWN, 1)]
        [InlineData(MouseAction.Up, MouseButton.X2, NativeMethods.MOUSEEVENTF_XUP, 2)]
        public void ButtonsSetFlagsAndXButtonData(MouseAction action, MouseButton button, uint flag, int data)
        {
            var input = InputBuilder.Mouse(new MouseEvent { Action = action, Button = button, X = 10, Y = 10 }, Right, Virt);
            Assert.Equal(flag, input.u.mi.dwFlags & flag);
            Assert.NotEqual(0u, input.u.mi.dwFlags & NativeMethods.MOUSEEVENTF_ABSOLUTE);
            Assert.Equal(data, input.u.mi.mouseData);
        }

        [Fact]
        public void WheelAndHWheelCarryDelta()
        {
            var w = InputBuilder.Mouse(new MouseEvent { Action = MouseAction.Wheel, Delta = -120 }, Right, Virt);
            Assert.NotEqual(0u, w.u.mi.dwFlags & NativeMethods.MOUSEEVENTF_WHEEL);
            Assert.Equal(-120, w.u.mi.mouseData);
            var h = InputBuilder.Mouse(new MouseEvent { Action = MouseAction.Hwheel, Delta = 240 }, Right, Virt);
            Assert.NotEqual(0u, h.u.mi.dwFlags & NativeMethods.MOUSEEVENTF_HWHEEL);
            Assert.Equal(240, h.u.mi.mouseData);
        }

        [Fact]
        public void DownWithoutButtonOnlyMoves()
        {
            var input = InputBuilder.Mouse(new MouseEvent { Action = MouseAction.Down, Button = MouseButton.None }, Right, Virt);
            Assert.Equal(NativeMethods.MOUSEEVENTF_MOVE | NativeMethods.MOUSEEVENTF_ABSOLUTE | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                input.u.mi.dwFlags);
        }

        [Fact]
        public void KeysCarryVkScanExtendedAndKeyUp()
        {
            var down = InputBuilder.Key(new KeyEvent { VirtualKey = 0x25, ScanCode = 0x4B, Down = true, Extended = true });
            Assert.Equal(NativeMethods.INPUT_KEYBOARD, down.type);
            Assert.Equal(0x25, down.u.ki.wVk);
            Assert.Equal(0x4B, down.u.ki.wScan);
            Assert.Equal(NativeMethods.KEYEVENTF_EXTENDEDKEY, down.u.ki.dwFlags);

            var up = InputBuilder.Key(new KeyEvent { VirtualKey = 0x41, ScanCode = 0x1E, Down = false });
            Assert.Equal(NativeMethods.KEYEVENTF_KEYUP, up.u.ki.dwFlags);

            var scanOnly = InputBuilder.Key(new KeyEvent { ScanCode = 0x1E, Down = true });
            Assert.Equal(NativeMethods.KEYEVENTF_SCANCODE, scanOnly.u.ki.dwFlags);
        }
    }
}
