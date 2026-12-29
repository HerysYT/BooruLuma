using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KinoshitaProductions.BooruNav.Controls;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using SkiaSharp;

namespace KinoshitaProductions.BooruNav.Views;

public sealed class DownloadHistoryView : UserControl
{
    private const double TileRowHeight = 160;
    private const int ThumbnailDecodeWidth = 240;
    private const int FullImageDecodeSize = 2560;
    private const int AnimationDecodeSize = 2048;
    private const int MaxLocalImageBytes = 48 * 1024 * 1024;

    private static readonly Geometry PlayIcon = Geometry.Parse("M7,4 L20,12 L7,20 Z");
    private static readonly Geometry PictureIcon = Geometry.Parse("F0 M3,4 H21 V20 H3 Z M5,6 V15 L9,11 L13,15 L16,12 L19,15 V6 Z");
    private static readonly Geometry AlbumIcon = Geometry.Parse("F1 M6,2 H22 V18 H18 V16 H20 V4 H8 V6 H6 Z M2,8 H16 V22 H2 Z M4,10 V20 H14 V10 Z");
    private static readonly Geometry CloseIcon = Geometry.Parse("M6,4.6 L12,10.6 L18,4.6 L19.4,6 L13.4,12 L19.4,18 L18,19.4 L12,13.4 L6,19.4 L4.6,18 L10.6,12 L4.6,6 Z");
    private static readonly Geometry PreviousIcon = Geometry.Parse("M15.5,4 L17,5.5 L10.5,12 L17,18.5 L15.5,20 L7.5,12 Z");
    private static readonly Geometry NextIcon = Geometry.Parse("M8.5,4 L7,5.5 L13.5,12 L7,18.5 L8.5,20 L16.5,12 Z");
    private static readonly Geometry SpeakerIcon = Geometry.Parse("M2,9 H6 L12,4 V20 L6,15 H2 Z M15,8 C18,10 18,14 15,16 L14,14.5 C16,13 16,11 14,9.5 Z M17,4.5 C24,8 24,16 17,19.5 L16,18 C22,15 22,9 16,6 Z");
    private static readonly Geometry SpeakerMutedIcon = Geometry.Parse("M2,9 H6 L12,4 V20 L6,15 H2 Z M15,8 L18.5,11.5 L22,8 L23,9 L19.5,12.5 L23,16 L22,17 L18.5,13.5 L15,17 L14,16 L17.5,12.5 L14,9 Z");

    private readonly SemaphoreSlim _thumbnailGate = new(2, 2);
    private readonly HashSet<DownloadedTileButton> _liveTiles = [];

    // Gallery view elements
    private readonly Grid _headerGrid;
    private readonly TextBlock _title;
    private readonly WrapPanel _headerActions;
    private readonly Button _openFolder;
    private readonly Button _refresh;
    private readonly Button _close;
    private readonly ProgressBar _loading;
    private readonly ScrollViewer _galleryScroll;
    private readonly ItemsControl _galleryItems;
    private readonly TextBlock _emptyMessage;

    // Full-screen viewer elements
    private readonly Grid _viewerOverlay;
    private readonly Button _viewerClose;
    private readonly TextBlock _viewerPosition;
    private readonly Button _viewerPrevious;
    private readonly Button _viewerNext;
    private readonly Border _viewerSurface;
    private readonly LocalZoomImage _viewerImage;
    private readonly ZoomGestureRecognizer _viewerZoom;
    private readonly ContentControl _viewerVideoSurface;
    private readonly TextBlock _viewerStatus;
    private readonly ProgressBar _viewerProgress;
    private readonly Grid _viewerVideoControls;
    private readonly Slider _viewerVideoSeek;
    private readonly TextBlock _viewerVideoTime;
    private readonly Button _viewerPlayButton;
    private readonly Button _viewerMuteButton;
    private readonly PathIcon _viewerSoundOnIcon;
    private readonly PathIcon _viewerSoundOffIcon;
    private readonly Slider _viewerVolumeSlider;

    private readonly DispatcherTimer _videoSeekDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _videoVolumeDelay = new() { Interval = TimeSpan.FromMilliseconds(45) };

    private Func<CancellationToken, Task<DownloadedGalleryFolder?>>? _resolveFolder;
    private Func<Task>? _openFolderCallback;
    private DownloadHistoryStore? _store;
    private VideoPreferencesStore? _videoPreferences;
    private DownloadedGallerySnapshot _snapshot = DownloadedGallerySnapshot.Empty;
    private IReadOnlyList<DownloadedGalleryItem> _items = [];
    private CancellationTokenSource? _loadCancellation;
    private int _loadVersion;
    private int _columns = 3;
    private bool _refreshPending;

    // Full-screen viewer state
    private IReadOnlyList<DownloadedMediaFile> _viewerSequence = [];
    private int _viewerIndex = -1;
    private bool _viewerIsAlbum;
    private Button? _viewerReturnFocus;
    private CancellationTokenSource? _viewerLoad;
    private Vector _viewerSwipe;

    // Offline video playback state
    private IVideoPlaybackSession? _videoSession;
    private Action<VideoPlaybackState>? _videoStateHandler;
    private VideoPlaybackPhase _videoPhase;
    private bool _videoMuted = true;
    private int _videoVolume = 100;
    private int _lastAudibleVolume = 50;
    private bool _videoPausedByUser;
    private bool _togglingPlayback;
    private bool _updatingVideoSeek;
    private bool _updatingVideoVolume;
    private bool _videoPreferencesLoaded;

    public event EventHandler? Closed;

    public bool IsViewerOpen => _viewerOverlay.IsVisible;

    public DownloadHistoryView()
    {
        var text = LocalizationService.Instance;

        _title = new TextBlock
        {
            Text = text.Get("DownloadHistory_Title"),
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetHeadingLevel(_title, 1);

        _openFolder = CreateActionButton("OpenDownloadedFolderButton", text.Get("Library_ShowFolder"), isVisible: false);
        _refresh = CreateActionButton("RefreshDownloadHistoryButton", text.Get("DownloadHistory_Refresh"));
        _close = CreateActionButton("CloseDownloadHistoryButton", text.Get("DownloadHistory_Close"));

        _openFolder.Click += async (_, _) => await OpenFolderAsync();
        _refresh.Click += async (_, _) => await ReloadAsync();
        _close.Click += (_, _) => Close();

        _headerActions = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        _openFolder.Margin = new Thickness(0, 0, 6, 4);
        _refresh.Margin = new Thickness(0, 0, 6, 4);
        _close.Margin = new Thickness(0, 0, 0, 4);
        _headerActions.Children.Add(_openFolder);
        _headerActions.Children.Add(_refresh);
        _headerActions.Children.Add(_close);

        _headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowDefinitions = new RowDefinitions("Auto"),
            ColumnSpacing = 8,
            RowSpacing = 6
        };
        _headerGrid.Children.Add(_title);
        Grid.SetColumn(_headerActions, 1);
        _headerGrid.Children.Add(_headerActions);

        var header = new Border
        {
            Background = Brush.Parse("#1D1D29"),
            BorderBrush = Brush.Parse("#3A3747"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 8),
            Child = _headerGrid
        };

        _loading = new ProgressBar
        {
            IsIndeterminate = true,
            Height = 3,
            MinHeight = 0,
            Foreground = Brush.Parse("#DFACF8"),
            Background = Brushes.Transparent,
            IsVisible = false
        };

        _galleryItems = new ItemsControl
        {
            Name = "DownloadedGalleryItems",
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<DownloadedGalleryRow>((row, _) => BuildRow(row))
        };

        _galleryScroll = new ScrollViewer
        {
            Name = "DownloadedGalleryScroll",
            Content = _galleryItems,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(6)
        };
        _galleryScroll.SizeChanged += OnGallerySizeChanged;

        _emptyMessage = new TextBlock
        {
            Name = "DownloadedEmptyMessage",
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 380,
            Margin = new Thickness(20),
            FontSize = 15,
            Foreground = Brush.Parse("#DED3E2"),
            IsVisible = false
        };
        AutomationProperties.SetLiveSetting(_emptyMessage, AutomationLiveSetting.Polite);

        var contentArea = new Grid();
        contentArea.Children.Add(_galleryScroll);
        contentArea.Children.Add(_emptyMessage);

        var galleryRoot = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Background = Brush.Parse("#15161D")
        };
        galleryRoot.Children.Add(header);
        Grid.SetRow(_loading, 1);
        galleryRoot.Children.Add(_loading);
        Grid.SetRow(contentArea, 2);
        galleryRoot.Children.Add(contentArea);

        // Full-screen viewer
        _viewerClose = CreateIconButton("CloseDownloadedViewerButton", CloseIcon, text.Get("Gallery_Close"));
        _viewerPrevious = CreateIconButton("PreviousDownloadedButton", PreviousIcon, text.Get("Downloaded_Previous"));
        _viewerNext = CreateIconButton("NextDownloadedButton", NextIcon, text.Get("Downloaded_Next"));
        _viewerClose.Click += (_, _) => CloseViewer();
        _viewerPrevious.Click += (_, _) => MoveViewer(-1);
        _viewerNext.Click += (_, _) => MoveViewer(1);

        _viewerPosition = new TextBlock
        {
            Name = "DownloadedViewerPosition",
            Foreground = Brush.Parse("#DED3E2"),
            FontSize = 14,
            FontWeight = FontWeight.Medium,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false
        };

        var viewerNav = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        viewerNav.Children.Add(_viewerPrevious);
        viewerNav.Children.Add(_viewerNext);

        var viewerHeaderGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 8
        };
        viewerHeaderGrid.Children.Add(_viewerClose);
        Grid.SetColumn(_viewerPosition, 1);
        viewerHeaderGrid.Children.Add(_viewerPosition);
        Grid.SetColumn(viewerNav, 2);
        viewerHeaderGrid.Children.Add(viewerNav);

        var viewerHeader = new Border
        {
            Background = Brush.Parse("#1D1D29"),
            BorderBrush = Brush.Parse("#3A3747"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 8),
            Child = viewerHeaderGrid
        };

        _viewerImage = new LocalZoomImage();
        _viewerZoom = new ZoomGestureRecognizer { ZoomTarget = _viewerImage };
        _viewerVideoSurface = new ContentControl
        {
            Name = "DownloadedVideoSurface",
            IsVisible = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        _viewerStatus = new TextBlock
        {
            Name = "DownloadedViewerStatus",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 360,
            Margin = new Thickness(16),
            Foreground = Brush.Parse("#DED3E2"),
            IsHitTestVisible = false,
            IsVisible = false
        };
        _viewerProgress = new ProgressBar
        {
            Height = 3,
            MinHeight = 0,
            IsIndeterminate = true,
            VerticalAlignment = VerticalAlignment.Bottom,
            Foreground = Brush.Parse("#DFACF8"),
            Background = Brushes.Transparent,
            IsHitTestVisible = false,
            IsVisible = false
        };

        var viewerStage = new Grid();
        viewerStage.Children.Add(_viewerImage);
        viewerStage.Children.Add(_viewerVideoSurface);
        viewerStage.Children.Add(_viewerStatus);
        viewerStage.Children.Add(_viewerProgress);

        _viewerSurface = new Border
        {
            Name = "DownloadedViewerSurface",
            Background = Brush.Parse("#101016"),
            ClipToBounds = true,
            Child = viewerStage
        };
        _viewerSurface.GestureRecognizers.Add(_viewerZoom);
        _viewerSurface.GestureRecognizers.Add(new SwipeGestureRecognizer { CanHorizontallySwipe = true, Threshold = 18 });
        _viewerSurface.AddHandler(InputElement.SwipeGestureEvent, OnViewerSwipe);
        _viewerSurface.AddHandler(InputElement.SwipeGestureEndedEvent, OnViewerSwipeEnded);
        _viewerSurface.DoubleTapped += OnViewerDoubleTapped;
        _viewerSurface.PointerWheelChanged += OnViewerWheel;

        // Offline video controls (same structure as MainView video controls)
        _viewerVideoSeek = new Slider
        {
            Name = "DownloadedVideoSeek",
            Minimum = 0,
            Maximum = 1,
            MinHeight = 48,
            IsEnabled = false
        };
        AutomationProperties.SetName(_viewerVideoSeek, text.Get("Player_Position"));

        _viewerVideoTime = new TextBlock
        {
            Name = "DownloadedVideoTime",
            Text = "00:00 / 00:00",
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush.Parse("#C3BACF"),
            FontSize = 12
        };

        var timelineRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10
        };
        timelineRow.Children.Add(_viewerVideoSeek);
        Grid.SetColumn(_viewerVideoTime, 1);
        timelineRow.Children.Add(_viewerVideoTime);

        _viewerPlayButton = CreateActionButton("DownloadedVideoPlayButton", text.Get("Player_Pause"));
        _viewerPlayButton.Click += async (_, _) => await ToggleViewerPlaybackAsync();

        _viewerSoundOnIcon = new PathIcon { Data = SpeakerIcon, Width = 20, Height = 20, IsVisible = false };
        _viewerSoundOffIcon = new PathIcon { Data = SpeakerMutedIcon, Width = 20, Height = 20, IsVisible = true };
        _viewerMuteButton = new Button
        {
            Name = "DownloadedVideoMuteButton",
            MinWidth = 48,
            MinHeight = 48,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new Panel { Width = 20, Height = 20, Children = { _viewerSoundOnIcon, _viewerSoundOffIcon } }
        };
        _viewerMuteButton.Classes.Add("gallery-action");
        _viewerMuteButton.Classes.Add("icon-action");
        AutomationProperties.SetName(_viewerMuteButton, text.Get("Player_Unmute"));
        _viewerMuteButton.Click += async (_, _) => await ToggleViewerMuteAsync();

        _viewerVolumeSlider = new Slider
        {
            Name = "DownloadedVideoVolume",
            Minimum = 0,
            Maximum = 100,
            Value = 100,
            MinHeight = 48,
            IsSnapToTickEnabled = true,
            TickFrequency = 1,
            SmallChange = 5,
            LargeChange = 10,
            IsEnabled = false
        };
        AutomationProperties.SetName(_viewerVolumeSlider, text.Get("Player_Volume"));

        var controlsRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"),
            ColumnSpacing = 8
        };
        controlsRow.Children.Add(_viewerPlayButton);
        Grid.SetColumn(_viewerMuteButton, 1);
        controlsRow.Children.Add(_viewerMuteButton);
        Grid.SetColumn(_viewerVolumeSlider, 2);
        controlsRow.Children.Add(_viewerVolumeSlider);

        _viewerVideoControls = new Grid
        {
            Name = "DownloadedVideoControls",
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            RowSpacing = 4,
            Margin = new Thickness(12, 8),
            IsVisible = false
        };
        _viewerVideoControls.Children.Add(timelineRow);
        Grid.SetRow(controlsRow, 1);
        _viewerVideoControls.Children.Add(controlsRow);

        var viewerFooter = new Border
        {
            Background = Brush.Parse("#1D1D29"),
            BorderBrush = Brush.Parse("#3A3747"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = _viewerVideoControls
        };

        _viewerOverlay = new Grid
        {
            Name = "DownloadedViewerOverlay",
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            Background = Brush.Parse("#15161D"),
            Focusable = true,
            IsVisible = false
        };
        _viewerOverlay.Children.Add(viewerHeader);
        Grid.SetRow(_viewerSurface, 1);
        _viewerOverlay.Children.Add(_viewerSurface);
        Grid.SetRow(viewerFooter, 2);
        _viewerOverlay.Children.Add(viewerFooter);

        var root = new Grid();
        root.Children.Add(galleryRoot);
        root.Children.Add(_viewerOverlay);
        Content = root;

        SizeChanged += (_, e) => ApplyResponsiveHeader(e.NewSize.Width);
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel);
        WireVideoControls();
    }

    internal LocalZoomImage ViewerImage => _viewerImage;

    public async Task ShowAsync(
        Func<CancellationToken, Task<DownloadedGalleryFolder?>> resolveFolder,
        Func<Task>? openFolder = null,
        DownloadHistoryStore? historyStore = null,
        VideoPreferencesStore? videoPreferences = null)
    {
        _resolveFolder = resolveFolder;
        _openFolderCallback = openFolder;
        _videoPreferences = videoPreferences;
        _videoPreferencesLoaded = false;

        if (_store is not null)
            _store.Changed -= OnHistoryChanged;
        _store = historyStore;
        if (_store is not null)
            _store.Changed += OnHistoryChanged;

        RefreshLocalizedLabels();
        _openFolder.IsVisible = _openFolderCallback is not null;
        ApplyResponsiveHeader(Bounds.Width);
        CloseViewer(restoreFocus: false);
        IsVisible = true;
        _close.Focus();
        await ReloadAsync();
    }

    public bool HandleBack()
    {
        if (!IsVisible)
            return false;
        if (_viewerOverlay.IsVisible)
        {
            CloseViewer();
            return true;
        }
        Close();
        return true;
    }

    public void Close()
    {
        if (_store is not null)
            _store.Changed -= OnHistoryChanged;
        _refreshPending = false;
        ++_loadVersion;
        CancelGalleryLoad();
        CloseViewer(restoreFocus: false);
        _loading.IsVisible = false;
        IsVisible = false;
        ClearEntries();
        Closed?.Invoke(this, EventArgs.Empty);
    }

    public Task RefreshIfOpenAsync()
    {
        if (!IsVisible)
            return Task.CompletedTask;
        if (_viewerOverlay.IsVisible)
        {
            _refreshPending = true;
            return Task.CompletedTask;
        }
        return ReloadAsync();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_store is not null && IsVisible)
        {
            _store.Changed -= OnHistoryChanged;
            _store.Changed += OnHistoryChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_store is not null)
            _store.Changed -= OnHistoryChanged;
        ++_loadVersion;
        CancelGalleryLoad();
        CloseViewer(restoreFocus: false);
        ClearEntries();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnHistoryChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(async () => await RefreshIfOpenAsync());

    private void RefreshLocalizedLabels()
    {
        var text = LocalizationService.Instance;
        _title.Text = text.Get("DownloadHistory_Title");

        SetButtonText(_openFolder, text.Get("Library_ShowFolder"));
        SetButtonText(_refresh, text.Get("DownloadHistory_Refresh"));
        SetButtonText(_close, text.Get("DownloadHistory_Close"));

        var closeLabel = text.Get("Gallery_Close");
        AutomationProperties.SetName(_viewerClose, closeLabel);
        ToolTip.SetTip(_viewerClose, closeLabel);

        var prevLabel = text.Get("Downloaded_Previous");
        AutomationProperties.SetName(_viewerPrevious, prevLabel);
        ToolTip.SetTip(_viewerPrevious, prevLabel);

        var nextLabel = text.Get("Downloaded_Next");
        AutomationProperties.SetName(_viewerNext, nextLabel);
        ToolTip.SetTip(_viewerNext, nextLabel);

        AutomationProperties.SetName(_viewerVideoSeek, text.Get("Player_Position"));
        AutomationProperties.SetName(_viewerVolumeSlider, text.Get("Player_Volume"));
        ToolTip.SetTip(_viewerVolumeSlider, text.Get("Player_Volume"));
    }

    private void ApplyResponsiveHeader(double width)
    {
        var narrow = width > 0 && width < 460;
        if (narrow)
        {
            _headerGrid.ColumnDefinitions = new ColumnDefinitions("*");
            _headerGrid.RowDefinitions = new RowDefinitions("Auto,Auto");
            Grid.SetRow(_headerActions, 1);
            Grid.SetColumn(_headerActions, 0);
            _headerActions.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            _headerGrid.ColumnDefinitions = new ColumnDefinitions("*,Auto");
            _headerGrid.RowDefinitions = new RowDefinitions("Auto");
            Grid.SetRow(_headerActions, 0);
            Grid.SetColumn(_headerActions, 1);
            _headerActions.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    private async Task OpenFolderAsync()
    {
        if (_openFolderCallback is null)
            return;
        try { await _openFolderCallback(); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to open download folder from offline gallery: {0}", error.GetType().Name);
        }
    }

    private async Task ReloadAsync()
    {
        var version = ++_loadVersion;
        _refreshPending = false;
        CancelGalleryLoad();
        var loadCts = new CancellationTokenSource();
        _loadCancellation = loadCts;

        _refresh.IsEnabled = false;
        _loading.IsVisible = true;
        _emptyMessage.IsVisible = false;

        var text = LocalizationService.Instance;
        DownloadedGalleryFolder? resolved = null;
        DownloadedGallerySnapshot? nextSnapshot = null;
        try
        {
            if (_resolveFolder is null)
            {
                ClearEntries();
                ShowEmptyMessage(text.Get("Downloaded_Unavailable"));
                return;
            }

            resolved = await _resolveFolder(loadCts.Token);
            if (version != _loadVersion || !IsVisible)
                return;

            if (resolved is null || (resolved.Folder is null && resolved.LocalPath is null))
            {
                ClearEntries();
                _openFolder.IsVisible = false;
                ShowEmptyMessage(text.Get("DownloadHistory_Empty"));
                return;
            }

            _openFolder.IsVisible = _openFolderCallback is not null && resolved.LocalPath is not null;
            nextSnapshot = await DownloadedGallery.ReadAsync(resolved.Folder, resolved.LocalPath, loadCts.Token);
            if (version != _loadVersion || !IsVisible)
            {
                nextSnapshot.Dispose();
                nextSnapshot = null;
                return;
            }

            ClearEntries();
            _snapshot = nextSnapshot;
            nextSnapshot = null;
            _items = _snapshot.Items;
            RebuildRows();
            if (_items.Count == 0)
                ShowEmptyMessage(text.Get("DownloadHistory_Empty"));
        }
        catch (OperationCanceledException) when (loadCts.IsCancellationRequested)
        {
            nextSnapshot?.Dispose();
        }
        catch (Exception error)
        {
            nextSnapshot?.Dispose();
            Trace.TraceWarning("Unable to read downloaded media folder: {0}", error.GetType().Name);
            if (version != _loadVersion || !IsVisible)
                return;
            ClearEntries();
            ShowEmptyMessage(text.Get("Downloaded_Unavailable"));
        }
        finally
        {
            resolved?.Dispose();
            if (ReferenceEquals(_loadCancellation, loadCts))
                _loadCancellation = null;
            loadCts.Dispose();
            if (version == _loadVersion)
            {
                _loading.IsVisible = false;
                _refresh.IsEnabled = true;
            }
        }
    }

    private void ShowEmptyMessage(string message)
    {
        _emptyMessage.Text = message;
        _emptyMessage.IsVisible = true;
    }

    private void CancelGalleryLoad()
    {
        var previous = _loadCancellation;
        _loadCancellation = null;
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void ClearEntries()
    {
        foreach (var tile in _liveTiles.ToArray())
            tile.ReleaseMedia();
        _liveTiles.Clear();
        _galleryItems.ItemsSource = null;
        _items = [];
        var previous = _snapshot;
        _snapshot = DownloadedGallerySnapshot.Empty;
        previous.Dispose();
    }

    private void OnGallerySizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0)
            return;
        var mobile = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();
        var columns = mobile
            ? Math.Clamp((int)((e.NewSize.Width + 24) / 140), 2, 10)
            : Math.Clamp((int)((e.NewSize.Width - 12) / 156), 2, 10);
        if (columns == _columns)
            return;
        _columns = columns;
        if (_items.Count > 0)
            RebuildRows();
    }

    private void RebuildRows()
    {
        foreach (var tile in _liveTiles.ToArray())
            tile.ReleaseMedia();
        _liveTiles.Clear();

        if (_items.Count == 0)
        {
            _galleryItems.ItemsSource = null;
            return;
        }

        var columns = Math.Max(2, _columns);
        var rows = new List<DownloadedGalleryRow>((_items.Count + columns - 1) / columns);
        for (var offset = 0; offset < _items.Count; offset += columns)
        {
            var count = Math.Min(columns, _items.Count - offset);
            var slice = new DownloadedGalleryItem[count];
            for (var index = 0; index < count; index++)
                slice[index] = _items[offset + index];
            rows.Add(new DownloadedGalleryRow(columns, slice, _loadVersion));
        }
        _galleryItems.ItemsSource = rows;
    }

    private Control BuildRow(DownloadedGalleryRow? row)
    {
        if (row is null)
            return new Panel();

        var grid = new UniformGrid
        {
            Rows = 1,
            Columns = row.Columns,
            Height = TileRowHeight
        };
        foreach (var item in row.Items)
            grid.Children.Add(new DownloadedTileButton(this, item, row.Version));
        return grid;
    }

    private void RegisterTile(DownloadedTileButton tile) => _liveTiles.Add(tile);
    private void UnregisterTile(DownloadedTileButton tile) => _liveTiles.Remove(tile);

    private async Task ShowThumbnailAsync(DownloadedMediaFile file, DownloadedTileButton tile, int version, CancellationToken token)
    {
        if (file.IsVideo && App.ReadVideoThumbnail is null)
            return;

        await _thumbnailGate.WaitAsync(token);
        try
        {
            if (token.IsCancellationRequested || version != _loadVersion || !tile.IsAttached)
                return;

            var picture = await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                await using var stream = file.IsVideo
                    ? App.ReadVideoThumbnail!(file.Uri)
                    : await file.OpenReadAsync().ConfigureAwait(false);
                return Bitmap.DecodeToWidth(stream, ThumbnailDecodeWidth, BitmapInterpolationMode.MediumQuality);
            }, token);

            if (token.IsCancellationRequested || version != _loadVersion || !tile.IsAttached)
            {
                picture.Dispose();
                return;
            }

            tile.SetThumbnail(picture);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Unsupported or damaged files keep their placeholder icon without failing the grid.
            Trace.TraceWarning("Unable to decode downloaded thumbnail: {0}", error.GetType().Name);
        }
        finally
        {
            _thumbnailGate.Release();
        }
    }

    private void OpenItem(DownloadedGalleryItem item, Button? sourceTile)
    {
        _viewerReturnFocus = sourceTile;
        if (item.IsAlbum)
        {
            _viewerIsAlbum = true;
            _viewerSequence = item.Pages;
            _viewerIndex = 0;
        }
        else
        {
            _viewerIsAlbum = false;
            var loose = _items.Where(entry => !entry.IsAlbum).Select(entry => entry.Cover).ToArray();
            var index = Array.IndexOf(loose, item.Cover);
            if (index < 0)
                return;
            _viewerSequence = loose;
            _viewerIndex = index;
        }

        _viewerOverlay.IsVisible = true;
        _viewerOverlay.Focus();
        ShowCurrentViewerItem();
    }

    private void MoveViewer(int delta)
    {
        if (!_viewerOverlay.IsVisible || _viewerSequence.Count == 0)
            return;
        var next = _viewerIndex + delta;
        if (next < 0 || next >= _viewerSequence.Count)
            return;
        _viewerIndex = next;
        ShowCurrentViewerItem();
    }

    private void CloseViewer(bool restoreFocus = true)
    {
        CancelViewerLoad();
        ReleaseViewerVideo();
        _viewerImage.Clear();
        _viewerStatus.IsVisible = false;
        _viewerProgress.IsVisible = false;
        _viewerVideoControls.IsVisible = false;
        _viewerSequence = [];
        _viewerIndex = -1;
        _viewerIsAlbum = false;
        _viewerSwipe = default;
        var returnFocus = _viewerReturnFocus;
        _viewerReturnFocus = null;
        if (!_viewerOverlay.IsVisible)
            return;

        _viewerOverlay.IsVisible = false;
        if (restoreFocus && IsVisible)
        {
            if (returnFocus is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true })
                returnFocus.Focus();
            else
                _close.Focus();
        }
        if (_refreshPending && IsVisible)
            _ = ReloadAsync();
    }

    private void ShowCurrentViewerItem()
    {
        CancelViewerLoad();
        ReleaseViewerVideo();
        _viewerImage.Clear();
        _viewerStatus.IsVisible = false;
        _viewerProgress.IsVisible = false;
        _viewerSwipe = default;

        if (_viewerIndex < 0 || _viewerIndex >= _viewerSequence.Count)
            return;

        _viewerPrevious.IsEnabled = _viewerIndex > 0;
        _viewerNext.IsEnabled = _viewerIndex + 1 < _viewerSequence.Count;
        _viewerPosition.IsVisible = _viewerIsAlbum || _viewerSequence.Count > 1;
        if (_viewerPosition.IsVisible)
            _viewerPosition.Text = string.Format(LocalizationService.Instance.CurrentLanguage, "{0} / {1}",
                _viewerIndex + 1, _viewerSequence.Count);

        var file = _viewerSequence[_viewerIndex];
        var load = new CancellationTokenSource();
        _viewerLoad = load;

        if (file.IsVideo)
        {
            _viewerImage.IsVisible = false;
            _viewerVideoControls.IsVisible = true;
            _ = StartViewerVideoAsync(file, load);
        }
        else
        {
            _viewerImage.IsVisible = true;
            _viewerVideoControls.IsVisible = false;
            _ = LoadViewerImageAsync(file, load);
        }
    }

    private void CancelViewerLoad()
    {
        var load = _viewerLoad;
        _viewerLoad = null;
        if (load is not null)
        {
            try { load.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task LoadViewerImageAsync(DownloadedMediaFile file, CancellationTokenSource load)
    {
        var token = load.Token;
        var text = LocalizationService.Instance;
        _viewerProgress.IsVisible = true;
        _viewerStatus.Text = text.Get("Gallery_LoadingImage");
        _viewerStatus.IsVisible = true;
        try
        {
            var result = await Task.Run(() => DecodeLocalViewerMediaAsync(file, token), token);
            using var animation = result.Animation;
            if (!ReferenceEquals(_viewerLoad, load) || token.IsCancellationRequested)
            {
                result.Bitmap.Dispose();
                return;
            }

            _viewerImage.SetBitmap(result.Bitmap, resetZoom: true);
            _viewerStatus.IsVisible = false;
            _viewerProgress.IsVisible = false;

            if (animation is not null)
            {
                while (!token.IsCancellationRequested && ReferenceEquals(_viewerLoad, load))
                {
                    await Task.Delay(animation.CurrentDelay, token);
                    while (!IsEffectivelyVisible && !token.IsCancellationRequested)
                        await Task.Delay(250, token);
                    var nextFrame = await Task.Run(animation.DecodeNext, token);
                    if (!ReferenceEquals(_viewerLoad, load) || token.IsCancellationRequested)
                    {
                        nextFrame.Dispose();
                        return;
                    }
                    _viewerImage.SetBitmap(nextFrame, resetZoom: false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to open downloaded image: {0}", error.GetType().Name);
            if (ReferenceEquals(_viewerLoad, load) && !token.IsCancellationRequested)
            {
                _viewerProgress.IsVisible = false;
                _viewerStatus.Text = text.Get("Gallery_ImageUnavailable");
                _viewerStatus.IsVisible = true;
            }
        }
        finally
        {
            if (ReferenceEquals(_viewerLoad, load))
            {
                _viewerLoad = null;
                _viewerProgress.IsVisible = false;
            }
            load.Dispose();
        }
    }

    private static async Task<(Bitmap Bitmap, FrameAnimation? Animation)> DecodeLocalViewerMediaAsync(
        DownloadedMediaFile file, CancellationToken token)
    {
        var bytes = await ReadLocalBytesAsync(file, MaxLocalImageBytes, token).ConfigureAwait(false);
        if (GifAnimation.IsAnimatedFormat(bytes))
        {
            var animation = GifAnimation.TryOpen(bytes, AnimationDecodeSize);
            if (animation is not null)
            {
                try
                {
                    var first = animation.DecodeNext();
                    return (first, animation);
                }
                catch (InvalidDataException)
                {
                    animation.Dispose();
                }
                catch
                {
                    animation.Dispose();
                    throw;
                }
            }
        }

        return (DecodeStaticBitmap(bytes, FullImageDecodeSize), null);
    }

    private static async Task<byte[]> ReadLocalBytesAsync(DownloadedMediaFile file, int maxBytes, CancellationToken token)
    {
        await using var input = await file.OpenReadAsync().ConfigureAwait(false);
        if (input.CanSeek && input.Length > maxBytes)
            throw new InvalidDataException("Downloaded image exceeds the viewer memory limit.");

        using var buffer = new MemoryStream(input.CanSeek && input.Length > 0 ? (int)input.Length : 0);
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await input.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidDataException("Downloaded image exceeds the viewer memory limit.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private static Bitmap DecodeStaticBitmap(byte[] bytes, int maxDecodeSize)
    {
        using var probe = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(probe);
        using var stream = new MemoryStream(bytes, writable: false);
        if (codec is { Info: { Width: > 0, Height: > 0 } info })
        {
            var longest = Math.Max(info.Width, info.Height);
            if (longest <= maxDecodeSize)
                return new Bitmap(stream);
            return info.Height > info.Width
                ? Bitmap.DecodeToHeight(stream, maxDecodeSize, BitmapInterpolationMode.MediumQuality)
                : Bitmap.DecodeToWidth(stream, maxDecodeSize, BitmapInterpolationMode.MediumQuality);
        }
        return Bitmap.DecodeToWidth(stream, maxDecodeSize, BitmapInterpolationMode.MediumQuality);
    }

    private void WireVideoControls()
    {
        _videoSeekDelay.Tick += async (_, _) =>
        {
            _videoSeekDelay.Stop();
            var position = _viewerVideoSeek.Value;
            await RunViewerVideoCommandAsync(session => session.SeekAsync(position));
        };
        _viewerVideoSeek.PropertyChanged += (_, change) =>
        {
            if (change.Property != RangeBase.ValueProperty || _updatingVideoSeek || _videoSession is null)
                return;
            _videoSeekDelay.Stop();
            _videoSeekDelay.Start();
        };

        _videoVolumeDelay.Tick += async (_, _) =>
        {
            _videoVolumeDelay.Stop();
            await ApplyViewerVolumeAsync();
        };
        _viewerVolumeSlider.PropertyChanged += (_, change) =>
        {
            if (change.Property != RangeBase.ValueProperty || _updatingVideoVolume ||
                _videoSession is null || _videoPhase == VideoPlaybackPhase.Failed)
                return;

            _videoMuted = false;
            _videoVolume = (int)Math.Round(_viewerVolumeSlider.Value);
            UpdateViewerAudioControls();
            if (!_videoVolumeDelay.IsEnabled)
                _videoVolumeDelay.Start();
        };
    }

    private async Task StartViewerVideoAsync(DownloadedMediaFile file, CancellationTokenSource load)
    {
        var token = load.Token;
        var text = LocalizationService.Instance;
        var factory = VideoPlayback.CreateSession;
        if (factory is null)
        {
            ResetViewerVideoControls();
            _viewerStatus.Text = text.Get("Gallery_VideoUnavailable");
            _viewerStatus.IsVisible = true;
            load.Dispose();
            return;
        }

        ShowViewerVideoState(new VideoPlaybackState(VideoPlaybackPhase.Loading));
        IVideoPlaybackSession? session = null;
        try
        {
            if (!_videoPreferencesLoaded && _videoPreferences is not null)
            {
                try
                {
                    var preferences = await _videoPreferences.LoadAsync();
                    _videoMuted = preferences.StartMuted;
                    _videoVolume = Math.Clamp(preferences.Volume, 0, 100);
                    _videoPreferencesLoaded = true;
                }
                catch (Exception error)
                {
                    Trace.TraceWarning("Unable to read video preferences for offline viewer: {0}", error.GetType().Name);
                }
            }

            if (!ReferenceEquals(_viewerLoad, load) || token.IsCancellationRequested)
                return;

            var uri = file.Uri;
            if (!uri.IsAbsoluteUri || (!uri.IsFile && !uri.Scheme.Equals("content", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Downloaded video address must be a local file or content URI.", nameof(file));

            session = factory();
            _videoSession = session;
            var stateGate = new object();
            VideoPlaybackState? pendingState = null;
            var scheduled = false;
            _videoStateHandler = state =>
            {
                lock (stateGate)
                {
                    pendingState = state;
                    if (scheduled) return;
                    scheduled = true;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    VideoPlaybackState? latest;
                    lock (stateGate)
                    {
                        latest = pendingState;
                        scheduled = false;
                    }
                    if (ReferenceEquals(_videoSession, session) && latest is not null)
                        ShowViewerVideoState(latest);
                }, DispatcherPriority.Background);
            };
            session.StateChanged += _videoStateHandler;
            _viewerVideoSurface.Content = session.Surface;
            _viewerVideoSurface.IsVisible = true;
            UpdateViewerAudioControls();
            ShowViewerVideoState(new VideoPlaybackState(VideoPlaybackPhase.Loading));
            await session.StartAsync(uri, _videoMuted ? 0 : _videoVolume);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to start offline video playback: {0}", error.GetType().Name);
            if (ReferenceEquals(_viewerLoad, load) && ReferenceEquals(_videoSession, session))
                ShowViewerVideoState(new VideoPlaybackState(VideoPlaybackPhase.Failed));
        }
        finally
        {
            if (ReferenceEquals(_viewerLoad, load))
                _viewerLoad = null;
            load.Dispose();
        }
    }

    private void ReleaseViewerVideo()
    {
        var session = _videoSession;
        _videoSession = null;
        _togglingPlayback = false;
        _videoPausedByUser = false;
        _videoSeekDelay.Stop();
        _videoVolumeDelay.Stop();
        if (session is not null)
            session.StateChanged -= _videoStateHandler;
        _videoStateHandler = null;
        _viewerVideoSurface.IsVisible = false;
        _viewerVideoSurface.Content = null;
        if (session is not null)
            _ = DisposeViewerVideoAsync(session);
    }

    private static async Task DisposeViewerVideoAsync(IVideoPlaybackSession session)
    {
        try { await session.DisposeAsync(); }
        catch (Exception error) { Trace.TraceWarning("Unable to release offline video playback: {0}", error.GetType().Name); }
    }

    private async Task ToggleViewerPlaybackAsync()
    {
        if (_videoSession is not { } session || _togglingPlayback)
            return;
        _togglingPlayback = true;
        var pause = !_videoPausedByUser && _videoPhase is (VideoPlaybackPhase.Playing or VideoPlaybackPhase.Loading);
        _videoPausedByUser = pause;
        SetButtonText(_viewerPlayButton, LocalizationService.Instance.Get(pause ? "Player_Play" : "Player_Pause"));
        if (_videoPhase is VideoPlaybackPhase.Ended or VideoPlaybackPhase.Failed)
            ShowViewerVideoState(new VideoPlaybackState(VideoPlaybackPhase.Loading));
        try { await RunViewerVideoCommandAsync(player => player.SetPausedAsync(pause)); }
        finally
        {
            if (ReferenceEquals(_videoSession, session))
                _togglingPlayback = false;
        }
    }

    private async Task ToggleViewerMuteAsync()
    {
        if (_videoSession is null || _videoPhase == VideoPlaybackPhase.Failed)
            return;
        _videoMuted = !(_videoMuted || _videoVolume == 0);
        if (!_videoMuted && _videoVolume == 0)
            _videoVolume = _lastAudibleVolume;
        UpdateViewerAudioControls();
        _videoVolumeDelay.Stop();
        await ApplyViewerVolumeAsync();
    }

    private Task ApplyViewerVolumeAsync()
    {
        var volume = _videoMuted ? 0 : _videoVolume;
        return RunViewerVideoCommandAsync(session => session.SetVolumeAsync(volume));
    }

    private async Task RunViewerVideoCommandAsync(Func<IVideoPlaybackSession, Task> command)
    {
        if (_videoSession is not { } session)
            return;
        try { await command(session); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to control offline video playback: {0}", error.GetType().Name);
            if (ReferenceEquals(_videoSession, session))
                ShowViewerVideoState(new VideoPlaybackState(VideoPlaybackPhase.Failed));
        }
    }

    private void ResetViewerVideoControls()
    {
        _viewerVideoSurface.IsVisible = false;
        _viewerVideoSeek.IsEnabled = false;
        _viewerPlayButton.IsEnabled = false;
        _viewerMuteButton.IsEnabled = false;
        _viewerVolumeSlider.IsEnabled = false;
        _viewerVideoTime.Text = "00:00 / 00:00";
    }

    private void ShowViewerVideoState(VideoPlaybackState state)
    {
        var text = LocalizationService.Instance;
        var phaseChanged = _videoPhase != state.Phase;
        _videoPhase = state.Phase;
        var loading = state.Phase == VideoPlaybackPhase.Loading;
        var failed = state.Phase == VideoPlaybackPhase.Failed;
        _viewerVideoSurface.IsVisible = _videoSession is not null && !failed;
        _viewerPlayButton.IsEnabled = _videoSession is not null;
        SetButtonText(_viewerPlayButton, text.Get(!_videoPausedByUser &&
            state.Phase is (VideoPlaybackPhase.Playing or VideoPlaybackPhase.Loading) ? "Player_Pause" : "Player_Play"));
        if (phaseChanged)
            UpdateViewerAudioControls();
        _viewerVideoSeek.IsEnabled = state.Duration > TimeSpan.Zero && !failed && !loading;
        if (!_videoSeekDelay.IsEnabled)
        {
            _updatingVideoSeek = true;
            _viewerVideoSeek.Value = state.Duration > TimeSpan.Zero
                ? Math.Clamp(state.Position.TotalMilliseconds / state.Duration.TotalMilliseconds, 0, 1) : 0;
            _updatingVideoSeek = false;
        }
        _viewerVideoTime.Text = $"{FormatVideoTime(state.Position)} / {FormatVideoTime(state.Duration)}";
        _viewerProgress.IsVisible = loading;
        _viewerProgress.IsIndeterminate = loading && !state.BufferProgress.HasValue;
        _viewerProgress.Value = state.BufferProgress is { } percent ? Math.Clamp(percent, 0, 1) * 100 : 0;
        _viewerStatus.IsVisible = loading || failed;
        _viewerStatus.Text = loading ? text.Get("Player_VideoLoading")
            : failed ? text.Get("Downloaded_VideoFailed") : "";
    }

    private void UpdateViewerAudioControls()
    {
        var text = LocalizationService.Instance;
        var enabled = _videoSession is not null && _videoPhase != VideoPlaybackPhase.Failed;
        if (_videoSession is not null && _videoVolume > 0)
            _lastAudibleVolume = _videoVolume;
        var silent = _videoMuted || _videoVolume == 0;
        var label = text.Get(silent ? "Player_Unmute" : "Player_Mute");
        _viewerSoundOnIcon.IsVisible = !silent;
        _viewerSoundOffIcon.IsVisible = silent;
        AutomationProperties.SetName(_viewerMuteButton, label);
        ToolTip.SetTip(_viewerMuteButton, label);
        _viewerMuteButton.IsEnabled = enabled;
        _viewerVolumeSlider.IsEnabled = enabled;
        _updatingVideoVolume = true;
        _viewerVolumeSlider.Value = _videoVolume;
        _updatingVideoVolume = false;
    }

    private static string FormatVideoTime(TimeSpan time) =>
        time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");

    private void OnViewerSwipe(object? sender, SwipeGestureEventArgs e)
    {
        _viewerSwipe += e.Delta;
        e.Handled = true;
    }

    private void OnViewerSwipeEnded(object? sender, SwipeGestureEndedEventArgs e)
    {
        var swipe = _viewerSwipe;
        _viewerSwipe = default;
        if (ApplyViewerSwipe(swipe))
            e.Handled = true;
    }

    internal bool ApplyViewerSwipe(Vector swipe)
    {
        var distance = Math.Abs(swipe.X);
        if (_viewerZoom.IsPinching || _viewerImage.IsZoomed || distance < 36 ||
            distance < Math.Abs(swipe.Y) * 1.4 || !_viewerOverlay.IsVisible)
            return false;

        // Avalonia reports content movement, which is opposite to finger movement.
        MoveViewer(swipe.X > 0 ? 1 : -1);
        return true;
    }

    private void OnViewerDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!_viewerImage.CanZoom)
            return;
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is null)
            _viewerImage.ToggleZoom(e.GetPosition(_viewerImage));
    }

    private void OnViewerWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!_viewerImage.CanZoom || e.Delta.Y == 0)
            return;
        _viewerImage.ZoomAt(e.GetPosition(_viewerImage), Math.Pow(1.25, e.Delta.Y));
        e.Handled = true;
    }

    private async void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsVisible)
            return;
        if (e.Key is Key.Escape or Key.BrowserBack)
        {
            if (HandleBack())
                e.Handled = true;
            return;
        }
        if (!_viewerOverlay.IsVisible)
            return;
        if (e.Key == Key.Left && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            MoveViewer(-1);
        }
        else if (e.Key == Key.Right && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            MoveViewer(1);
        }
        else if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None &&
                 _videoSession is not null && e.Source is not Slider and not Button)
        {
            e.Handled = true;
            await ToggleViewerPlaybackAsync();
        }
    }

    private static Button CreateActionButton(string name, string label, bool isVisible = true)
    {
        var button = new Button
        {
            Name = name,
            Content = label,
            MinWidth = 48,
            MinHeight = 48,
            Padding = new Thickness(12, 6),
            IsVisible = isVisible
        };
        button.Classes.Add("gallery-action");
        AutomationProperties.SetName(button, label);
        return button;
    }

    private static Button CreateIconButton(string name, Geometry icon, string label)
    {
        var button = new Button
        {
            Name = name,
            MinWidth = 48,
            MinHeight = 48,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new PathIcon { Data = icon, Width = 16, Height = 16 }
        };
        button.Classes.Add("gallery-action");
        button.Classes.Add("icon-action");
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        return button;
    }

    private static void SetButtonText(Button button, string label)
    {
        button.Content = label;
        AutomationProperties.SetName(button, label);
    }

    private sealed record DownloadedGalleryRow(int Columns, IReadOnlyList<DownloadedGalleryItem> Items, int Version);

    private sealed class DownloadedTileButton : Button
    {
        private readonly DownloadHistoryView _owner;
        private readonly DownloadedGalleryItem _item;
        private readonly int _version;
        private readonly Image _image;
        private readonly PathIcon _placeholder;
        private CancellationTokenSource? _load;
        private Bitmap? _bitmap;
        private bool _requested;
        private bool _attached;

        public bool IsAttached => _attached;

        public DownloadedTileButton(DownloadHistoryView owner, DownloadedGalleryItem item, int version)
        {
            _owner = owner;
            _item = item;
            _version = version;

            Classes.Add("downloaded-tile");
            MinWidth = 48;
            MinHeight = 48;
            Margin = new Thickness(4);
            Padding = new Thickness(0);
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            VerticalContentAlignment = VerticalAlignment.Stretch;
            Background = Brush.Parse("#232431");
            BorderBrush = Brush.Parse("#3A3747");
            BorderThickness = new Thickness(1);
            CornerRadius = new CornerRadius(9);

            var text = LocalizationService.Instance;
            var accessible = item.IsAlbum
                ? string.Format(text.CurrentLanguage, text.Get("Downloaded_OpenAlbum"), item.PageCount)
                : text.Get(item.IsVideo ? "Downloaded_OpenVideo" : "Downloaded_OpenImage");
            AutomationProperties.SetName(this, accessible);

            _placeholder = new PathIcon
            {
                Data = PictureIcon,
                Width = 28,
                Height = 28,
                Foreground = Brush.Parse("#C9B8DA"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = !item.IsVideo
            };
            _image = new Image { Stretch = Stretch.UniformToFill };

            var content = new Grid();
            content.Children.Add(_placeholder);
            content.Children.Add(_image);

            if (item.IsVideo)
            {
                content.Children.Add(new Border
                {
                    Name = "VideoBadge",
                    Width = 36,
                    Height = 36,
                    CornerRadius = new CornerRadius(18),
                    Background = Brush.Parse("#B8000000"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                    Child = new PathIcon { Data = PlayIcon, Width = 16, Height = 16, Foreground = Brushes.White }
                });
            }

            if (item.IsAlbum)
            {
                var badgeContent = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    VerticalAlignment = VerticalAlignment.Center
                };
                badgeContent.Children.Add(new PathIcon
                {
                    Data = AlbumIcon,
                    Width = 13,
                    Height = 13,
                    Foreground = Brush.Parse("#E8CCFA")
                });
                badgeContent.Children.Add(new TextBlock
                {
                    Name = "AlbumPageCount",
                    Text = item.PageCount.ToString(text.CurrentLanguage),
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = Brushes.White,
                    VerticalAlignment = VerticalAlignment.Center
                });
                content.Children.Add(new Border
                {
                    Name = "AlbumBadge",
                    Background = Brush.Parse("#E6282637"),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(6, 3),
                    Margin = new Thickness(6),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    IsHitTestVisible = false,
                    Child = badgeContent
                });
            }

            Content = new Border
            {
                CornerRadius = new CornerRadius(8),
                ClipToBounds = true,
                Child = content
            };

            Click += (_, _) => _owner.OpenItem(_item, this);
            EffectiveViewportChanged += OnEffectiveViewportChanged;
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _attached = true;
            _owner.RegisterTile(this);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            _attached = false;
            _owner.UnregisterTile(this);
            ReleaseMedia();
            base.OnDetachedFromVisualTree(e);
        }

        private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
        {
            if (_requested || !_attached || Bounds.Width <= 0 || Bounds.Height <= 0)
                return;
            // Start decoding slightly before the tile enters the viewport so scrolling stays smooth.
            if (e.EffectiveViewport.Height <= 0 || e.EffectiveViewport.Width <= 0)
                return;
            if (!e.EffectiveViewport.Inflate(200).Intersects(new Rect(Bounds.Size)))
                return;
            _requested = true;
            var load = new CancellationTokenSource();
            _load = load;
            _ = LoadAsync(load);
        }

        private async Task LoadAsync(CancellationTokenSource load)
        {
            try
            {
                await _owner.ShowThumbnailAsync(_item.Cover, this, _version, load.Token);
            }
            finally
            {
                if (ReferenceEquals(_load, load))
                    _load = null;
                load.Dispose();
            }
        }

        public void SetThumbnail(Bitmap bitmap)
        {
            if (!_attached)
            {
                bitmap.Dispose();
                return;
            }
            var previous = _bitmap;
            _bitmap = bitmap;
            _image.Source = bitmap;
            _placeholder.IsVisible = false;
            previous?.Dispose();
        }

        public void ReleaseMedia()
        {
            _requested = false;
            var load = _load;
            _load = null;
            if (load is not null)
            {
                try { load.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            var previous = _bitmap;
            _bitmap = null;
            _image.Source = null;
            _placeholder.IsVisible = !_item.IsVideo;
            previous?.Dispose();
        }
    }
}
