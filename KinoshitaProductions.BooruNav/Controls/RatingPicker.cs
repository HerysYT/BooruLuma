using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;

namespace KinoshitaProductions.BooruNav.Controls;

public sealed class RatingPicker : StackPanel
{
    private static readonly ContentRatingFilter[] Ratings =
        [ContentRatingFilter.Safe, ContentRatingFilter.Sensitive, ContentRatingFilter.Questionable, ContentRatingFilter.Explicit];

    private readonly StackPanel _options = new() { Spacing = 2 };
    private readonly Dictionary<ContentRatingFilter, CheckBox> _choices = new();
    private readonly Button _selectAll = new() { Name = "SelectAllRatings" };
    private readonly Button _clear = new() { Name = "ClearRatings" };
    private ContentRatingFilter _available;
    private bool _pixivLabels;
    private bool _updating;

    public RatingPicker()
    {
        var text = LocalizationService.Instance;
        Spacing = 8;
        _selectAll.Content = text.Get("Booru_RatingSelectAll");
        _clear.Content = text.Get("Booru_RatingClear");
        _selectAll.Click += (_, _) => ChangeSelection(_available);
        _clear.Click += (_, _) => ChangeSelection(ContentRatingFilter.None);

        Children.Add(_options);
        Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { _selectAll, _clear }
        });
    }

    public ContentRatingFilter Selection { get; private set; }
    public event Action<ContentRatingFilter>? SelectionChanged;

    public void SetState(ContentRatingFilter available, ContentRatingFilter selected, bool pixivLabels = false)
    {
        _updating = true;
        try
        {
            if (_available != available || _pixivLabels != pixivLabels)
            {
                _pixivLabels = pixivLabels;
                BuildChoices(available);
            }
            _available = available;
            Selection = selected & available;
            foreach (var (rating, checkBox) in _choices)
                checkBox.IsChecked = (Selection & rating) != 0;
            _selectAll.IsEnabled = Selection != available;
            _clear.IsEnabled = Selection != ContentRatingFilter.None;
        }
        finally { _updating = false; }
    }

    public static string Summarize(BooruSite site)
    {
        var text = LocalizationService.Instance;
        var available = ContentRatings.Available(site);
        var selected = ContentRatings.GetSelection(site);
        if (selected == ContentRatingFilter.None)
            return text.Get("Booru_RatingNone");
        if (selected == available)
            return text.Get("Booru_Rating_All");
        return string.Format(CultureInfo.CurrentCulture, text.Get("Booru_RatingCount"),
            System.Numerics.BitOperations.PopCount((uint)selected), System.Numerics.BitOperations.PopCount((uint)available));
    }

    private void BuildChoices(ContentRatingFilter available)
    {
        var text = LocalizationService.Instance;
        _options.Children.Clear();
        _choices.Clear();
        foreach (var rating in Ratings)
        {
            if ((available & rating) == 0)
                continue;
            var checkBox = new CheckBox
            {
                Name = "Rating" + rating,
                Content = _pixivLabels && rating == ContentRatingFilter.Explicit ? "R-18 / R-18G" : text.Get("Booru_Rating_" + rating),
                MinHeight = 34, HorizontalAlignment = HorizontalAlignment.Stretch
            };
            checkBox.IsCheckedChanged += (_, _) => ChangeSelection(checkBox.IsChecked == true
                ? Selection | rating : Selection & ~rating);
            _options.Children.Add(checkBox);
            _choices.Add(rating, checkBox);
        }
    }

    private void ChangeSelection(ContentRatingFilter selection)
    {
        if (_updating || Selection == selection)
            return;
        SetState(_available, selection, _pixivLabels);
        SelectionChanged?.Invoke(Selection);
    }
}
