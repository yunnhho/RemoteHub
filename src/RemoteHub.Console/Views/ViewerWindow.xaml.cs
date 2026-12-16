using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RemoteHub.Console.Logic;
using RemoteHub.Console.ViewModels;

namespace RemoteHub.Console.Views;

/// <summary>Renders the frame buffer into a WriteableBitmap and forwards keyboard/mouse/clipboard to the view model.</summary>
[ExcludeFromCodeCoverage]
public partial class ViewerWindow : Window
{
    private readonly ViewerViewModel _vm;
    private readonly DispatcherTimer _clipboardTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private WriteableBitmap? _bitmap;
    private PixelRect _dirty;
    private bool _renderQueued;
    private readonly DispatcherTimer _barTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _fullScreen;
    private WindowState _stateBeforeFullScreen;

    public ViewerWindow(ViewerViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
        _vm.FrameApplied += OnFrameApplied;
        _vm.ApplyClipboardText += OnApplyClipboard;
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ViewerViewModel.FitToWindow)) ApplyFitMode(); };
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ViewerViewModel.StatusText) or nameof(ViewerViewModel.IsConnected) or nameof(ViewerViewModel.CanRegainControl))
                Dispatcher.BeginInvoke(OpenBar);
        };
        _barTimer.Tick += (_, _) => CloseBar();
        _clipboardTimer.Tick += (_, _) => PollClipboard();
        _clipboardTimer.Start();
        Loaded += OnLoaded;
        Deactivated += (_, _) => _vm.ReleaseAllInput();
        Screen.LostKeyboardFocus += (_, _) => _vm.ReleaseAllInput();
        Closing += (_, _) => _vm.ReleaseAllInput();
        Closed += (_, _) => { _clipboardTimer.Stop(); _barTimer.Stop(); _vm.Dispose(); };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ApplyFitMode();
            Screen.Focus();
            await _vm.StartAsync();
        }
        catch (Exception ex) { _vm.StatusText = "연결을 시작하지 못했습니다: " + ex.Message; } // async void: never let it escape
    }

    private void ApplyFitMode()
    {
        bool fit = _vm.FitToWindow;
        Screen.Stretch = fit ? Stretch.Uniform : Stretch.None;
        Screen.HorizontalAlignment = fit ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        Screen.VerticalAlignment = fit ? VerticalAlignment.Stretch : VerticalAlignment.Top;
        Scroller.HorizontalScrollBarVisibility = fit ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        Scroller.VerticalScrollBarVisibility = fit ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    // ---- full screen ----
    private void OnToggleFullScreen(object sender, RoutedEventArgs e)
    {
        _fullScreen = !_fullScreen;
        if (_fullScreen) _stateBeforeFullScreen = WindowState;
        WindowState = WindowState.Normal; // a window already maximized would keep leaving room for the taskbar
        WindowStyle = _fullScreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = _fullScreen ? ResizeMode.NoResize : ResizeMode.CanResize; // a resize border would push the edges off the screen
        WindowState = _fullScreen ? WindowState.Maximized : _stateBeforeFullScreen;
        TopTools.Visibility = BottomStatus.Visibility = _fullScreen ? Visibility.Collapsed : Visibility.Visible;
        FullScreenBar.Visibility = _fullScreen ? Visibility.Visible : Visibility.Collapsed;
        OpenBar();
        Screen.Focus();
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();
    private void OnBarMouseEnter(object sender, MouseEventArgs e) => OpenBar();
    private void OnBarMouseLeave(object sender, MouseEventArgs e) => OpenBar(); // restarts the countdown

    private void OpenBar()
    {
        FullScreenBarContent.Visibility = Visibility.Visible;
        _barTimer.Stop();
        if (_fullScreen) _barTimer.Start();
    }

    /// <summary>Stays open while it has something to tell: the status bar is hidden in full screen.</summary>
    private void CloseBar()
    {
        _barTimer.Stop();
        if (FullScreenBar.IsMouseOver || !_vm.IsConnected || _vm.CanRegainControl) return;
        FullScreenBarContent.Visibility = Visibility.Collapsed;
    }

    // ---- rendering (coalesced: one WritePixels per dispatcher pass) ----
    private void OnFrameApplied(PixelRect rect, bool resized)
    {
        _dirty = _dirty.Union(rect);
        if (_renderQueued) return;
        _renderQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, Render);
    }

    private void Render()
    {
        _renderQueued = false;
        var buffer = _vm.Buffer;
        if (buffer == null || buffer.Width == 0) return;
        var dirty = _dirty;
        _dirty = default;

        if (_bitmap == null || _bitmap.PixelWidth != buffer.Width || _bitmap.PixelHeight != buffer.Height)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _bitmap = new WriteableBitmap(buffer.Width, buffer.Height, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Bgra32, null);
            Screen.Source = _bitmap;
            dirty = new PixelRect(0, 0, buffer.Width, buffer.Height);
        }
        if (dirty.IsEmpty) return;
        var bmp = _bitmap;
        buffer.WithPixels((px, w, h, stride) =>
        {
            if (bmp.PixelWidth != w || bmp.PixelHeight != h) return; // resized again; the next frame repaints
            bmp.WritePixels(new Int32Rect(dirty.X, dirty.Y, dirty.Width, dirty.Height), px, stride, dirty.X, dirty.Y);
        });
    }

    // ---- mouse ----
    private (double X, double Y, double W, double H) Pos(MouseEventArgs e)
    {
        var p = e.GetPosition(Screen);
        return (p.X, p.Y, Screen.ActualWidth, Screen.ActualHeight);
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var p = Pos(e);
        _vm.OnMouseMove(p.X, p.Y, p.W, p.H);
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e) => SendButton(true, e);
    private void OnMouseUp(object sender, MouseButtonEventArgs e) => SendButton(false, e);

    private void SendButton(bool down, MouseButtonEventArgs e)
    {
        // capture so the release is seen even outside the image; otherwise the remote button sticks
        if (down) Screen.CaptureMouse();
        else if (Mouse.LeftButton == MouseButtonState.Released && Mouse.RightButton == MouseButtonState.Released
                 && Mouse.MiddleButton == MouseButtonState.Released) Screen.ReleaseMouseCapture();
        var p = Pos(e);
        _vm.OnMouseButton(down, (int)e.ChangedButton, p.X, p.Y, p.W, p.H);
        e.Handled = true;
    }

    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var p = Pos(e);
        _vm.OnWheel(e.Delta, p.X, p.Y, p.W, p.H);
        e.Handled = true;
    }

    private void OnFocusScreen(object sender, MouseButtonEventArgs e) => Screen.Focus();

    // ---- keyboard: capture only while the screen has focus (not while typing in toolbar combos) ----
    private void OnPreviewKeyDown(object sender, KeyEventArgs e) => ForwardKey(e, true);
    private void OnPreviewKeyUp(object sender, KeyEventArgs e) => ForwardKey(e, false);

    private void ForwardKey(KeyEventArgs e, bool down)
    {
        if (!_vm.IsControl || !IsActive || !Screen.IsKeyboardFocused) return;
        var key = e.Key switch
        {
            Key.System => e.SystemKey,                      // Alt combinations and F10
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key,
        };
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return;
        _vm.OnKey(vk, down);
        e.Handled = true; // also stops WPF from opening menus on Alt/F10
    }

    // ---- clipboard ----
    private void PollClipboard()
    {
        if (!IsActive || !_vm.IsControl) return;
        try { _vm.OnLocalClipboard(System.Windows.Clipboard.ContainsText() ? System.Windows.Clipboard.GetText() : null); }
        catch (System.Runtime.InteropServices.COMException) { /* clipboard locked by another process; retry next tick */ }
    }

    private void OnApplyClipboard(string text)
    {
        try { System.Windows.Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.COMException) { /* locked; skip this update */ }
    }
}
