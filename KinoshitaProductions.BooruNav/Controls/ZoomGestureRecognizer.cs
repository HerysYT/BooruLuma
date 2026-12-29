using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;

namespace KinoshitaProductions.BooruNav.Controls;

internal interface IZoomableImage
{
    bool CanZoom { get; }
    bool IsZoomed { get; }
    void ZoomAt(Point point, double factor);
    void MoveBy(Vector distance);
}

/// <summary>Two fingers zoom the image; one finger or the mouse moves it once enlarged.</summary>
public sealed class ZoomGestureRecognizer : GestureRecognizer
{
    // Below the 18 px of the swipe between posts, so moving an enlarged image never changes the post.
    private const double PanStart = 6;
    private readonly Dictionary<IPointer, Point> _touches = new();
    private Point _pressed;
    private bool _moving;

    public RemoteImage? Image
    {
        get => ZoomTarget as RemoteImage;
        set => ZoomTarget = value;
    }

    internal IZoomableImage? ZoomTarget { get; set; }

    /// <summary>True from the second finger until every finger is lifted.</summary>
    public bool IsPinching { get; private set; }

    protected override void PointerPressed(PointerPressedEventArgs e)
    {
        if (ZoomTarget is not { CanZoom: true } image || ZoomTarget is not Visual visual ||
            e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(visual).Properties.IsLeftButtonPressed ||
            _touches.Count == 2)
            return;
        if (_touches.Count == 0)
        {
            _pressed = e.GetPosition(visual);
            _moving = IsPinching = false;
        }
        _touches[e.Pointer] = e.GetPosition(visual);
        if (_touches.Count != 2)
            return;
        IsPinching = true;
        foreach (var (pointer, position) in _touches.ToArray())
        {
            Capture(pointer);
            // Taking the finger from the swipe can report it as lost.
            _touches[pointer] = position;
        }
        e.PreventGestureRecognition();
    }

    protected override void PointerMoved(PointerEventArgs e)
    {
        if (ZoomTarget is not { } image || ZoomTarget is not Visual visual || !_touches.TryGetValue(e.Pointer, out var previous))
            return;
        var current = e.GetPosition(visual);
        if (_touches.Count == 2)
        {
            var other = _touches.First(touch => !ReferenceEquals(touch.Key, e.Pointer)).Value;
            double before = Point.Distance(previous, other), after = Point.Distance(current, other);
            _touches[e.Pointer] = current;
            image.MoveBy((current - previous) / 2);
            if (before > 1 && after > 1)
                image.ZoomAt((current + other) / 2, after / before);
            e.Handled = true;
        }
        else if (image.IsZoomed)
        {
            if (!_moving && Point.Distance(_pressed, current) < PanStart)
                return;
            if (!_moving)
            {
                _moving = true;
                Capture(e.Pointer);
            }
            _touches[e.Pointer] = current;
            image.MoveBy(current - previous);
            e.Handled = true;
        }
    }

    protected override void PointerReleased(PointerReleasedEventArgs e) => _touches.Remove(e.Pointer);

    protected override void PointerCaptureLost(IPointer pointer) => _touches.Remove(pointer);
}
