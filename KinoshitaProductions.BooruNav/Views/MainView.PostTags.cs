using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private readonly Dictionary<string, PostTagFilterMode> _postTagChanges = new(StringComparer.OrdinalIgnoreCase);
    private NozomiPost? _postTagTarget;
    private bool _applyingPostTags;
    private int _relatedTagRequest;

    private void OnOpenPostTags(object? sender, RoutedEventArgs e)
    {
        if (Gallery is not { SelectedPost: { } post } model || _postTagTarget is not null)
            return;

        _postTagTarget = post;
        DismissTagSuggestions();
        RefreshPostTagModes(model);
        Classes.Add("post-tags-open");
        PreviewTagScroll.Offset = default;
        ApplyPostTagsButton.Focus();
    }

    private void RefreshPostTagModes(MainViewModel model)
    {
        if (_postTagTarget is not { } post)
            return;
        if (!ReferenceEquals(model.SelectedPost, post))
        {
            if (!_applyingPostTags)
                ClosePostTagPanel();
            return;
        }

        foreach (var tag in model.SelectedTagItems)
            tag.Mode = _postTagChanges.TryGetValue(tag.Name, out var mode)
                ? mode : model.GetPostTagFilter(post.SiteId, tag.Name);
    }

    private void OnTagClick(object? sender, RoutedEventArgs e)
    {
        if (_applyingPostTags || _postTagTarget is not { } post ||
            Gallery is not { } model || sender is not Button { DataContext: PostTagViewModel tag })
            return;

        var next = tag.Mode switch
        {
            PostTagFilterMode.Neutral when tag.CanInclude => PostTagFilterMode.Include,
            PostTagFilterMode.Neutral => PostTagFilterMode.Block,
            PostTagFilterMode.Include => PostTagFilterMode.Block,
            _ => PostTagFilterMode.Neutral
        };
        if (next == model.GetPostTagFilter(post.SiteId, tag.Name))
            _postTagChanges.Remove(tag.Name);
        else
            _postTagChanges[tag.Name] = next;
        foreach (var item in model.SelectedTagItems.Where(item => StringComparer.OrdinalIgnoreCase.Equals(item.Name, tag.Name)))
            item.Mode = next;
        PostTagError.IsVisible = false;
        if (model.SelectedTagItems.Contains(tag))
        {
            if (next == PostTagFilterMode.Include)
                _ = ShowRelatedTagsAsync(model, post, tag);
        }
        else
            tag.Mode = next;
    }

    private async Task ShowRelatedTagsAsync(MainViewModel model, NozomiPost post, PostTagViewModel tag)
    {
        var request = ++_relatedTagRequest;
        var found = await model.FindRelatedTagsAsync(post, tag.Name);
        if (request != _relatedTagRequest || found.Count == 0 || !ReferenceEquals(_postTagTarget, post))
            return;
        // Choices from the previous list stay in sight until they are applied.
        var chosen = (RelatedTags.ItemsSource?.OfType<PostTagViewModel>() ?? []).Where(item => _postTagChanges.ContainsKey(item.Name)).ToArray();
        RelatedTags.ItemsSource = chosen.Concat(found.Where(item => !chosen.Any(other => other.Name == item.Name))).ToArray();
        RelatedTagsTitle.Text = string.Format(LocalizationService.Instance.Get("Gallery_RelatedTags"), tag.Label);
        RelatedTagsPanel.IsVisible = true;
    }

    private async void OnApplyPostTags(object? sender, RoutedEventArgs e) => await ApplyAndClosePostTagsAsync();

    private async Task ApplyAndClosePostTagsAsync()
    {
        if (_applyingPostTags || Gallery is not { } model || _postTagTarget is not { } post)
            return;
        if (_postTagChanges.Count == 0)
        {
            ClosePostTagPanel();
            PostTagsButton.Focus();
            return;
        }

        var site = model.Sites.FirstOrDefault(item => item.Id == post.SiteId);
        if (site is null)
        {
            ClosePostTagPanel();
            model.ActionMessage = LocalizationService.Instance.Get("Booru_SourceRemoved");
            return;
        }

        string query;
        _applyingPostTags = true;
        PostTagPanel.IsEnabled = ApplyPostTagsButton.IsEnabled = false;
        PostTagError.IsVisible = false;
        try
        {
            query = await model.ApplyPostTagFiltersAsync(site.Id, _postTagChanges);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to apply post tags: {0}", error.GetType().Name);
            PostTagError.IsVisible = ReferenceEquals(_postTagTarget, post);
            return;
        }
        finally
        {
            _applyingPostTags = false;
            PostTagPanel.IsEnabled = ApplyPostTagsButton.IsEnabled = true;
        }

        if (!ReferenceEquals(Gallery, model) || !ReferenceEquals(_postTagTarget, post))
            return;

        ClosePostTagPanel();
        if (!model.IsFavoritesView && model.ActiveSite.Id == site.Id)
        {
            model.Query = query;
            await SearchAsync();
        }
        else
            await Task.WhenAll(SwitchBooruAsync(site, query), RecordSubmittedSearchAsync(model, site.Id, query));
    }

    private void ClosePostTagPanel()
    {
        _postTagTarget = null;
        _postTagChanges.Clear();
        ++_relatedTagRequest;
        RelatedTagsPanel.IsVisible = false;
        RelatedTags.ItemsSource = null;
        Classes.Remove("post-tags-open");
        PostTagError.IsVisible = false;
    }
}
