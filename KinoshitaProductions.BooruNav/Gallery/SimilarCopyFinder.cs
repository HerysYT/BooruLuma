using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Nozomi;
using SkiaSharp;

namespace KinoshitaProductions.BooruNav.Gallery;

// Produces suggestions for human review. No result from this heuristic may hide a post.
public static class SimilarCopyFinder
{
    private const int MaximumCandidates = 160;
    private const int MaximumResults = 12;
    private const int GridSize = 16;

    internal static Task<IReadOnlyList<NozomiPost>> FindAsync(NozomiPost selected,
        IReadOnlyList<NozomiPost> candidates, ImageLoader loader, CancellationToken token)
    {
        // Snapshot only bounded cache entries before leaving the caller's context.
        var snapshot = candidates.Take(MaximumCandidates).Where(post => Eligible(selected, post))
            .Select(post => (Post: post, Bytes: CachedPoster(post, loader))).ToArray();
        var selectedBytes = CachedPoster(selected, loader);
        return Task.Run<IReadOnlyList<NozomiPost>>(() =>
        {
            var reference = Signature(selectedBytes);
            var matches = new List<NozomiPost>();
            foreach (var (post, bytes) in snapshot)
            {
                token.ThrowIfCancellationRequested();
                var reportedMatch = SameReportedHash(selected, post);
                // A video poster describes a single instant. Require an additional metadata clue.
                if (selected.IsVideo && !reportedMatch && !SameSpecificSource(selected, post)) continue;
                if (reportedMatch || reference is not null && Similar(reference, Signature(bytes)))
                    matches.Add(post);
            }
            return matches.OrderByDescending(post => (long)post.Width * post.Height)
                .Take(MaximumResults).ToArray();
        }, token);
    }

    private static bool Eligible(NozomiPost selected, NozomiPost post)
    {
        if (selected.MediaItems.Count != 1 || post.MediaItems.Count != 1 ||
            selected.NeedsAlbumDetails || post.NeedsAlbumDetails ||
            selected.SiteId == post.SiteId && selected.Id == post.Id || selected.IsVideo != post.IsVideo)
            return false;
        var left = selected.MediaItems[0];
        var right = post.MediaItems[0];
        if (left.Width <= 0 || left.Height <= 0 || right.Width <= 0 || right.Height <= 0) return false;
        if (Math.Abs((double)left.Width / left.Height / ((double)right.Width / right.Height) - 1) > 0.015)
            return false;
        if (left.DurationSeconds is > 0 && right.DurationSeconds is > 0 &&
            Math.Abs(left.DurationSeconds.Value - right.DurationSeconds.Value) > 0.25)
            return false;
        return true;
    }

    private static byte[]? CachedPoster(NozomiPost post, ImageLoader loader)
    {
        var url = post.ThumbnailUrl;
        var extension = Path.GetExtension(url.AbsolutePath).ToLowerInvariant();
        // A missing video thumbnail may fall back to the original media URL.
        if (post.IsVideo && url == post.MediaUrl ||
            extension is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".avif" or ".bmp")) return null;
        return loader.TryGetCachedThumbnailBytes(url);
    }

    private static bool SameReportedHash(NozomiPost left, NozomiPost right)
    {
        var hash = left.MediaItems[0].ReportedFileHash;
        return !string.IsNullOrWhiteSpace(hash) && left.SiteId == right.SiteId &&
            string.Equals(hash, right.MediaItems[0].ReportedFileHash, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameSpecificSource(NozomiPost left, NozomiPost right)
    {
        return SpecificSource(left.OriginalSource) is { } source && source == SpecificSource(right.OriginalSource);
    }

    private static string? SpecificSource(string? source)
    {
        if (!Uri.TryCreate(source?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https")) return null;
        var host = uri.Host.ToLowerInvariant().Replace("www.", "");
        var path = uri.AbsolutePath.TrimEnd('/');
        // Profile addresses and unsupported sources cannot establish this relationship.
        if (host is "x.com" or "twitter.com")
        {
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 3 && parts[1] == "status" && ulong.TryParse(parts[2], out _)
                ? "x.com/status/" + parts[2] : null;
        }
        if (host == "pixiv.net" && path.StartsWith("/artworks/", StringComparison.Ordinal) &&
            ulong.TryParse(path[10..], out _)) return host + path;
        return null;
    }

    public static byte[]? Signature(byte[]? data)
    {
        if (data is null) return null;
        using var stream = new MemoryStream(data, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            (long)codec.Info.Width * codec.Info.Height > 4 * 1024 * 1024 || codec.FrameCount > 1)
            return null;
        using var decoded = SKBitmap.Decode(codec);
        if (decoded is null) return null;
        using var grid = decoded.Resize(new SKImageInfo(GridSize, GridSize),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        if (grid is null) return null;
        var result = new byte[GridSize * GridSize * 4];
        var index = 0;
        for (var y = 0; y < GridSize; y++)
            for (var x = 0; x < GridSize; x++)
            {
                var color = grid.GetPixel(x, y);
                result[index++] = color.Red;
                result[index++] = color.Green;
                result[index++] = color.Blue;
                result[index++] = color.Alpha;
            }
        return result;
    }

    // Automatic grouping: tolerant to re-encoding, resizing and format changes (JPEG/PNG/GIF/video poster),
    // but a moved subject or different colours still change many grid cells.
    public static bool SameCopy(byte[] left, byte[]? right)
    {
        if (right is null || right.Length != left.Length) return false;
        var total = 0;
        var changed = 0;
        for (var i = 0; i < left.Length; i++)
        {
            if (i % 4 == 3) continue; // alpha
            var distance = Math.Abs(left[i] - right[i]);
            total += distance;
            if (distance > 48) changed++;
        }
        var colours = left.Length / 4 * 3;
        return total <= colours * 10 && changed <= colours / 20;
    }

    public static bool Similar(byte[] left, byte[]? right)
    {
        if (right is null) return false;
        var total = 0;
        var changed = 0;
        for (var i = 0; i < left.Length; i++)
        {
            var distance = Math.Abs(left[i] - right[i]);
            total += distance;
            if (distance > 24) changed++;
        }
        // RGB and alpha preserve colour variants that grayscale hashes can collapse.
        return total <= left.Length * 6 && changed <= left.Length / 32;
    }
}
