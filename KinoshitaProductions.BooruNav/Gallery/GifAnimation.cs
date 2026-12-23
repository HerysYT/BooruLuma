using System;
using System.IO;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace KinoshitaProductions.BooruNav.Gallery;

internal abstract class FrameAnimation : IDisposable
{
    public abstract TimeSpan CurrentDelay { get; }
    public abstract Bitmap DecodeNext();
    public abstract void Dispose();
}

/// <summary>Decodes one frame at a time. The full-size working bitmap keeps the previous frame for compositing.</summary>
internal sealed class GifAnimation : FrameAnimation
{
    private const int MaximumPixels = 16 * 1024 * 1024;
    private const int MaximumFrames = 10_000;
    private readonly SKCodec _codec;
    private readonly SKCodecFrameInfo[] _frames;
    private readonly SKBitmap _pixels;
    private readonly SKBitmap? _scaled;
    private int _index = -1;

    private GifAnimation(SKCodec codec, SKCodecFrameInfo[] frames, int decodeSize)
    {
        _codec = codec;
        _frames = frames;
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _pixels = new SKBitmap(info);
        var scale = Math.Min(1, (double)Math.Max(1, decodeSize) / Math.Max(info.Width, info.Height));
        if (scale < 1)
        {
            try
            {
                _scaled = new SKBitmap(new SKImageInfo(
                    Math.Max(1, (int)Math.Round(info.Width * scale)), Math.Max(1, (int)Math.Round(info.Height * scale)),
                    info.ColorType, info.AlphaType));
            }
            catch
            {
                _pixels.Dispose();
                throw;
            }
        }
    }

    public static bool IsGif(ReadOnlySpan<byte> data) => data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8);

    public static GifAnimation? TryOpen(byte[] data, int decodeSize)
    {
        var codec = SKCodec.Create(new MemoryStream(data, writable: false));
        if (codec is null)
            return null;
        try
        {
            var size = codec.Info;
            if (size.Width > 0 && size.Height > 0 && (long)size.Width * size.Height <= MaximumPixels &&
                codec.FrameCount is > 1 and <= MaximumFrames)
            {
                var frames = codec.FrameInfo;
                if (frames is { Length: > 1 })
                    return new GifAnimation(codec, frames, decodeSize);
            }
        }
        catch
        {
            codec.Dispose();
            throw;
        }
        codec.Dispose();
        return null;
    }

    public override TimeSpan CurrentDelay => TimeSpan.FromMilliseconds(_frames[_index].Duration < 20 ? 100 : _frames[_index].Duration);

    public override Bitmap DecodeNext()
    {
        var next = (_index + 1) % _frames.Length;
        var required = _frames[next].RequiredFrame;
        // Skia can reuse a decoded frame between RequiredFrame and next unless it restores an earlier canvas.
        var prior = required >= 0 && _index >= required && _index < next &&
            _frames[_index].DisposalMethod != SKCodecAnimationDisposalMethod.RestorePrevious ? _index : -1;
        var result = _codec.GetPixels(_pixels.Info, _pixels.GetPixels(), _pixels.RowBytes, new SKCodecOptions
        {
            FrameIndex = next,
            PriorFrame = prior
        });
        if (result != SKCodecResult.Success)
            throw new InvalidDataException($"Unable to decode GIF frame: {result}.");

        if (_scaled is { } scaled && !_pixels.ScalePixels(scaled, new SKSamplingOptions(SKFilterMode.Linear)))
            throw new InvalidDataException("Unable to scale GIF frame.");
        var output = _scaled ?? _pixels;
        var bitmap = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, output.GetPixels(),
            new PixelSize(output.Width, output.Height), new Vector(96, 96), output.RowBytes);
        _index = next;
        return bitmap;
    }

    public override void Dispose()
    {
        _scaled?.Dispose();
        _pixels.Dispose();
        _codec.Dispose();
    }
}
