using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.Gallery;

public sealed class GalleryRow(int columns)
{
    public int Columns { get; } = columns;
    public ObservableCollection<GalleryTile> Tiles { get; } = new();
}

public sealed partial class GalleryTile(NozomiPost post) : ObservableObject
{
    public NozomiPost Post { get; } = post;
    public ImageRequest Image { get; } = new(post.ThumbnailUrl, post.PreviewUrl);
    public bool HasVideo { get; } = post.IsVideo;
    public bool HasGif => !Post.IsVideo &&
        (Post.MediaItems[0].Extension?.TrimStart('.').ToLowerInvariant() is "gif" or "ugoira" || Ugoira.Is(Post.MediaUrl) ||
         Post.MediaUrl.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase));

    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isBulkSelected;
    [ObservableProperty] private bool _isDownloaded;
    [ObservableProperty] private bool _hasCopies;
}
