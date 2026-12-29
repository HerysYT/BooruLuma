using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace KinoshitaProductions.BooruNav.Controls;

/// <summary>Offline image surface with pinch/wheel/double-tap zoom and deterministic bitmap cleanup.</summary>
internal sealed class LocalZoomImage : Panel, IZoomableImage
{
    private const double MaximumZoom = 8;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private Bitmap? _bitmap;
    private double _zoom = 1;
    private Vector _offset;

    public LocalZoomImage()
    {
        ClipToBounds = true;
        Children.Add(_image);
    }

    public bool CanZoom => IsVisible && _bitmap is not null;
    public bool IsZoomed => _zoom > 1 && IsVisible;
    public double ZoomLevel => _zoom;
    public Bitmap? CurrentBitmap => _bitmap;

    public void SetBitmap(Bitmap? bitmap, bool resetZoom)
    {
        var previous = _bitmap;
        _bitmap = bitmap;
        _image.Source = bitmap;
        if (resetZoom || bitmap is null)
            ResetZoom();
        else if (IsZoomed)
            ApplyZoom();
        if (!ReferenceEquals(previous, bitmap))
            previous?.Dispose();
    }

    public void Clear() => SetBitmap(null, resetZoom: true);

    public void ZoomAt(Point point, double factor)
    {
        if (!CanZoom || !double.IsFinite(factor))
            return;
        var zoom = Math.Clamp(_zoom * factor, 1, MaximumZoom);
        var fromCenter = point - Bounds.WithX(0).WithY(0).Center;
        _offset = fromCenter - (fromCenter - _offset) * (zoom / _zoom);
        _zoom = zoom;
        ApplyZoom();
    }

    public void MoveBy(Vector distance)
    {
        _offset += distance;
        ApplyZoom();
    }

    public void ToggleZoom(Point point)
    {
        if (IsZoomed) ResetZoom();
        else ZoomAt(point, 2.5);
    }

    public void ResetZoom()
    {
        _zoom = 1;
        ApplyZoom();
    }

    private void ApplyZoom()
    {
        if (_zoom <= 1 || _bitmap is not { Size: { Width: > 0, Height: > 0 } size } ||
            Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            _zoom = 1;
            _offset = default;
            _image.RenderTransform = null;
            return;
        }
        var shown = size * Math.Min(Bounds.Width / size.Width, Bounds.Height / size.Height) * _zoom;
        double freeX = Math.Max(0, (shown.Width - Bounds.Width) / 2);
        double freeY = Math.Max(0, (shown.Height - Bounds.Height) / 2);
        _offset = new Vector(Math.Clamp(_offset.X, -freeX, freeX), Math.Clamp(_offset.Y, -freeY, freeY));
        _image.RenderTransform = new MatrixTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_offset));
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (IsZoomed)
            ApplyZoom();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Clear();
        base.OnDetachedFromVisualTree(e);
    }
}
