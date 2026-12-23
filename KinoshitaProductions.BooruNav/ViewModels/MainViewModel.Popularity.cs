using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    /// <summary>Most popular first. Pixiv only orders for paid accounts, so there it shows only the popular works.</summary>
    public bool PopularFirst { get; private set; }

    public Task SetPopularFirstAsync(bool enabled)
    {
        if (PopularFirst == enabled)
            return Task.CompletedTask;
        CancelGalleryRestore();
        PopularFirst = enabled;
        OnPropertyChanged(nameof(PopularFirst));
        return IsFavoritesView ? Task.CompletedTask : SearchAsync();
    }

    /// <summary>Tags that often come with this one and are not on the post yet. Empty when the site has no such list.</summary>
    public async Task<IReadOnlyList<PostTagViewModel>> FindRelatedTagsAsync(NozomiPost post, string tag)
    {
        if (_tags is null || Sites.FirstOrDefault(site => site.Id == post.SiteId) is not { } site)
            return [];
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var present = post.Tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return (await _tags.RelatedAsync(site, tag, deadline.Token))
                .Where(related => !present.Contains(related.Name) && GetPostTagFilter(site.Id, related.Name) != PostTagFilterMode.Block)
                .Take(12).Select(related => new PostTagViewModel(related.Name, related.Category, related.Translation)
                    { Mode = GetPostTagFilter(site.Id, related.Name) }).ToArray();
        }
        catch (Exception error) when (error is HttpRequestException or InvalidDataException or JsonException or OperationCanceledException)
        {
            // A suggestion only. The tag that was tapped works without it.
            return [];
        }
    }
}
