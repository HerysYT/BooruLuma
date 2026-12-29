using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav.Controls;

public sealed class RemoteImage : Panel, IZoomableImage
{
    public static readonly StyledProperty<ImageRequest?> RequestProperty =
        AvaloniaProperty.Register<RemoteImage, ImageRequest?>(nameof(Request));
    public static readonly StyledProperty<Stretch> StretchProperty =
        AvaloniaProperty.Register<RemoteImage, Stretch>(nameof(Stretch), Stretch.Uniform);

    private readonly Image _image = new();
    private readonly TextBlock _status = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        TextAlignment = TextAlignment.Center,
        IsHitTestVisible = false
    };
    private readonly Button _retry = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(8),
        IsVisible = false,
        MinHeight = 48,
        MinWidth = 48
    };

    // Shown over a lighter picture while the sharper one is on its way.
    private ProgressBar? _progress;

    // A weak connection or a busy site recovers by itself, so the image keeps trying while it is on screen.
    // After the last delay the button appears too, for whoever does not want to wait for the next attempt.
    internal static TimeSpan[] RetryDelays { get; set; } = [.. new[] { 1, 2, 4, 8, 15 }.Select(seconds => TimeSpan.FromSeconds(seconds))];
    private readonly ImageLoader? _loader;
    private CancellationTokenSource? _load;
    private ImageRequest? _request;

    public RemoteImage() : this(null) { }

    public RemoteImage(ImageLoader? loader)
    {
        _loader = loader;
        ClipToBounds = true;
        Children.Add(_image);
        Children.Add(_status);
        Children.Add(_retry);
        _retry.Bind(ContentControl.ContentProperty, new Binding("[Gallery_RetryImage]")
        {
            Source = LocalizationService.Instance
        });
        _retry.Bind(AutomationProperties.NameProperty, new Binding("[Gallery_RetryImage]")
        {
            Source = LocalizationService.Instance
        });
        _retry.Click += (_, e) =>
        {
            e.Handled = true;
            UpdateImage(force: true);
        };
    }

    public ImageRequest? Request { get => GetValue(RequestProperty); set => SetValue(RequestProperty, value); }
    public Stretch Stretch { get => GetValue(StretchProperty); set => SetValue(StretchProperty, value); }
    public int DecodeSize { get; set; } = 400;
    public bool IsThumbnail { get; set; }

    private const double MaximumZoom = 8;
    private double _zoom = 1;
    private Vector _offset;

    public bool CanZoom => IsVisible && _image.Source is not null;
    public bool IsZoomed => _zoom > 1 && IsVisible;

    /// <summary>Multiplies the zoom and keeps the given point of the image under the finger or cursor.</summary>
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

    /// <summary>A double tap enlarges that point, or returns to the whole image.</summary>
    public void ToggleZoom(Point point)
    {
        if (IsZoomed) ResetZoom();
        else ZoomAt(point, 2.5);
    }

    private void ResetZoom()
    {
        _zoom = 1;
        ApplyZoom();
    }

    private void ApplyZoom()
    {
        if (_zoom <= 1 || _image.Source is not { Size: { Width: > 0, Height: > 0 } size })
        {
            _zoom = 1;
            _offset = default;
            _image.RenderTransform = null;
            return;
        }
        // Never lets an edge of the image come away from the screen, or a side that fits leave the center.
        var shown = size * Math.Min(Bounds.Width / size.Width, Bounds.Height / size.Height) * _zoom;
        double freeX = Math.Max(0, (shown.Width - Bounds.Width) / 2), freeY = Math.Max(0, (shown.Height - Bounds.Height) / 2);
        _offset = new Vector(Math.Clamp(_offset.X, -freeX, freeX), Math.Clamp(_offset.Y, -freeY, freeY));
        _image.RenderTransform = new MatrixTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_offset));
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (IsZoomed)
            ApplyZoom();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateImage();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Reset();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RequestProperty)
            UpdateImage();
        else if (change.Property == StretchProperty)
            _image.Stretch = Stretch;
    }

    private void UpdateImage(bool force = false)
    {
        if (!this.IsAttachedToVisualTree() || !force && Request == _request)
            return;

        // The original replaces its own preview without a blank screen in between.
        var keepImage = Request is { IsOriginal: true } original && original.Fallback == _request?.Url ||
            Request?.Replaces is { } cover && cover == _request?.Url;
        Reset(keepImage);
        if (Request is not { } request)
            return;

        if ((_loader ?? App.Services?.GetService<ImageLoader>()) is not { } loader)
            return;

        _request = request;
        var load = new CancellationTokenSource();
        _load = load;
        ShowProgress(_image.Source is not null);
        _status.Text = IsThumbnail || _image.Source is not null ? null : LocalizationService.Instance.Get("Gallery_LoadingImage");
        _ = LoadAsync(loader, request, load);
    }

    private async Task LoadAsync(ImageLoader loader, ImageRequest request, CancellationTokenSource load)
    {
        var token = load.Token;
        try
        {
            var pending = KeepTryingAsync(() => LoadOnceAsync(loader, request, token), load,
                IsThumbnail || request.Fallback == request.Url ? null : request.Fallback, loader);
            if (!IsThumbnail && !pending.IsCompletedSuccessfully &&
                request.Fallback is { } preview && preview != request.Url)
            {
                try
                {
                    // An animation is a large file, so its still picture is worth its own download.
                    if (await (Ugoira.Is(request.Url) && !Ugoira.Is(preview)
                        ? loader.LoadAsync(preview, 0, 0, DecodeSize, true, token)!
                        : loader.LoadCachedThumbnailAsync(preview, token)) is { } placeholder)
                    {
                        // The gallery cover may already be on screen in a larger size.
                        if (pending.IsCompletedSuccessfully ||
                            _image.Source is Bitmap shown && shown.PixelSize.Width > placeholder.PixelSize.Width)
                            placeholder.Dispose();
                        else
                        {
                            Display(placeholder, load, token);
                            if (ReferenceEquals(_load, load))
                                ShowProgress(true);
                        }
                    }
                }
                catch (Exception error)
                {
                    if (!token.IsCancellationRequested)
                        Trace.TraceWarning("Unable to decode cached preview: {0}", error.Message);
                }
            }

            (Bitmap Bitmap, FrameAnimation? Animation) result;
            try
            {
                result = await pending;
            }
            catch (Exception) when (!token.IsCancellationRequested && request.Fallback is { } fallback && fallback != request.Url)
            {
                if (ReferenceEquals(_load, load) && _image.Source is not null)
                {
                    _retry.IsVisible = request.IsOriginal || request.Replaces is not null;
                    return;
                }
                result = await KeepTryingAsync(async () => ((await loader.LoadAsync(fallback, 0, 0, DecodeSize, true, token)), (FrameAnimation?)null), load);
            }

            using var animation = result.Animation;
            Display(result.Bitmap, load, token);
            if (animation is not null)
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(animation.CurrentDelay, token);
                    while (!IsEffectivelyVisible)
                        await Task.Delay(250, token);

                    var frame = await Task.Run(animation.DecodeNext, token);
                    Display(frame, load, token);
                }
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_load, load))
            {
                if (_image.Source is null)
                    _status.Text = LocalizationService.Instance.Get("Gallery_ImageUnavailable");
                _retry.IsVisible = true;
                Trace.TraceWarning("Unable to load gallery image: {0}", ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_load, load))
            {
                _load = null;
                ShowProgress(false);
            }
            load.Dispose();
        }
    }

    private async Task<(Bitmap Bitmap, FrameAnimation? Animation)> KeepTryingAsync(
        Func<Task<(Bitmap, FrameAnimation?)>> attempt, CancellationTokenSource load,
        Uri? otherPicture = null, ImageLoader? loader = null)
    {
        var token = load.Token;
        for (var round = 0; ; round++)
        {
            if (round > 0)
            {
                while (!IsEffectivelyVisible)
                    await Task.Delay(250, token);
            }
            try { return await attempt(); }
            catch (Exception error) when (!token.IsCancellationRequested && !IsPermanent(error)) { }
            // An empty screen eventually shows the other picture of the post while this one keeps trying.
            if (round == RetryDelays.Length && _image.Source is null && otherPicture is not null && loader is not null)
            {
                try { Display(await loader.LoadAsync(otherPicture, 0, 0, DecodeSize, true, token), load, token); }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    Trace.TraceWarning("Unable to load the other picture: {0}", error.GetType().Name);
                }
            }
            if (ReferenceEquals(_load, load))
            {
                ShowProgress(true);
                _retry.IsVisible = round >= RetryDelays.Length;
            }
            var delay = RetryDelays.Length > 0
                ? RetryDelays[Math.Min(round, RetryDelays.Length - 1)]
                : TimeSpan.FromSeconds(15);
            await Task.Delay(delay, token);
        }
    }

    // Trying again cannot help when the file does not exist or is larger than the app accepts.
    private static bool IsPermanent(Exception error) => error is InvalidDataException or
        HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone };

    private async Task<(Bitmap Bitmap, FrameAnimation? Animation)> LoadOnceAsync(ImageLoader loader,
        ImageRequest request, CancellationToken token)
    {
        if (!IsThumbnail && request.AnimateGif)
            return await loader.LoadAnimatedPreviewAsync(request.Url, request.Width, request.Height,
                request.IsOriginal ? OriginalDecodeSize(request) : DecodeSize, token);
        return (await loader.LoadAsync(request.Url, request.Width, request.Height,
            request.IsOriginal ? OriginalDecodeSize(request) : DecodeSize, IsThumbnail, token), null);
    }

    // Full detail for zooming, within about 64 MB of memory. Long comic strips keep their width.
    private static int OriginalDecodeSize(ImageRequest request)
    {
        const double pixels = 4096d * 4096;
        double longest = Math.Max(request.Width, request.Height), area = (double)request.Width * request.Height;
        return area <= 0 ? 4096 : (int)Math.Min(16384, longest * Math.Min(1, Math.Sqrt(pixels / area)));
    }

    private void Display(Bitmap bitmap, CancellationTokenSource load, CancellationToken token)
    {
        // A recycled cell may already represent a different post when this decode finishes.
        if (!ReferenceEquals(_load, load) || token.IsCancellationRequested)
        {
            bitmap.Dispose();
            return;
        }

        var previous = _image.Source as Bitmap;
        _image.Source = bitmap;
        _status.Text = null;
        _retry.IsVisible = false;
        ShowProgress(false);
        previous?.Dispose();
    }

    private void ShowProgress(bool visible)
    {
        if (_progress is null)
        {
            if (!visible)
                return;
            _progress = new ProgressBar
            {
                Height = 3, MinHeight = 3, VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false,
                Foreground = new SolidColorBrush(Color.Parse("#DFACF8"))
            };
            Children.Add(_progress);
        }
        _progress.IsVisible = _progress.IsIndeterminate = visible;
    }

    private void Reset(bool keepImage = false)
    {
        var load = _load;
        _load = null;
        _request = null;
        load?.Cancel();
        if (!keepImage)
        {
            var bitmap = _image.Source as Bitmap;
            _image.Source = null;
            bitmap?.Dispose();
            ResetZoom();
        }
        ShowProgress(false);
        _status.Text = null;
        _retry.IsVisible = false;
    }
}
