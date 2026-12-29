using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KinoshitaProductions.BooruNav.Controls;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.ViewModels;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView : UserControl
{
    public const double RowHeight = 176;
    public const string AppName = "BooruLuma";
    private const double PhoneWidthLimit = 600;
    private int _exploreAnchor;
    private int _favoritesAnchor;
    private int _tabChange;
    private MainViewModel? _paginationModel;
    private bool _pageCheckQueued;
    private bool _checkPreviousPage;
    private Vector _previewSwipe;
    private TopLevel? _touchTopLevel;
    private Button? _previewReturnFocus;
    private Button? _heldTileButton;

    public MainView()
    {
        InitializeComponent();
        Classes.Set("mobile", OperatingSystem.IsAndroid() || OperatingSystem.IsIOS());
        SizeChanged += (_, e) => ApplyCompactLayout(e.NewSize.Width);
        TagPopup.PlacementTarget = SearchBox;
        InitializeRatingPicker();
        InitializePreviewVideoControls();
        PreviewZoom.Image = PreviewPoster;
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => _heldTileButton = null, RoutingStrategies.Tunnel);
        SearchBox.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.CaretIndexProperty)
                UpdateTagSuggestions();
        };
        DataContextChanged += (_, _) =>
        {
            CloseCopies();
            ClosePostTagPanel();
            Gallery?.ClearBulkSelection();
            CancelThumbnailPrefetch();
            DismissTagSuggestions();
            if (this.IsAttachedToVisualTree())
            {
                ObserveRatingModel(Gallery);
                ObservePagination(Gallery);
                ObservePreview(Gallery);
                ObserveDownloadFolderRefresh(Gallery);
            }
        };
    }

    private MainViewModel? Gallery => DataContext as MainViewModel;

    private async void OnSearchClick(object? sender, RoutedEventArgs e) => await SearchAsync();

    private void OnClearSearchClick(object? sender, RoutedEventArgs e)
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
        SearchBox.SelectedText = "";
        DismissTagSuggestions();
    }

    private async void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        await SearchAsync();
    }

    private async void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.BrowserBack && TryCloseGalleryPopup())
        {
            e.Handled = true;
            return;
        }
        if (CopiesOverlay.IsVisible)
        {
            if (e.Key is Key.Escape or Key.BrowserBack)
            {
                CloseCopies();
                e.Handled = true;
            }
            return;
        }
        if (DownloadHistoryOverlay.IsVisible)
        {
            if (e.Key is Key.Escape or Key.BrowserBack)
            {
                TryCloseDownloadHistory();
                e.Handled = true;
            }
            return;
        }
        if (SearchLibraryOverlay.IsVisible)
        {
            if (e.Key is Key.Escape or Key.BrowserBack)
            {
                CloseSearchLibrary();
                e.Handled = true;
            }
            return;
        }
        if (TagBlocksOverlay.IsVisible)
        {
            if (e.Key is Key.Escape or Key.BrowserBack)
            {
                CloseTagBlocks();
                e.Handled = true;
            }
            return;
        }

        if (_postTagTarget is not null)
        {
            if (e.Key is Key.Escape or Key.BrowserBack)
                OnPreviewBackRequested(sender, e);
            return;
        }

        if (HandleTagSuggestionKey(e))
        {
            e.Handled = true;
            return;
        }

        if (Gallery is not { } model)
            return;

        if (e.Key == Key.S && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = true;
            await SaveSelectedAsync(chooseLocation: true);
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control)
        {
            switch (e.Key)
            {
                case Key.S:
                    e.Handled = true;
                    await SaveSelectedAsync();
                    return;
                case Key.D:
                    e.Handled = true;
                    var tile = e.Source is Visual source ? (source as Button ?? source.FindAncestorOfType<Button>())?.DataContext as GalleryTile : null;
                    await model.ToggleFavoriteAsync(model.SelectedPost ?? tile?.Post);
                    return;
                case Key.D1:
                case Key.NumPad1:
                    e.Handled = true;
                    await SwitchTabAsync(false);
                    return;
                case Key.D2:
                case Key.NumPad2:
                    e.Handled = true;
                    await SwitchTabAsync(true);
                    return;
                case Key.L:
                    e.Handled = true;
                    await SwitchTabAsync(false);
                    SearchBox.Focus();
                    SearchBox.SelectAll();
                    return;
            }
        }

        if (model.HasSelection && e.KeyModifiers == KeyModifiers.Alt && e.Key is Key.Left or Key.Right)
        {
            e.Handled = true;
            MovePreview(e.Key == Key.Left ? -1 : 1);
            return;
        }
        if (model.CanPlayVideo && _videoSession is not null && e.Key == Key.Space &&
            e.KeyModifiers == KeyModifiers.None && e.Source is not Slider and not Button and not ToggleSwitch &&
            PreviewOptionsButton.Flyout?.IsOpen != true)
        {
            e.Handled = true;
            await TogglePreviewPlaybackAsync();
            return;
        }

        if (e.Key is Key.Escape or Key.BrowserBack)
        {
            OnPreviewBackRequested(sender, e);
        }
    }

    private async void OnExploreClick(object? sender, RoutedEventArgs e) => await SwitchTabAsync(false);

    private async void OnFavoritesClick(object? sender, RoutedEventArgs e) => await SwitchTabAsync(true);

    private async void OnFavoriteClick(object? sender, RoutedEventArgs e)
    {
        if (Gallery is { } model)
            await model.ToggleFavoriteAsync();
    }

    private async Task SwitchTabAsync(bool favorites)
    {
        if (Gallery is not { } model)
            return;
        if (model.IsFavoritesView == favorites)
        {
            if (favorites)
                await model.RefreshFavoritesAsync(force: true);
            return;
        }

        var tabChange = ++_tabChange;
        DismissTagSuggestions();
        CancelThumbnailPrefetch();
        var anchor = (int)(GalleryScroll.Offset.Y / RowHeight) * model.Columns;
        if (model.IsFavoritesView)
            _favoritesAnchor = anchor;
        else
        {
            _exploreAnchor = anchor;
            CaptureGalleryPosition(model);
        }

        var switching = model.SwitchFavoritesAsync(favorites);
        GalleryScroll.Offset = default;
        await switching;

        Dispatcher.UIThread.Post(() =>
        {
            if (tabChange == _tabChange)
                GalleryScroll.Offset = new Vector(0, (favorites ? _favoritesAnchor : _exploreAnchor) / model.Columns * RowHeight);
        }, DispatcherPriority.Loaded);
    }

    private async Task SearchAsync()
    {
        if (Gallery is not { } model)
            return;

        DismissTagSuggestions();
        if (model.IsAlreadySearching)
            return;
        ++_tabChange;
        if (Classes.Contains("mobile") && SearchBox.IsFocused)
            GalleryScroll.Focus();
        CancelThumbnailPrefetch();
        var siteId = model.ActiveSite.Id;
        var query = model.Query;
        var search = model.SearchAsync();
        GalleryScroll.Offset = default;
        await Task.WhenAll(search, RecordSubmittedSearchAsync(model, siteId, query));
    }

    private async void OnMoreClick(object? sender, RoutedEventArgs e)
    {
        if (Gallery is { } model)
            await model.LoadNextAsync();
    }

    private async void OnPreviousPageClick(object? sender, RoutedEventArgs e)
    {
        if (Gallery is { } model)
        {
            CaptureGalleryPosition(model);
            await model.LoadPreviousAsync();
        }
    }

    private void UpdatePreviousPageAction()
    {
        PreviousPageButton.IsVisible = Gallery is { CanLoadPrevious: true } model &&
            (model.ShowPreviousPageAction || GalleryScroll.Offset.Y <= 1);
    }

    private void OnGalleryScroll(object? sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, GalleryScroll) || Gallery is not { } model)
            return;

        ScheduleThumbnailPrefetch(model, e.OffsetDelta.Y);
        CaptureGalleryPosition(model);
        UpdatePreviousPageAction();
        if (e.OffsetDelta.Y != 0 || e.ExtentDelta.Y > 0 || e.ViewportDelta.Y > 0)
            QueuePageCheck(checkPrevious: e.OffsetDelta.Y < 0);
    }

    private void ObservePagination(MainViewModel? model)
    {
        if (_paginationModel is not null)
            _paginationModel.PropertyChanged -= OnPaginationStateChanged;
        _paginationModel = model;
        if (model is not null)
        {
            model.PropertyChanged += OnPaginationStateChanged;
            QueueGalleryPositionRestore(model);
            QueuePageCheck();
        }
    }

    private void OnPaginationStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (CopiesOverlay.IsVisible && e.PropertyName is nameof(MainViewModel.ActiveSite) or
            nameof(MainViewModel.GroupDuplicates) or nameof(MainViewModel.IsFavoritesView) or nameof(MainViewModel.SelectedPost))
            CloseCopies();
        if (e.PropertyName is nameof(MainViewModel.CanLoadPrevious) or nameof(MainViewModel.ShowPreviousPageAction))
            UpdatePreviousPageAction();
        if (e.PropertyName == nameof(MainViewModel.GalleryResumeVersion) && sender is MainViewModel restoring)
            QueueGalleryPositionRestore(restoring);
        if (e.PropertyName is nameof(MainViewModel.SelectedTagItems) or nameof(MainViewModel.ActiveBlockedTagCount) &&
            sender is MainViewModel model)
            RefreshPostTagModes(model);
        if (e.PropertyName == nameof(MainViewModel.SelectedPreview) && sender is MainViewModel opened)
            SchedulePreviewPrefetch(opened);
        if (_paginationModel is { IsLoading: false } &&
            e.PropertyName is nameof(MainViewModel.IsLoading) or nameof(MainViewModel.IsFavoritesView) or
                nameof(MainViewModel.AspectFilter) or nameof(MainViewModel.GroupDuplicates) or nameof(MainViewModel.IsRestoringGallery))
            QueuePageCheck();
    }

    private void CaptureGalleryPosition(MainViewModel model)
    {
        var row = Math.Max(0, GalleryScroll.Offset.Y / RowHeight);
        model.CaptureGalleryPosition((int)row * model.Columns, row - Math.Floor(row));
    }

    private void QueueGalleryPositionRestore(MainViewModel model)
    {
        var version = model.GalleryResumeVersion;
        var tabChange = _tabChange;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(Gallery, model) || !this.IsAttachedToVisualTree() ||
                version != model.GalleryResumeVersion || tabChange != _tabChange) return;
            model.ApplyPendingGalleryPosition((index, fraction) =>
                GalleryScroll.Offset = new Vector(0, (index / model.Columns + fraction) * RowHeight));
            UpdatePreviousPageAction();
        }, DispatcherPriority.Loaded);
    }

    private void QueuePageCheck(bool checkPrevious = false)
    {
        _checkPreviousPage |= checkPrevious;
        if (_pageCheckQueued)
            return;
        _pageCheckQueued = true;
        Dispatcher.UIThread.Post(async () =>
        {
            _pageCheckQueued = false;
            var previous = _checkPreviousPage;
            _checkPreviousPage = false;
            UpdatePreviousPageAction();
            if (_paginationModel is not { IsLoading: false, IsRestoringGallery: false } model ||
                GalleryScroll.Viewport.Height <= 0) return;
            if (previous && model.CanLoadPrevious && GalleryScroll.Offset.Y <= RowHeight * 2)
            {
                CaptureGalleryPosition(model);
                await model.LoadPreviousAsync();
            }
            else if (!model.LoadFailed && !model.PageScanPaused && model.CanShowMore &&
                     GalleryScroll.Offset.Y + GalleryScroll.Viewport.Height >= GalleryScroll.Extent.Height - RowHeight * 2)
                await model.LoadNextAsync();
        }, DispatcherPriority.Loaded);
    }

    private void OnGallerySizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (Gallery is not { } model || e.NewSize.Width <= 0)
            return;

        var width = e.NewSize.Width;
        var columns = Classes.Contains("mobile")
            ? Math.Clamp((int)((width + 30) / 150), 1, 10)
            : Math.Clamp((int)((width - 16) / 161), 1, 10);
        if (columns == model.Columns)
            return;

        CancelThumbnailPrefetch();
        var firstTile = (int)(GalleryScroll.Offset.Y / RowHeight) * model.Columns;
        model.SetColumns(columns);
        if (firstTile != 0)
        {
            var newOffset = firstTile / columns * RowHeight;
            var tabChange = _tabChange;
            Dispatcher.UIThread.Post(() =>
            {
                if (tabChange == _tabChange && ReferenceEquals(Gallery, model) && model.Columns == columns)
                    GalleryScroll.Offset = new Vector(0, newOffset);
            }, DispatcherPriority.Loaded);
        }
    }

    private void ApplyCompactLayout(double width)
    {
        var phone = Classes.Contains("mobile") && width > 0 && width < PhoneWidthLimit;
        var compact = width > 0 && width < 700;
        var phoneChanged = Classes.Contains("phone") != phone;
        if (!phoneChanged && Classes.Contains("compact") == compact)
            return;

        Classes.Set("compact", compact);
        Classes.Set("phone", phone);
        var wrapToolbar = compact && !phone;
        GalleryHeader.Padding = phone ? new Thickness(10, 6) :
            compact ? new Thickness(12, 9) : new Thickness(18, 13);
        HeaderGrid.ColumnSpacing = phone ? 6 : 12;
        HeaderGrid.RowSpacing = phone ? 6 : 10;
        HeaderGrid.RowDefinitions = new RowDefinitions(phone ? "Auto" :
            wrapToolbar ? "Auto,Auto,Auto" : "Auto,Auto");
        Grid.SetRow(GalleryNav, wrapToolbar ? 1 : 0);
        Grid.SetColumn(GalleryNav, wrapToolbar ? 0 : 1);
        Grid.SetColumnSpan(GalleryNav, wrapToolbar ? 2 : 1);
        Grid.SetRow(SourceBar, phone ? 0 : wrapToolbar ? 2 : 1);
        SourceBar.ColumnDefinitions = new ColumnDefinitions(compact ? "*,Auto,Auto,Auto" : "Auto,Auto,Auto,Auto,*");
        SourceBar.RowDefinitions = new RowDefinitions(compact ? "Auto,Auto" : "Auto");
        BooruSelector.Width = compact ? double.NaN : 158;
        foreach (var tools in new Control[] { SearchTools, FavoriteTools })
        {
            Grid.SetRow(tools, compact ? 1 : 0);
            Grid.SetColumn(tools, compact ? 0 : 4);
            Grid.SetColumnSpan(tools, compact ? 4 : 1);
        }
        SearchTools.ColumnDefinitions = new ColumnDefinitions(phone ? "*,Auto,Auto,Auto" : "*,Auto,Auto");
        Grid.SetRow(BulkSelectionBar, phone ? 5 : 2);
        if (phoneChanged)
        {
            MobileGalleryOptionsButton.Flyout?.Hide();
            BulkDownloadButton.Flyout?.Hide();
            PlacePhoneNavigation(phone);
            PlacePhonePreviewActions(phone);
        }
    }

    private void PlacePhoneNavigation(bool phone)
    {
        var restoreFocus = ExploreTab.IsFocused ? ExploreTab : FavoritesTab.IsFocused ? FavoritesTab : null;
        RatingButton.Flyout?.Hide();
        if (phone)
        {
            GalleryNav.Children.Remove(ExploreTab);
            GalleryNav.Children.Remove(FavoritesTab);
            PhoneNavDestinations.Children.Add(ExploreTab);
            PhoneNavDestinations.Children.Add(FavoritesTab);
            Grid.SetColumn(FavoritesTab, 1);

            GalleryNav.Children.Remove(RatingTools);
            Grid.SetColumn(RatingTools, 3);
            RatingTools.Margin = default;
            SearchTools.Children.Add(RatingTools);
        }
        else
        {
            PhoneNavDestinations.Children.Remove(ExploreTab);
            PhoneNavDestinations.Children.Remove(FavoritesTab);
            SearchTools.Children.Remove(RatingTools);
            RatingTools.Margin = new Thickness(0, 0, 10, 0);
            GalleryNav.Children.Insert(0, RatingTools);
            GalleryNav.Children.Insert(1, ExploreTab);
            GalleryNav.Children.Insert(2, FavoritesTab);
        }
        if (restoreFocus is not null)
            Dispatcher.UIThread.Post(() => restoreFocus.Focus(), DispatcherPriority.Loaded);
    }

    private void OnTileClick(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender) && sender is Button { DataContext: GalleryTile tile } button)
        {
            if (ReferenceEquals(_heldTileButton, button))
            {
                _heldTileButton = null;
                e.Handled = true;
                return;
            }
            if (Gallery?.IsBulkSelecting == true)
            {
                Gallery.ToggleBulkPost(tile);
                e.Handled = true;
            }
            else
            {
                RefreshDownloadedFiles();
                _previewReturnFocus = button;
                Gallery?.ShowPreview(tile.Post);
            }
        }
    }

    private void OnTileHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started ||
            sender is not Button { DataContext: GalleryTile tile } button || Gallery is not { } model)
            return;

        _heldTileButton = button;
        if (!model.IsBulkSelecting)
            model.ToggleBulkSelection();
        if (!tile.IsDownloaded && !tile.IsBulkSelected)
            model.ToggleBulkPost(tile);
        e.Handled = true;
    }

    private void OnToggleBulkSelection(object? sender, RoutedEventArgs e)
    {
        if (Gallery is not { } model)
            return;
        model.ToggleBulkSelection();
        (model.IsBulkSelecting ? ClearBulkSelectionButton :
            Classes.Contains("phone") ? MobileGalleryOptionsButton : BulkSelectButton).Focus();
    }

    private void OnSelectAllBulkPosts(object? sender, RoutedEventArgs e)
    {
        Gallery?.SelectAllBulkPosts();
    }

    private void OnPreviousPost(object? sender, RoutedEventArgs e) => MovePreview(-1);

    private void OnNextPost(object? sender, RoutedEventArgs e) => MovePreview(1);

    private void OnPreviewSwipe(object? sender, SwipeGestureEventArgs e)
    {
        _previewSwipe += e.Delta;
        e.Handled = true;
    }

    private void OnPreviewSwipeEnded(object? sender, SwipeGestureEndedEventArgs e)
    {
        var swipe = _previewSwipe;
        _previewSwipe = default;
        var distance = Math.Abs(swipe.X);
        if (PreviewZoom.IsPinching || PreviewPoster.IsZoomed || distance < 36 || distance < Math.Abs(swipe.Y) * 1.4 || Gallery is not { HasSelection: true } model)
            return;

        // Avalonia reports content movement, which is opposite to finger movement.
        if (swipe.X > 0 && model.HasNextMedia)
            model.NextMediaCommand.Execute(null);
        else if (swipe.X < 0 && model.HasPreviousMedia)
            model.PreviousMediaCommand.Execute(null);
        else
            MovePreview(swipe.X > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void OnPreviewDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Two quick taps on "View original" or "Retry" are not a zoom.
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is null)
            PreviewPoster.ToggleZoom(e.GetPosition(PreviewPoster));
    }

    private void OnPreviewWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!PreviewPoster.CanZoom || e.Delta.Y == 0) return;
        PreviewPoster.ZoomAt(e.GetPosition(PreviewPoster), Math.Pow(1.25, e.Delta.Y));
        e.Handled = true;
    }

    private void OnPreviewSaveAs(object? sender, RoutedEventArgs e)
    {
        PreviewOptionsButton.Flyout?.Hide();
        OnSaveAsClick(sender, e);
    }

    private void OnPreviewChooseFolder(object? sender, RoutedEventArgs e)
    {
        PreviewOptionsButton.Flyout?.Hide();
        OnChooseDownloadFolder(sender, e);
    }

    private void OnPreviewBackRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Handled)
            return;
        if (_mobileBooruEditor is { } editor)
        {
            // The Android back button closes the editor instead of leaving the app.
            e.Handled = editor.TrySetResult(null);
            return;
        }
        if (TryCloseGalleryPopup())
        {
            e.Handled = true;
            return;
        }
        if (CopiesOverlay.IsVisible)
        {
            CloseCopies();
            e.Handled = true;
            return;
        }
        if (TryCloseDownloadHistory())
        {
            e.Handled = true;
            return;
        }
        if (SearchLibraryOverlay.IsVisible)
        {
            CloseSearchLibrary();
            e.Handled = true;
            return;
        }
        if (TagBlocksOverlay.IsVisible)
        {
            CloseTagBlocks();
            e.Handled = true;
            return;
        }
        if (Gallery is not { } model)
            return;
        if (_postTagTarget is not null)
            OnApplyPostTags(sender, e);
        else if (PreviewOptionsButton.Flyout is { IsOpen: true } options)
            options.Hide();
        else if (model.IsBulkSelecting)
            OnToggleBulkSelection(sender, e);
        else if (model.HasSelection)
            model.ClosePreviewCommand.Execute(null);
        else
            return;
        e.Handled = true;
    }

    private void MovePreview(int direction)
    {
        if (Gallery is not { } model || model.MovePost(direction) is not { } index)
            return;

        var rowStart = index / model.Columns * RowHeight;
        var y = GalleryScroll.Offset.Y;
        var viewport = GalleryScroll.Viewport.Height;
        if (rowStart < y || RowHeight > viewport)
            GalleryScroll.Offset = new Vector(0, rowStart);
        else if (rowStart + RowHeight > y + viewport)
            GalleryScroll.Offset = new Vector(0, rowStart + RowHeight - viewport);
    }

    private async void OnOpenImage(object? sender, RoutedEventArgs e)
    {
        if (Gallery?.SelectedMedia is not { IsVideo: false } media)
            return;
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            await OpenInBrowserAsync(media.MediaUrl);
            return;
        }

        var viewer = new Window
        {
            Title = AppName,
            Width = Math.Min(owner.Bounds.Width, 1100),
            Height = Math.Min(owner.Bounds.Height, 850),
            MinWidth = 300,
            MinHeight = 280,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Avalonia.Media.Brushes.Black,
            Foreground = Avalonia.Media.Brushes.White,
            Content = new RemoteImage
            {
                DecodeSize = 3200,
                Request = new ImageRequest(media.MediaUrl, media.PreviewUrl, media.Width, media.Height, AnimateGif: true)
            }
        };
        viewer.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
                viewer.Close();
        };
        await viewer.ShowDialog(owner);
    }

    private async void OnOpenPost(object? sender, RoutedEventArgs e)
    {
        if (Gallery?.SelectedPost?.PostUrl is { } url)
            await OpenInBrowserAsync(url);
    }

    private async Task OpenInBrowserAsync(Uri url)
    {
        if (TopLevel.GetTopLevel(this) is not { } owner)
            return;
        try
        {
            if (await owner.Launcher.LaunchUriAsync(url))
                return;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Unable to open booru URL: {0}", ex.GetType().Name);
        }
        await ShowActionErrorAsync("Gallery_BrowserUnavailable");
    }

    private async Task ShowActionErrorAsync(string key)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            if (Gallery is { } model)
                model.ActionMessage = LocalizationService.Instance.Get(key);
            return;
        }

        var close = new Button { Content = LocalizationService.Instance.Get("Gallery_Close") };
        var dialog = new Window
        {
            Title = AppName,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 12,
                Children = { new TextBlock { Text = LocalizationService.Instance.Get(key) }, close }
            }
        };
        close.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(owner);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Gallery is { } model)
        {
            CaptureGalleryPosition(model);
            model.SaveGallerySessionCheckpoint();
        }
        if (_touchTopLevel is not null)
            _touchTopLevel.BackRequested -= OnPreviewBackRequested;
        _touchTopLevel = null;
        _previewSwipe = default;
        CloseCopies();
        ClosePostTagPanel();
        ObservePreview(null);
        _previewReturnFocus = null;
        ObserveRatingModel(null);
        ObservePagination(null);
        ObserveDownloadFolderRefresh(null);
        DismissTagSuggestions();
        CancelThumbnailPrefetch();
        CancelPreviewPrefetch();
        if (App.BackgroundDownloads is null)
            CancelDownloadQueue();
        Gallery?.CancelPending();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Classes.Contains("mobile") && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            _touchTopLevel = topLevel;
            topLevel.BackRequested += OnPreviewBackRequested;
        }
        ObserveRatingModel(Gallery);
        Gallery?.PrepareGalleryPositionForView();
        ObservePagination(Gallery);
        ObservePreview(Gallery);
        ObserveDownloadFolderRefresh(Gallery);
        _ = RestoreDownloadFolderAsync();
        if (Gallery is { } model)
            _ = model.RefreshFavoritesAsync();
    }
}
