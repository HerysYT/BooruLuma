using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using KinoshitaProductions.BooruNav.Boorus;

namespace KinoshitaProductions.BooruNav.Nozomi;

public sealed record NozomiMedia(Uri ThumbnailUrl, Uri PreviewUrl, Uri MediaUrl,
    bool IsVideo, int Width, int Height, string Extension)
{
    // Missing on older favorites. Refresh their metadata before trusting the download URL.
    public bool? HasOriginal { get; init; }

    public VideoPreview? VideoPreview { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileHash { get; init; }
    // Some providers report hashes that do not describe the served original.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReportedFileHash { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? FileSize { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DurationSeconds { get; init; }
}

public sealed record VideoPreview(Uri Url, int Width, int Height);

public sealed record NozomiPost(uint Id, IReadOnlyList<NozomiMedia> MediaItems, IReadOnlyList<string> Tags)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NeedsAlbumDetails { get; init; }
    public string SiteId { get; init; } = "https://nozomi.la/";
    public Uri? SourcePage { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalSource { get; init; }
    // Album name from gallery sites such as Hitomi.la; names the download folder.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; init; }
    // Author name from sites that do not publish it as a tag, such as Pixiv.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Artist { get; init; }
    /// <summary>The author's account, which finds all of their posts even after a change of name.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? ArtistId { get; init; }
    /// <summary>The author as a tag that can be searched or blocked. Pixiv artists append event notices after an "@", which change often.</summary>
    [JsonIgnore]
    public string? ArtistTag
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Artist)) return null;
            var name = Artist.Split('@', '＠')[0];
            return "artist:" + string.Join('_', (string.IsNullOrWhiteSpace(name) ? Artist : name)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        }
    }
    // Booru parent/child family (parent_id, or own id when has_children): moderators link versions of one image.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? FamilyId { get; init; }
    public ContentRating Rating { get; init; } = ContentRating.Unknown;
    public IReadOnlyDictionary<string, TagCategory> TagCategories { get; init; } = new Dictionary<string, TagCategory>();
    // English names of tags written in another language, such as on Pixiv.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? TagTranslations { get; init; }
    public Uri ThumbnailUrl => MediaItems[0].ThumbnailUrl;
    public Uri PreviewUrl => MediaItems[0].PreviewUrl;
    public Uri MediaUrl => MediaItems[0].MediaUrl;
    public Uri PostUrl => SourcePage ?? new($"https://nozomi.la/post/{Id}.html");
    public bool IsVideo => MediaItems[0].IsVideo;
    public int Width => MediaItems[0].Width;
    public int Height => MediaItems[0].Height;
}

public sealed record NozomiPage(IReadOnlyList<NozomiPost> Posts, int NextOffset, bool HasMore, int? TotalCount);
