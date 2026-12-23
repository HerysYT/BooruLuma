using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using KinoshitaProductions.BooruNav.Boorus;

namespace KinoshitaProductions.BooruNav.ViewModels;

public partial class MainViewModel
{
    private readonly RemoteBooruClient? _remote;
    private readonly BooruCatalogStore? _catalog;
    private readonly SemaphoreSlim _catalogGate = new(1);
    private readonly List<BooruSite> _savedSites = new();
    private bool _catalogReadFailed;
    private bool _initializedBoorus;

    [ObservableProperty] private IReadOnlyList<BooruSite> _sites = BooruSite.Defaults;
    [ObservableProperty] private BooruSite _activeSite;
    [ObservableProperty] private bool _isInitializingBoorus;
    [ObservableProperty] private bool _requiresCredentials;

    public bool CanConfigureBooru => !IsInitializingBoorus &&
        (ActiveSite.Engine != BooruEngine.Nozomi || Sites.Contains(ActiveSite));
    public bool CanRememberBooruCredentials => _catalog?.CanStoreApiKeys == true;
    public bool SupportsRatings => ContentRatings.Available(ActiveSite) != ContentRatingFilter.None;
    public bool CanFilterRatings => SupportsRatings && !IsInitializingBoorus;

    partial void OnActiveSiteChanged(BooruSite value)
    {
        NotifyTagBlocks();
        OnPropertyChanged(nameof(CanConfigureBooru));
        OnPropertyChanged(nameof(SupportsRatings));
        OnPropertyChanged(nameof(CanFilterRatings));
    }

    partial void OnIsInitializingBoorusChanged(bool value)
    {
        OnPropertyChanged(nameof(CanConfigureBooru));
        OnPropertyChanged(nameof(CanFilterRatings));
    }

    public Task SetRatingsAsync(ContentRatingFilter selection)
    {
        var site = ActiveSite;
        selection &= ContentRatings.Available(site);
        return CanFilterRatings && selection != ContentRatings.GetSelection(site)
            ? SaveBooruAsync(site with { VisibleRatings = selection }, site.Id)
            : Task.CompletedTask;
    }

    public async Task InitializeBoorusAsync()
    {
        if (_initializedBoorus || _remote is null)
            return;

        _initializedBoorus = true;
        IsInitializingBoorus = true;
        try
        {
            if (_catalog is not null)
            {
                var saved = await _catalog.LoadAsync();
                _savedSites.AddRange(saved.SavedSites);
                RefreshSites();
                ActiveSite = Sites.FirstOrDefault(site => site.Id == saved.SelectedId) ?? Sites[0];
            }
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to read booru catalog: {0}", error.GetType().Name);
            _catalogReadFailed = true;
            ActionMessage = _text.Get("Booru_CatalogReadFailed");
        }
        // Load the block badge even when all ratings are disabled and SearchAsync will not fetch.
        try { await InitializeTagBlocksAsync(); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to read tag blocks: {0}", error.GetType().Name);
            LoadFailed = true;
            HasMore = true;
            _activeQuery = Query?.Trim() ?? "";
            SetSearchStatus(_text.Get("TagBlocks_ReadFailed"));
            return;
        }
        finally
        {
            IsInitializingBoorus = false;
        }

        if (!await RestoreLastGalleryAsync())
            await SearchAsync();
    }

    public Task ActivateBooruAsync(BooruSite site, string? query = null) =>
        ActivateBooruCoreAsync(site, query, saveProfile: false);

    private async Task ActivateBooruCoreAsync(BooruSite site, string? query, bool saveProfile)
    {
        if (IsInitializingBoorus)
            return;

        await SwitchFavoritesAsync(false);
        var profileChanged = site != ActiveSite;
        ActiveSite = site;
        if (query is not null)
            Query = query;
        var search = SearchAsync();
        if (profileChanged || saveProfile)
            await Task.WhenAll(SaveBoorusAsync(), search);
        else
            await search;
    }

    public async Task SaveBooruAsync(BooruSite site, string? previousId)
    {
        if (site.Id != previousId || !Sites.Contains(site))
        {
            _savedSites.RemoveAll(item => item.Id == previousId || item.Id == site.Id);
            _savedSites.Add(site);
            RefreshSites();
            site = Sites.First(item => item.Id == site.Id);
        }

        await ActivateBooruCoreAsync(site, query: null, saveProfile: true);
    }

    public async Task RemoveBooruAsync(string id)
    {
        if (BooruSite.IsDefault(id))
            return;

        _savedSites.RemoveAll(item => item.Id == id);
        RefreshSites();
        if (ActiveSite.Id == id)
            await ActivateBooruAsync(Sites[0]);
        else
            await SaveBoorusAsync();
    }

    public Task<BooruApiDetection?> DetectBooruApiAsync(Uri address, CancellationToken cancellationToken) =>
        (_remote ?? throw new InvalidOperationException()).DetectApiAsync(address, cancellationToken);

    internal Task<bool> CheckPixivSessionAsync(string session, CancellationToken cancellationToken) =>
        (_remote ?? throw new InvalidOperationException()).CheckPixivSessionAsync(session, cancellationToken);

    public async Task TestBooruAsync(BooruSite site, CancellationToken cancellationToken)
    {
        if (_remote is null)
            throw new InvalidOperationException();
        await _remote.SearchAsync(site, "", 0, 1, cancellationToken);
    }

    private void RefreshSites()
    {
        Sites = BooruSite.Defaults.Select(site => _savedSites.FirstOrDefault(saved => saved.Id == site.Id) ?? site)
            .Concat(_savedSites.Where(site => !BooruSite.IsDefault(site.Id))).ToArray();
    }

    private async Task SaveBoorusAsync()
    {
        if (_catalog is null || _catalogReadFailed)
            return;

        await _catalogGate.WaitAsync();
        try
        {
            await _catalog.SaveAsync(new BooruCatalogState(ActiveSite.Id, _savedSites.ToArray()));
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to save booru catalog: {0}", error.GetType().Name);
            ActionMessage = _text.Get("Booru_CatalogWriteFailed");
        }
        finally
        {
            _catalogGate.Release();
        }
    }
}
