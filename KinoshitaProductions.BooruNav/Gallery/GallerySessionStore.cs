using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace KinoshitaProductions.BooruNav.Gallery;

// Only the executed query and an anchor are stored, never the source's credentials or media URLs.
public sealed record GallerySession(string SiteId, string Query, int PageOffset = 0,
    uint? PostId = null, int IndexInPage = 0, double RowFraction = 0, int AspectFilter = 7)
{
    public int Version { get; init; } = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GroupDuplicates { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PopularFirst { get; init; }

    [JsonIgnore]
    public bool IsValid => Version == 1 && SiteId is { Length: > 0 and <= 512 } &&
        Uri.TryCreate(SiteId, UriKind.Absolute, out var site) && site.Scheme == Uri.UriSchemeHttps &&
        site.UserInfo.Length == 0 && site.Query.Length == 0 && site.Fragment.Length == 0 &&
        Query is { Length: <= 4096 } && !Query.Any(character => char.IsControl(character) && !char.IsWhiteSpace(character)) &&
        PageOffset >= 0 && PageOffset <= 10_000_000 && IndexInPage >= 0 && IndexInPage < 1000 &&
        double.IsFinite(RowFraction) && RowFraction >= 0 && RowFraction < 1 &&
        AspectFilter >= 0 && AspectFilter <= 7;
}

public sealed class GallerySessionStore(string path)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<GallerySession?> LoadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 65536) return null;
            var value = JsonSerializer.Deserialize<GallerySession>(await File.ReadAllTextAsync(path).ConfigureAwait(false));
            return value?.IsValid == true ? value : null;
        }
        catch (JsonException) { return null; }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(GallerySession value)
    {
        if (!value.IsValid) throw new ArgumentException("Invalid gallery session.", nameof(value));
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temporary = path + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(value)).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally { _gate.Release(); }
    }

    // Lifecycle checkpoint: a tiny local document, committed before the process can be suspended.
    // Async writes never capture the UI context, so waiting for their gate cannot deadlock it.
    public void SaveCheckpoint(GallerySession value)
    {
        if (!value.IsValid) throw new ArgumentException("Invalid gallery session.", nameof(value));
        _gate.Wait();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(value));
            File.Move(temporary, path, overwrite: true);
        }
        finally { _gate.Release(); }
    }
}
