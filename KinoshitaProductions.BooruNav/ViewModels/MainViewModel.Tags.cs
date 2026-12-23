using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    private CancellationTokenSource? _tagRequest;
    public IReadOnlyList<PostTagViewModel> SelectedTagItems { get; private set; } = [];
    public IReadOnlyList<PostTagGroup> SelectedTagGroups { get; private set; } = [];
    public bool HasSelectedTagItems => SelectedTagGroups.Count > 0;
    private static readonly TagCategory[] TagOrder =
        [TagCategory.Artist, TagCategory.Character, TagCategory.Copyright, TagCategory.General, TagCategory.Metadata];
    // Some sites file these under general tags, or do not classify tags at all.
    private static readonly HashSet<string> MediaTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "animated", "animated_gif", "gif", "video", "webm", "mp4", "sound", "has_audio", "audio", "no_sound", "loop",
        "looping_animation", "highres", "absurdres", "incredibly_absurdres", "lowres", "ugoira", "うごイラ"
    };
    // A tag the site does not classify is listed with the normal ones.
    private static TagCategory GroupOf(PostTagViewModel tag) =>
        tag.Category == TagCategory.Unknown ? TagCategory.General : tag.Category;
    private static TagCategory CategoryOf(NozomiPost post, string name, TagCategory category) =>
        category is TagCategory.Unknown or TagCategory.General && MediaTags.Contains(name) ? TagCategory.Metadata
        // Pixiv has a single kind of tag.
        : post.SiteId == BooruSite.Pixiv.Id && TagNames.KindOf(name, post.TagTranslations?.GetValueOrDefault(name)) is var kind and not TagCategory.Unknown ? kind
        : category;

    private void UpdateSelectedTags()
    {
        _tagRequest?.Cancel();
        _tagRequest?.Dispose();
        _tagRequest = null;
        var post = SelectedPost;
        SetSelectedTags(post, post?.TagCategories);
        if (post is null || _remote is null || !post.Tags.Any(tag => post.TagCategories?.ContainsKey(tag) != true) ||
            Sites.FirstOrDefault(site => site.Id == post.SiteId) is not { Engine: BooruEngine.Dapi } site)
            return;
        _tagRequest = new CancellationTokenSource();
        _ = LoadSelectedTagsAsync(post, site, _tagRequest.Token);
    }

    private async Task LoadSelectedTagsAsync(NozomiPost post, BooruSite site, CancellationToken token)
    {
        try
        {
            var categories = await _remote!.GetTagCategoriesAsync(site, post.Tags, token, post.Id);
            if (!token.IsCancellationRequested && ReferenceEquals(SelectedPost, post))
            {
                var merged = new Dictionary<string, TagCategory>(categories, StringComparer.Ordinal);
                if (post.TagCategories is { } stored)
                    foreach (var pair in stored)
                        merged[pair.Key] = pair.Value;
                SetSelectedTags(post, merged);
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException or
            InvalidDataException or JsonException or XmlException or ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            // Tag metadata is optional. The post and its original tags remain usable when the tag API fails.
        }
    }

    private void SetSelectedTags(NozomiPost? post, IReadOnlyDictionary<string, TagCategory>? categories)
    {
        SelectedTagItems = (post?.Tags ?? []).Distinct(StringComparer.Ordinal)
            .Select(name => new PostTagViewModel(name, CategoryOf(post!, name, categories?.GetValueOrDefault(name) ?? TagCategory.Unknown),
                post?.TagTranslations?.GetValueOrDefault(name)))
            .Concat(post?.ArtistTag is { } artist ? [new PostTagViewModel(artist, TagCategory.Artist) { Label = post.Artist!, CanInclude = post.ArtistId is not null }] : [])
            .OrderBy(tag => Array.IndexOf(TagOrder, GroupOf(tag)))
            .ThenBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase).ThenBy(tag => tag.Name, StringComparer.Ordinal).ToArray();
        var groups = SelectedTagItems.GroupBy(GroupOf)
            .Select(group => new PostTagGroup(_text.Get("Gallery_TagCategory" + group.Key), group.ToArray())).ToList();
        SelectedTagGroups = groups;
        OnPropertyChanged(nameof(SelectedTagItems));
        OnPropertyChanged(nameof(SelectedTagGroups));
        OnPropertyChanged(nameof(HasSelectedTagItems));
    }
}
