using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace KinoshitaProductions.BooruNav.Gallery;

/// <summary>Pixiv animations ("ugoira"): a ZIP of still frames. The frame times travel in the address fragment.</summary>
internal static class Ugoira
{
    private const string Marker = "#ugoira=";
    private const int MaximumFrames = 5000;
    private const int MaximumFrameBytes = 32 * 1024 * 1024;

    public static Uri Address(Uri zip, IEnumerable<int> delays) =>
        new(zip.GetLeftPart(UriPartial.Query) + Marker + string.Join(',', delays));

    public static bool Is(Uri? url) => url is { IsAbsoluteUri: true } && url.Fragment.StartsWith(Marker, StringComparison.Ordinal);

    public static int[] Delays(Uri url) => !Is(url) ? [] : url.Fragment[Marker.Length..].Split(',')
        .Select(text => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var delay) ? Math.Clamp(delay, 10, 60_000) : 100)
        .ToArray();

    internal static ZipArchive Open(byte[] zip, out ZipArchiveEntry[] frames)
    {
        var archive = new ZipArchive(new MemoryStream(zip, writable: false));
        frames = archive.Entries.Where(entry => entry.Length is > 0 and <= MaximumFrameBytes)
            .OrderBy(entry => entry.FullName, StringComparer.Ordinal).ToArray();
        if (frames.Length is > 0 and <= MaximumFrames)
            return archive;
        archive.Dispose();
        throw new InvalidDataException("The animation has no usable frames.");
    }

    internal static byte[] Read(ZipArchiveEntry frame)
    {
        using var input = frame.Open();
        var data = new byte[frame.Length];
        input.ReadExactly(data);
        return data;
    }

    /// <summary>Joins the frames into one animated WebP, which phones and browsers can play.</summary>
    public static byte[] ToWebP(byte[] zip, IReadOnlyList<int> delays, CancellationToken token)
    {
        using var archive = Open(zip, out var frames);
        SKSizeI size;
        using (var first = Decode(Read(frames[0])))
            size = new SKSizeI(first.Width, first.Height);
        var encoded = new byte[frames.Length][];
        var alpha = 0;
        // Half of the processors: this runs while the reader keeps browsing.
        Parallel.For(0, frames.Length, new ParallelOptions
        {
            CancellationToken = token, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2)
        }, index =>
        {
            byte[] data;
            lock (archive)
                data = Read(frames[index]);
            using var bitmap = Decode(data);
            if (bitmap.Width != size.Width || bitmap.Height != size.Height)
                throw new InvalidDataException("The animation has frames of different sizes.");
            using var image = bitmap.Encode(SKEncodedImageFormat.Webp, 90) ??
                throw new InvalidDataException("Unable to encode the animation.");
            var chunks = ImageChunks(image.ToArray(), out var transparent);
            if (transparent)
                Interlocked.Exchange(ref alpha, 1);
            encoded[index] = chunks;
        });

        using var output = new MemoryStream();
        output.Write("RIFF\0\0\0\0WEBP"u8);
        Span<byte> header = stackalloc byte[16];
        header.Clear();
        header[0] = (byte)(0x02 | alpha << 4);
        WriteSize(header[4..], size);
        WriteChunk(output, "VP8X"u8, header[..10], []);
        header.Clear();
        WriteChunk(output, "ANIM"u8, header[..6], []);
        for (var index = 0; index < encoded.Length; index++)
        {
            header.Clear();
            WriteSize(header[6..], size);
            WriteInt24(header[12..], index < delays.Count ? delays[index] : 100);
            header[15] = 0x02; // Replace the previous frame instead of blending over it.
            WriteChunk(output, "ANMF"u8, header, encoded[index]);
        }
        var result = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)(result.Length - 8));
        return result;
    }

    private static SKBitmap Decode(byte[] data) => SKBitmap.Decode(data) ??
        throw new InvalidDataException("Unable to decode a frame of the animation.");

    // A still WebP file holds the picture in VP8/VP8L, plus ALPH when lossy and transparent.
    private static byte[] ImageChunks(ReadOnlySpan<byte> file, out bool alpha)
    {
        alpha = false;
        using var chunks = new MemoryStream();
        for (var offset = 12; offset + 8 <= file.Length;)
        {
            var name = file.Slice(offset, 4);
            var length = 8 + BinaryPrimitives.ReadInt32LittleEndian(file[(offset + 4)..]);
            length += length & 1;
            if (length < 8 || offset + length > file.Length)
                break;
            if (name.SequenceEqual("ALPH"u8) || name.SequenceEqual("VP8 "u8) || name.SequenceEqual("VP8L"u8))
            {
                alpha |= !name.SequenceEqual("VP8 "u8);
                chunks.Write(file.Slice(offset, length));
            }
            offset += length;
        }
        return chunks.Length > 0 ? chunks.ToArray() : throw new InvalidDataException("Unable to encode the animation.");
    }

    // Image chunks are already padded, so the payload always has an even size.
    private static void WriteChunk(Stream output, ReadOnlySpan<byte> name, ReadOnlySpan<byte> header, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, header.Length + data.Length);
        output.Write(name);
        output.Write(length);
        output.Write(header);
        output.Write(data);
    }

    private static void WriteSize(Span<byte> target, SKSizeI size)
    {
        WriteInt24(target, size.Width - 1);
        WriteInt24(target[3..], size.Height - 1);
    }

    private static void WriteInt24(Span<byte> target, int value)
    {
        target[0] = (byte)value;
        target[1] = (byte)(value >> 8);
        target[2] = (byte)(value >> 16);
    }
}

internal sealed class UgoiraAnimation : FrameAnimation
{
    private readonly ZipArchive _archive;
    private readonly ZipArchiveEntry[] _frames;
    private readonly int[] _delays;
    private readonly int _decodeSize;
    private int _index = -1;

    public UgoiraAnimation(byte[] zip, int[] delays, int decodeSize)
    {
        _archive = Ugoira.Open(zip, out _frames);
        _delays = delays;
        _decodeSize = Math.Max(1, decodeSize);
    }

    public override TimeSpan CurrentDelay => TimeSpan.FromMilliseconds(_index < _delays.Length ? _delays[_index] : 100);

    public override Bitmap DecodeNext()
    {
        _index = (_index + 1) % _frames.Length;
        var data = Ugoira.Read(_frames[_index]);
        using var codec = SKCodec.Create(new MemoryStream(data, writable: false)) ??
            throw new InvalidDataException("Unable to decode a frame of the animation.");
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        using var stream = new MemoryStream(data, writable: false);
        return Math.Max(width, height) <= _decodeSize ? new Bitmap(stream)
            : width >= height ? Bitmap.DecodeToWidth(stream, _decodeSize) : Bitmap.DecodeToHeight(stream, _decodeSize);
    }

    public override void Dispose() => _archive.Dispose();
}
