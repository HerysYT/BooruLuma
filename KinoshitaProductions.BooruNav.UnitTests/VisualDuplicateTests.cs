using KinoshitaProductions.BooruNav.Gallery;
using Shouldly;
using SkiaSharp;
using Xunit;

namespace KinoshitaProductions.BooruNav.UnitTests;

public sealed class VisualDuplicateTests
{
    private static byte[] Draw(int width, int height, SKEncodedImageFormat format, int quality, bool flip = false)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.SkyBlue);
            using var paint = new SKPaint { Color = SKColors.OrangeRed, IsAntialias = true };
            float x = flip ? width * 0.7f : width * 0.3f;
            canvas.DrawCircle(x, height * 0.4f, width * 0.2f, paint);
            paint.Color = SKColors.DarkGreen;
            canvas.DrawRect(0, height * 0.75f, width, height * 0.25f, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(format, quality).ToArray();
    }

    [Fact]
    public void Same_picture_matches_across_resolution_and_format()
    {
        var original = SimilarCopyFinder.Signature(Draw(300, 400, SKEncodedImageFormat.Jpeg, 90))!;
        SimilarCopyFinder.SameCopy(original, SimilarCopyFinder.Signature(Draw(150, 200, SKEncodedImageFormat.Jpeg, 40)))
            .ShouldBeTrue();
        SimilarCopyFinder.SameCopy(original, SimilarCopyFinder.Signature(Draw(225, 300, SKEncodedImageFormat.Png, 100)))
            .ShouldBeTrue();
    }

    [Fact]
    public void Different_picture_does_not_match()
    {
        var original = SimilarCopyFinder.Signature(Draw(300, 400, SKEncodedImageFormat.Jpeg, 90))!;
        SimilarCopyFinder.SameCopy(original, SimilarCopyFinder.Signature(Draw(300, 400, SKEncodedImageFormat.Jpeg, 90, flip: true)))
            .ShouldBeFalse();
    }
}
