using System.Collections.Generic;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;

namespace KinoshitaProductions.BooruNav.ViewModels;

public sealed record PostTagGroup(string Title, IReadOnlyList<PostTagViewModel> Tags);

public sealed partial class PostTagViewModel(string name, TagCategory category, string? translation = null) : ObservableObject
{
    public string Name { get; } = name;
    /// <summary>The tag as the site writes it, followed by its English name when it has one.</summary>
    public string Label { get; init; } = string.IsNullOrWhiteSpace(translation) ? name : name + " · " + translation;
    public TagCategory Category { get; } = category;
    /// <summary>False for a name that the site cannot search, only block.</summary>
    public bool CanInclude { get; init; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNeutral), nameof(IsIncluded), nameof(IsBlocked), nameof(FilterLabel))]
    private PostTagFilterMode _mode;

    public bool IsNeutral => Mode == PostTagFilterMode.Neutral;
    public bool IsIncluded => Mode == PostTagFilterMode.Include;
    public bool IsBlocked => Mode == PostTagFilterMode.Block;
    public string FilterLabel => LocalizationService.Instance.Get(Mode switch
    {
        PostTagFilterMode.Include => "Gallery_PostTagInclude",
        PostTagFilterMode.Block => "Gallery_PostTagBlock",
        _ => "Gallery_PostTagNeutral"
    });

    public string? CategoryLabel => Category == TagCategory.Unknown ? null :
        LocalizationService.Instance.Get("Gallery_TagCategory" + Category);

    public IBrush Foreground => Category switch
    {
        TagCategory.Artist => ArtistBrush,
        TagCategory.Metadata => MetadataBrush,
        TagCategory.Copyright => CopyrightBrush,
        TagCategory.Character => CharacterBrush,
        TagCategory.General => GeneralBrush,
        _ => UnknownBrush
    };

    private static readonly IBrush ArtistBrush = new SolidColorBrush(Color.Parse("#FF9999")).ToImmutable();
    private static readonly IBrush MetadataBrush = new SolidColorBrush(Color.Parse("#FFD18A")).ToImmutable();
    private static readonly IBrush CopyrightBrush = new SolidColorBrush(Color.Parse("#C8ADFF")).ToImmutable();
    private static readonly IBrush CharacterBrush = new SolidColorBrush(Color.Parse("#98DDA4")).ToImmutable();
    private static readonly IBrush GeneralBrush = new SolidColorBrush(Color.Parse("#9BCBFF")).ToImmutable();
    private static readonly IBrush UnknownBrush = new SolidColorBrush(Color.Parse("#C5C5D1")).ToImmutable();
}
