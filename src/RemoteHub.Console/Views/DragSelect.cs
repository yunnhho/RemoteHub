using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RemoteHub.Console.Views;

/// <summary>
/// Explorer-like selection for a ListView (SelectionMode Extended): dragging from a row or from the empty area selects the
/// rows passed over, scrolling at the edges. Clicks, Ctrl and Shift keep their usual meaning.
/// </summary>
public static class DragSelect
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(DragSelect), new PropertyMetadata(false, OnIsEnabledChanged));
    public static bool GetIsEnabled(DependencyObject o) => (bool)o.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject o, bool value) => o.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        if (o is not ListView list || e.NewValue is not true) return;
        Point? pressed = null;
        list.PreviewMouseLeftButtonDown += (_, m) =>
            pressed = m.ClickCount == 1 && Keyboard.Modifiers == ModifierKeys.None && IsRowArea(list, m.OriginalSource) ? m.GetPosition(list) : null;
        list.PreviewMouseLeftButtonUp += (_, _) => pressed = null;
        list.PreviewMouseMove += (_, m) =>
        {
            if (pressed is not { } start || m.LeftButton != MouseButtonState.Pressed) return;
            var now = m.GetPosition(list);
            if (Math.Abs(now.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(now.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            pressed = null;
            new RubberBand(list, start).Begin(now);
            m.Handled = true;
        };
    }

    /// <summary>Not on the column headers or a scroll bar.</summary>
    private static bool IsRowArea(ListView list, object source)
    {
        for (var o = source as DependencyObject; o != null && o != list; o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o))
            if (o is GridViewHeaderRowPresenter or ScrollBar) return false;
        return true;
    }
}

/// <summary>One drag. Takes the mouse capture from the ListView, whose own handling would select only the row under the mouse.</summary>
internal sealed class RubberBand : Adorner
{
    private const double TopEdge = 40, BottomEdge = 8; // the top one lies below the column headers
    private static readonly Brush Fill = new SolidColorBrush(Color.FromArgb(0x26, 0x00, 0x5F, 0xB8));
    private static readonly Pen Edge = new(new SolidColorBrush(Color.FromRgb(0x00, 0x5F, 0xB8)), 1);
    private readonly ListView _list;
    private readonly ScrollViewer? _scroll;
    private readonly FrameworkElement? _rows; // viewport of the rows
    private readonly DispatcherTimer _edgeScroll = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private readonly Point _start;
    private readonly double _startOffset;
    private readonly int _anchor;
    private Point _now;
    private HashSet<object> _picked = new(); // items, not indexes: the list may be refreshed during the drag

    static RubberBand()
    {
        Fill.Freeze();
        Edge.Freeze();
    }

    public RubberBand(ListView list, Point start) : base(list)
    {
        _list = list;
        _start = _now = start;
        var presenter = Find<ItemsPresenter>(list);
        for (DependencyObject? o = presenter; o != null && o != list; o = VisualTreeHelper.GetParent(o))
        {
            if (o is ScrollContentPresenter p) _rows ??= p;
            if (o is ScrollViewer s) _scroll ??= s;
        }
        _startOffset = _scroll?.VerticalOffset ?? 0;
        _anchor = RowAt(start);
        _list.UnselectAll();
        _edgeScroll.Tick += (_, _) => ScrollAtEdge();
    }

    public void Begin(Point now)
    {
        var layer = AdornerLayer.GetAdornerLayer(_list);
        layer?.Add(this);
        MouseMove += (_, e) => MoveTo(e.GetPosition(_list));
        MouseLeftButtonUp += (_, _) => ReleaseMouseCapture();
        LostMouseCapture += (_, _) =>
        {
            _edgeScroll.Stop();
            layer?.Remove(this);
        };
        if (!CaptureMouse())
        {
            layer?.Remove(this);
            return;
        }
        _edgeScroll.Start();
        MoveTo(now);
    }

    public void MoveTo(Point now)
    {
        _now = now;
        int end = RowAt(now);
        int from = Math.Max(0, Math.Min(_anchor, end)), to = Math.Min(_list.Items.Count - 1, Math.Max(_anchor, end));
        var picked = new HashSet<object>();
        for (int i = from; i <= to; i++) picked.Add(_list.Items[i]);
        foreach (var item in _picked) if (!picked.Contains(item)) _list.SelectedItems.Remove(item);
        foreach (var item in picked) if (!_picked.Contains(item)) _list.SelectedItems.Add(item);
        _picked = picked;
        InvalidateVisual();
    }

    /// <summary>Index of the row at this height, whatever the column; the item count below the last row.</summary>
    private int RowAt(Point p) => RowContainerAt(p) is { } row ? _list.ItemContainerGenerator.IndexFromContainer(row) : _list.Items.Count;

    private ListViewItem? RowContainerAt(Point p)
    {
        if (_rows == null) return null;
        var y = Math.Clamp(_list.TranslatePoint(p, _rows).Y, 0, Math.Max(0, _rows.ActualHeight - 1));
        for (var o = VisualTreeHelper.HitTest(_rows, new Point(_rows.ActualWidth / 2, y))?.VisualHit; o != null && o != _list; o = VisualTreeHelper.GetParent(o))
            if (o is ListViewItem row) return row;
        return null;
    }

    private void ScrollAtEdge()
    {
        if (_scroll == null) return;
        if (_now.Y < TopEdge) _scroll.LineUp();
        else if (_now.Y > _list.ActualHeight - BottomEdge) _scroll.LineDown();
        else return;
        _list.UpdateLayout();
        MoveTo(_now);
    }

    protected override void OnRender(DrawingContext dc)
    {
        // The start scrolls away with its row (the list scrolls by whole rows).
        var rowHeight = (_rows == null ? null : RowContainerAt(_rows.TranslatePoint(new Point(0, 0), _list)))?.ActualHeight ?? 0;
        var startY = _start.Y - ((_scroll?.VerticalOffset ?? 0) - _startOffset) * rowHeight;
        var bounds = new Rect(0, 0, _list.ActualWidth, _list.ActualHeight);
        var band = Rect.Intersect(new Rect(new Point(_start.X, startY), _now), bounds);
        if (!band.IsEmpty) dc.DrawRectangle(Fill, Edge, band);
    }

    private static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if ((child as T ?? Find<T>(child)) is { } found) return found;
        }
        return null;
    }
}
