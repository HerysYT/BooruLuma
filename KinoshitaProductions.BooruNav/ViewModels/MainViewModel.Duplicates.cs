using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Nozomi;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    private readonly Dictionary<(bool IsVideo, string FileIdentity), DuplicateGroup> _duplicateGroups = new();
    private readonly Dictionary<uint, DuplicateGroup> _duplicateGroupsByPost = new();
    private readonly Dictionary<(string Site, uint Family), DuplicateGroup> _familyGroups = new();

    public bool GroupDuplicates { get; private set; }
    public bool CanFindSimilarCopies => GroupDuplicates && !IsFavoritesView &&
        SelectedPost is { NeedsAlbumDetails: false, MediaItems.Count: 1 };

    public void SetGroupDuplicates(bool enabled)
    {
        if (GroupDuplicates == enabled)
            return;

        CancelGalleryRestore();
        ClearBulkSelection();
        GroupDuplicates = enabled;
        if (_gallerySession is not null)
        {
            _gallerySession = _gallerySession with { GroupDuplicates = enabled };
            QueueSessionSave();
        }

        PageScanPaused = false;
        RebuildRows();
        if (!IsLoading && !LoadFailed && !RequiresCredentials)
            UpdateSearchResultsStatus();
        NotifyDuplicateFilter();
    }

    public IReadOnlyList<NozomiPost> GetCopies(NozomiPost post) =>
        GroupDuplicates && !IsFavoritesView && post.SiteId == ActiveSite.Id &&
        _duplicateGroupsByPost.TryGetValue(post.Id, out var group) && group.Copies.Count > 1
            ? group.Copies.Select(tile => tile.Post).OrderByDescending(Resolution).ToArray()
            : [];

    public async Task<IReadOnlyList<NozomiPost>> FindSimilarCopiesAsync(NozomiPost post, ImageLoader loader,
        CancellationToken token)
    {
        if (!CanFindSimilarCopies || post.SiteId != ActiveSite.Id)
            return [];

        // Keep the search close to the open post, where thumbnails are likely still in cache.
        const int maximumCandidates = 160;
        var index = Math.Max(0, FindSearchTileIndex(post.Id));
        var first = Math.Clamp(index - maximumCandidates / 2, 0,
            Math.Max(0, _visibleSearchTiles.Count - maximumCandidates));
        _duplicateGroupsByPost.TryGetValue(post.Id, out var selectedGroup);
        var candidates = _visibleSearchTiles.Skip(first).Take(maximumCandidates)
            .Where(tile => selectedGroup is null || !_duplicateGroupsByPost.TryGetValue(tile.Post.Id, out var group) ||
                group != selectedGroup)
            .Select(tile => tile.Post).ToArray();

        var generation = _galleryGeneration;
        var results = await SimilarCopyFinder.FindAsync(post, candidates, loader, token);
        return generation == _galleryGeneration && GroupDuplicates && !IsFavoritesView
            ? results.OrderByDescending(Resolution).ToArray()
            : [];
    }

    // Versions of the open post (parent/child family, same file or same look), best resolution first.
    private IReadOnlyList<NozomiPost> SelectedCopies => SelectedPost is { } post ? GetCopies(post) : [];
    public bool HasSelectedCopies => SelectedCopies.Count > 1;
    public string CopyPosition
    {
        get
        {
            var copies = SelectedCopies;
            var index = SelectedPost is { } post ? Math.Max(0, copies.ToList().FindIndex(copy => copy.Id == post.Id)) : 0;
            return string.Format(_text.CurrentLanguage, _text.Get("Copies_Position"), index + 1, copies.Count);
        }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void NextCopy()
    {
        var copies = SelectedCopies;
        if (copies.Count < 2 || SelectedPost is not { } post) return;
        var index = copies.ToList().FindIndex(copy => copy.Id == post.Id);
        ShowPreview(copies[(index + 1) % copies.Count]);
    }

    partial void OnSelectedPostChanged(NozomiPost? value) => NotifySelectedCopies();

    private void NotifySelectedCopies()
    {
        OnPropertyChanged(nameof(HasSelectedCopies));
        OnPropertyChanged(nameof(CopyPosition));
    }

    private void NotifyDuplicateFilter()
    {
        OnPropertyChanged(nameof(GroupDuplicates));
        OnPropertyChanged(nameof(CanFindSimilarCopies));
        NotifySelectedCopies();
    }

    private void ResetDuplicateGroups()
    {
        foreach (var group in _duplicateGroups.Values)
            if (group.Copies.Count > 1)
                group.Representative.HasCopies = false;
        _duplicateGroups.Clear();
        _duplicateGroupsByPost.Clear();
        _familyGroups.Clear();
    }

    private void AddVisibleSearchTile(GalleryTile tile, bool updateRows)
    {
        if (GroupDuplicates && GetDuplicateKey(tile.Post) is { } key)
        {
            // The booru's own parent/child link wins; then the identical file; then the thumbnail look.
            var family = tile.Post.FamilyId is { } familyId ? (tile.Post.SiteId, familyId) : ((string, uint)?)null;
            DuplicateGroup? group = family is { } f ? _familyGroups.GetValueOrDefault(f) : null;
            if (group is null && !_duplicateGroups.TryGetValue(key, out group) && FindVisualGroup(tile.Post) is { } visual)
                group = visual;
            if (group is not null)
            {
                _duplicateGroups.TryAdd(key, group);
                if (family is { } joined) _familyGroups.TryAdd(joined, group);
            }
            if (group is not null)
            {
                JoinGroup(group, tile, updateRows);
                return;
            }

            group = new DuplicateGroup(_visibleSearchTiles.Count, [tile])
            {
                Signature = _visualSignatures.GetValueOrDefault((tile.Post.SiteId, tile.Post.Id))
            };
            _duplicateGroups.Add(key, group);
            _duplicateGroupsByPost.Add(tile.Post.Id, group);
            if (family is { } created) _familyGroups.TryAdd(created, group);
            QueueVisualSignature(tile.Post);
        }

        _visibleSearchTiles.Add(tile);
        if (!updateRows)
            return;
        if (Rows.Count == 0 || Rows[^1].Tiles.Count == Columns)
            Rows.Add(new GalleryRow(Columns));
        Rows[^1].Tiles.Add(tile);
    }

    private void JoinGroup(DuplicateGroup group, GalleryTile tile, bool updateRows)
    {
        group.Copies.Add(tile);
        _duplicateGroupsByPost.TryAdd(tile.Post.Id, group);
        var previous = group.Representative;
        if (Resolution(tile.Post) > Resolution(previous.Post))
        {
            group.Representative = tile;
            previous.HasCopies = false;
            tile.HasCopies = true;
            _visibleSearchTiles[group.Index] = tile;
            if (updateRows)
                Rows[group.Index / Columns].Tiles[group.Index % Columns] = tile;
            if (_bulkSelection.Remove(previous))
            {
                previous.IsBulkSelected = false;
                if (!tile.IsDownloaded)
                {
                    _bulkSelection.Add(tile);
                    tile.IsBulkSelected = true;
                }
                NotifyBulkSelection();
            }
        }
        else
            previous.HasCopies = true;
    }

    // Visual grouping: reposts, re-encodes, other resolutions and GIF/video versions share a thumbnail
    // look but never an MD5. Each copy stays reachable through GetCopies, so nothing is lost.
    private const int MaximumVisualSignatures = 4000;
    private readonly Dictionary<(string Site, uint Id), byte[]?> _visualSignatures = new();
    private readonly HashSet<(string Site, uint Id)> _pendingSignatures = new();
    private readonly SemaphoreSlim _signatureGate = new(4, 4);
    private bool _visualRebuildQueued;

    private DuplicateGroup? FindVisualGroup(NozomiPost post)
    {
        if (_visualSignatures.GetValueOrDefault((post.SiteId, post.Id)) is not { } signature) return null;
        foreach (var group in _duplicateGroupsByPost.Values.Distinct())
            if (group.Signature is { } other && SameShape(group.Representative.Post, post) &&
                SimilarCopyFinder.SameCopy(other, signature))
                return group;
        return null;
    }

    // Hitomi/nozomi often report no size; then only the thumbnail look decides.
    private static bool SameShape(NozomiPost left, NozomiPost right) =>
        left.Width <= 0 || left.Height <= 0 || right.Width <= 0 || right.Height <= 0 ||
        Math.Abs((double)left.Width / left.Height / ((double)right.Width / right.Height) - 1) <= 0.03;

    private void QueueVisualSignature(NozomiPost post)
    {
        var id = (post.SiteId, post.Id);
        if (_visualSignatures.ContainsKey(id) || !_pendingSignatures.Add(id) ||
            App.Services?.GetService(typeof(ImageLoader)) is not ImageLoader loader)
            return;
        _ = ComputeVisualSignatureAsync(post, loader, _galleryGeneration);
    }

    private async Task ComputeVisualSignatureAsync(NozomiPost post, ImageLoader loader, int generation)
    {
        byte[]? signature = null;
        try
        {
            var url = post.ThumbnailUrl;
            var extension = System.IO.Path.GetExtension(url.AbsolutePath).ToLowerInvariant();
            // A video without a poster falls back to the original file; never download that here.
            if (!(post.IsVideo && url == post.MediaUrl) &&
                extension is ".jpg" or ".jpeg" or ".png" or ".webp" or ".avif" or ".bmp")
            {
                await _signatureGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    // PrefetchThumbnailAsync gives up when its single slot is busy; load (and cache) for real.
                    var bytes = loader.TryGetCachedThumbnailBytes(url);
                    if (bytes is null)
                    {
                        using var _ = await loader.LoadAsync(url, 0, 0, 64, true, CancellationToken.None).ConfigureAwait(false);
                        bytes = loader.TryGetCachedThumbnailBytes(url);
                    }
                    signature = await Task.Run(() => SimilarCopyFinder.Signature(bytes)).ConfigureAwait(false);
                }
                finally { _signatureGate.Release(); }
            }
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to compare a thumbnail: {0}", error.GetType().Name);
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var id = (post.SiteId, post.Id);
            _pendingSignatures.Remove(id);
            if (_visualSignatures.Count >= MaximumVisualSignatures) _visualSignatures.Clear();
            // A failed load is retried on the next regroup instead of being remembered as "no picture".
            if (signature is not null) _visualSignatures[id] = signature;
            if (signature is null || generation != _galleryGeneration || !GroupDuplicates || IsFavoritesView ||
                !_duplicateGroupsByPost.TryGetValue(post.Id, out var own)) return;
            own.Signature ??= signature;
            // Regroup only when this thumbnail matches another visible group.
            foreach (var group in _duplicateGroupsByPost.Values.Distinct())
                if (group != own && group.Signature is { } other && SameShape(group.Representative.Post, post) &&
                    SimilarCopyFinder.SameCopy(other, signature))
                {
                    QueueVisualRebuild();
                    return;
                }
        });
    }

    private void QueueVisualRebuild()
    {
        if (_visualRebuildQueued) return;
        _visualRebuildQueued = true;
        // Batch the signatures of one page into a single regroup.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _visualRebuildQueued = false;
            if (GroupDuplicates && !IsFavoritesView) RebuildRows();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private static (bool IsVideo, string FileIdentity)? GetDuplicateKey(NozomiPost post)
    {
        // Albums (Hitomi.la, nhentai) group only by their cover look: same work re-uploaded or translated.
        if (post.NeedsAlbumDetails || post.MediaItems.Count > 1)
            return (false, "album:" + post.SiteId + "/" + post.Id);
        if (post.MediaItems.Count == 0 || post.MediaItems[0] is not { HasOriginal: true } media)
            return null;

        // Reported hashes, preview URLs, source links and visual matches are suggestions only.
        // Rule34 reports the md5 of the uploaded file; two posts with the same one are still the same upload.
        return (media.IsVideo, (media.FileHash ?? media.ReportedFileHash) is { Length: 32 } hash
            ? "md5:" + hash.ToLowerInvariant()
            : media.MediaUrl.AbsoluteUri);
    }

    private int FindSearchTileIndex(uint? id)
    {
        if (id is not uint postId)
            return -1;
        return _duplicateGroupsByPost.TryGetValue(postId, out var group)
            ? group.Index
            : _visibleSearchTiles.FindIndex(tile => tile.Post.Id == postId);
    }

    private static long Resolution(NozomiPost post) =>
        post.Width > 0 && post.Height > 0 ? (long)post.Width * post.Height : 0;

    private sealed class DuplicateGroup(int index, List<GalleryTile> copies)
    {
        public int Index { get; } = index;
        public List<GalleryTile> Copies { get; } = copies;
        public GalleryTile Representative { get; set; } = copies[0];
        public byte[]? Signature { get; set; }
    }
}
