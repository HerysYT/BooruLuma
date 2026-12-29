using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using KinoshitaProductions.BooruNav.Boorus;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private CancellationTokenSource? _tagRequest;
    private (BooruSite Site, ActiveTag Tag)? _pendingTag;
    private string? _suppressedSuggestionText;
    internal BooruTagClient? TagClient { get; init; }

    private void OnSearchTextChanged(object? sender, TextChangedEventArgs e) => UpdateTagSuggestions();

    private void OnSearchLostFocus(object? sender, RoutedEventArgs e) => DismissTagSuggestions();

    private async void UpdateTagSuggestions()
    {
        if (TagPopup is null || SearchBox is null)
            return;

        var text = SearchBox.Text ?? "";
        if (text == _suppressedSuggestionText)
            return;
        _suppressedSuggestionText = null;

        if (!SearchBox.IsFocused || Gallery is not { IsFavoritesView: false, IsInitializingBoorus: false } model ||
            ReadActiveTag(model.ActiveSite) is not { } tag ||
            (TagClient ?? App.Services?.GetService<BooruTagClient>()) is not { } client)
        {
            CloseTagSuggestions();
            return;
        }

        var site = model.ActiveSite;
        if (_pendingTag == (site, tag))
            return;
        CancelTagRequest();
        var hasCachedResults = client.TryGetCached(site, tag.Prefix, out var cached);
        PresentTagSuggestions(cached);
        if (hasCachedResults)
            return;

        using var request = new CancellationTokenSource();
        _tagRequest = request;
        _pendingTag = (site, tag);
        try
        {
            await Task.Delay(180, request.Token);
            var search = client.SuggestAsync(site, tag.Prefix, request.Token);
            if (await Task.WhenAny(search, Task.Delay(160, request.Token)) != search && _tagRequest == request)
                TagLoading.IsVisible = true;
            var suggestions = await search;
            if (_tagRequest != request || !SearchBox.IsFocused || Gallery != model || model.ActiveSite != site ||
                model.IsFavoritesView || ReadActiveTag(site) != tag)
                return;

            PresentTagSuggestions(suggestions);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to load tag suggestions: {0}", error.GetType().Name);
        }
        finally
        {
            if (_tagRequest == request)
            {
                _tagRequest = null;
                _pendingTag = null;
                TagLoading.IsVisible = false;
            }
        }
    }

    private void PresentTagSuggestions(IReadOnlyList<TagSuggestion> suggestions)
    {
        if (suggestions.Count == 0)
        {
            TagPopup.IsOpen = false;
            return;
        }

        if (!TagSuggestions.Items.Cast<TagSuggestion>().SequenceEqual(suggestions))
        {
            var selected = TagSuggestions.SelectedItem as TagSuggestion;
            TagSuggestions.ItemsSource = suggestions;
            TagSuggestions.SelectedItem = selected is null ? null : suggestions.FirstOrDefault(item => item.Name == selected.Name);
        }
        FitTagSuggestions();
        TagPopup.IsOpen = true;
    }

    // The list always opens below the field. Shrink it to the space above the keyboard instead of covering the text.
    private void FitTagSuggestions()
    {
        if (TopLevel.GetTopLevel(this) is not { } top ||
            SearchBox.TranslatePoint(new Point(0, SearchBox.Bounds.Height), top) is not { } corner)
            return;
        var bottom = top.ClientSize.Height;
        if (top.InputPane?.OccludedRect is { Height: > 0 } keyboard)
            bottom = Math.Min(bottom, keyboard.Y);
        TagSuggestions.MaxHeight = Math.Clamp(bottom - corner.Y - 12, 96, 300);
    }

    private void OnTagSuggestionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TagSuggestion suggestion })
            CompleteTag(suggestion);
    }

    private bool HandleTagSuggestionKey(KeyEventArgs e)
    {
        if (!SearchBox.IsFocused || e.KeyModifiers != KeyModifiers.None)
            return false;

        if (e.Key == Key.Escape && (TagPopup.IsOpen || _tagRequest is not null))
        {
            DismissTagSuggestions();
            return true;
        }
        if (!TagPopup.IsOpen)
            return false;

        switch (e.Key)
        {
            case Key.Down:
            case Key.Up:
                var count = TagSuggestions.ItemCount;
                var index = TagSuggestions.SelectedIndex;
                index = index < 0 ? (e.Key == Key.Down ? 0 : count - 1)
                    : Math.Clamp(index + (e.Key == Key.Down ? 1 : -1), 0, count - 1);
                TagSuggestions.SelectedIndex = index;
                TagSuggestions.ScrollIntoView(index);
                return true;
            case Key.Tab when TagSuggestions.Items[0] is TagSuggestion first:
                CompleteTag(TagSuggestions.SelectedItem as TagSuggestion ?? first);
                return true;
            case Key.Enter when TagSuggestions.SelectedItem is TagSuggestion selected:
                CompleteTag(selected);
                return true;
            default:
                return false;
        }
    }

    private void CompleteTag(TagSuggestion suggestion)
    {
        if (Gallery is not { } model || ReadActiveTag(model.ActiveSite) is not { } tag || SearchBox.Text is not { } text)
            return;

        var (completed, nextCaret) = ApplyTagCompletion(text, tag, suggestion.Name);
        _suppressedSuggestionText = completed;
        CloseTagSuggestions();
        SearchBox.SetCurrentValue(TextBox.TextProperty, completed);
        SearchBox.Focus();
        SearchBox.CaretIndex = nextCaret;
    }

    internal static (string Text, int Caret) ApplyTagCompletion(string text, ActiveTag tag, string suggestionName)
    {
        var tail = text[tag.End..];
        var appendSpace = tail.Length == 0;
        var completed = text[..tag.Start] + suggestionName + (appendSpace ? " " : tail);
        var advance = appendSpace || char.IsWhiteSpace(tail[0]) ? 1 : 0;
        return (completed, tag.Start + suggestionName.Length + advance);
    }

    private ActiveTag? ReadActiveTag(BooruSite site) => FindActiveTag(site, SearchBox.Text ?? "", SearchBox.CaretIndex);

    internal static ActiveTag? FindActiveTag(BooruSite site, string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var (partStart, partEnd) = MultiQuery.ActivePartSpan(text, caret);
        var start = caret;
        var end = caret;
        while (start > partStart && !char.IsWhiteSpace(text[start - 1]))
            start--;
        while (end < partEnd && !char.IsWhiteSpace(text[end]))
            end++;
        if (start < caret && text[start] == '-')
            start++;
        if (start == caret)
            return null;

        var prefix = text[start..caret];
        // These sites name their tags as "artist:name"; elsewhere a colon starts a search filter.
        var hasNamespaces = site.Engine is BooruEngine.Hitomi or BooruEngine.Nhentai or BooruEngine.Pixiv;
        return prefix.IndexOfAny(['*', '?', '"', ',', '|']) < 0 && (hasNamespaces || !prefix.Contains(':'))
            ? new ActiveTag(start, end, prefix) : null;
    }

    private void DismissTagSuggestions()
    {
        _suppressedSuggestionText = SearchBox.Text ?? "";
        CloseTagSuggestions();
    }

    private void CloseTagSuggestions()
    {
        CancelTagRequest();
        TagPopup.IsOpen = false;
    }

    private void CancelTagRequest()
    {
        _tagRequest?.Cancel();
        _tagRequest = null;
        _pendingTag = null;
        TagLoading.IsVisible = false;
    }

    internal readonly record struct ActiveTag(int Start, int End, string Prefix);
}
