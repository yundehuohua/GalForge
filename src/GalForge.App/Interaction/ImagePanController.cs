using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace GalForge.App.Interaction;

/// <summary>Handles drag-to-pan on zoomed ScrollViewers without hijacking double-clicks or scrollbars.</summary>
internal sealed class ImagePanController
{
    private const double DragThreshold = 4.0;

    private readonly ScrollViewer _scroller;
    private readonly Func<bool> _canStartPan;
    private readonly bool _requireMiddleOrPredicate;
    private IPointer? _capturedPointer;
    private Point _startPoint;
    private Vector _startOffset;
    private bool _pressed;
    private bool _dragging;

    public bool IsDragging => _dragging;

    public ImagePanController(ScrollViewer scroller, Func<bool> canStartPan, bool requireMiddleOrPredicate = false)
    {
        _scroller = scroller;
        _canStartPan = canStartPan;
        _requireMiddleOrPredicate = requireMiddleOrPredicate;
    }

    public bool OnPointerPressed(Control surface, PointerPressedEventArgs e)
    {
        if (!_scroller.IsVisible) return false;
        if (_scroller.Extent.Width <= _scroller.Viewport.Width + 0.5 &&
            _scroller.Extent.Height <= _scroller.Viewport.Height + 0.5)
        {
            return false;
        }
        if (IsInteractiveChrome(e.Source as Visual)) return false;

        var props = e.GetCurrentPoint(surface).Properties;
        bool allowed = _requireMiddleOrPredicate
            ? props.IsMiddleButtonPressed || (props.IsLeftButtonPressed && _canStartPan())
            : props.IsLeftButtonPressed && _canStartPan();
        if (!allowed) return false;

        _pressed = true;
        _dragging = false;
        _startPoint = e.GetPosition(surface);
        _startOffset = _scroller.Offset;
        _capturedPointer = e.Pointer;
        e.Pointer.Capture(surface);
        surface.Cursor = new Cursor(StandardCursorType.Hand);
        e.Handled = true;
        return true;
    }

    public bool OnPointerMoved(Control surface, PointerEventArgs e)
    {
        if (!_pressed || !ReferenceEquals(_capturedPointer, e.Pointer)) return false;
        var current = e.GetPosition(surface);
        var delta = current - _startPoint;
        if (!_dragging && Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
        {
            return true;
        }

        _dragging = true;
        double maxX = Math.Max(0, _scroller.Extent.Width - _scroller.Viewport.Width);
        double maxY = Math.Max(0, _scroller.Extent.Height - _scroller.Viewport.Height);
        double nextX = Math.Clamp(_startOffset.X - delta.X, 0, maxX);
        double nextY = Math.Clamp(_startOffset.Y - delta.Y, 0, maxY);
        _scroller.Offset = new Vector(nextX, nextY);
        e.Handled = true;
        return true;
    }

    public bool OnPointerReleased(Control surface, PointerReleasedEventArgs e)
    {
        if (!_pressed || !ReferenceEquals(_capturedPointer, e.Pointer)) return false;
        bool wasDragging = _dragging;
        Cancel(surface);
        if (wasDragging) e.Handled = true;
        return wasDragging;
    }

    public void Cancel(Control surface)
    {
        if (_capturedPointer is { } ptr)
        {
            _capturedPointer = null;
            try { ptr.Capture(null); } catch { }
        }
        _pressed = false;
        _dragging = false;
        surface.Cursor = Cursor.Default;
    }

    public static bool IsInteractiveChrome(Visual? visual) =>
        visual is not null &&
        visual.GetVisualAncestors().Append(visual).Any(static v =>
            v is ScrollBar or Button or ToggleButton or Slider or ComboBox or TextBox or NumericUpDown);
}
