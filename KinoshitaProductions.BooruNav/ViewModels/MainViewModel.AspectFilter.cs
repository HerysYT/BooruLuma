using System;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.ViewModels;

[Flags]
public enum GalleryAspectFilter
{
    None = 0,
    Square = 1,
    Portrait = 2,
    Landscape = 4,
    All = Square | Portrait | Landscape
}

public partial class MainViewModel
{
    public GalleryAspectFilter AspectFilter { get; private set; } = GalleryAspectFilter.All;

    public void SetAspectFilter(GalleryAspectFilter selection)
    {
        selection &= GalleryAspectFilter.All;
        if (AspectFilter == selection)
            return;

        CancelGalleryRestore();
        AspectFilter = selection;
        if (_gallerySession is not null)
        {
            _gallerySession = _gallerySession with { AspectFilter = (int)selection };
            QueueSessionSave();
        }
        if (!IsFavoritesView)
        {
            ClearBulkSelection();
            if (SelectedPost is { } post && !MatchesAspect(post))
                ClosePreview();
        }

        PageScanPaused = false;
        RebuildRows();
        if (!IsLoading && !LoadFailed && !RequiresCredentials)
            UpdateSearchResultsStatus();
        OnPropertyChanged(nameof(AspectFilter));
        OnPropertyChanged(nameof(CanShowMore));
        NotifyPreviousPageState();
    }

    private bool MatchesAspect(NozomiPost post)
    {
        if (AspectFilter == GalleryAspectFilter.All)
            return true;
        // An unresolved album may only have dimensions for a cropped cover thumbnail.
        if (post.NeedsAlbumDetails || post.Width <= 0 || post.Height <= 0)
            return false;

        var orientation = post.Width.CompareTo(post.Height) switch
        {
            < 0 => GalleryAspectFilter.Portrait,
            > 0 => GalleryAspectFilter.Landscape,
            _ => GalleryAspectFilter.Square
        };
        return (AspectFilter & orientation) != 0;
    }

    private void UpdateSearchResultsStatus()
    {
        if (SupportsRatings && ContentRatings.GetSelection(ActiveSite) == ContentRatingFilter.None)
        {
            SetSearchStatus(_text.Get("Gallery_RatingsEmpty"));
            return;
        }
        if (AspectFilter == GalleryAspectFilter.None)
        {
            SetSearchStatus(_text.Get("Gallery_AspectPick"));
            return;
        }

        var count = _visibleSearchTiles.Count;
        if (count > 0)
        {
            SetSearchStatus(string.Format(_text.CurrentLanguage, _text.Get("Gallery_PostsLoaded"), count));
            return;
        }

        var empty = AspectFilter == GalleryAspectFilter.All ? "Gallery_Empty" : "Gallery_AspectEmpty";
        SetSearchStatus(_text.Get(HasMore ? "Gallery_NoPostsOnPage" : empty));
    }
}
