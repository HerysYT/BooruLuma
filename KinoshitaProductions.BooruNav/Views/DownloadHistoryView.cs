using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;

namespace KinoshitaProductions.BooruNav.Views;

public sealed class DownloadHistoryView : UserControl
{
    private readonly StackPanel _entries = new() { Spacing = 8 };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#FFB5BC"), IsVisible = false };
    private readonly Button _clear;
    private readonly Button _close;
    private readonly Button _refresh;
    private readonly ProgressBar _loading = new() { IsIndeterminate = true, Height = 3, MinHeight = 0, IsVisible = false };
    private readonly TextBlock _title;
    private static readonly Geometry PlayIcon = Geometry.Parse("M7,4 L20,12 L7,20 Z");
    private static readonly Geometry PictureIcon = Geometry.Parse("F0 M3,4 H21 V20 H3 Z M5,6 V15 L9,11 L13,15 L16,12 L19,15 V6 Z");
    private readonly SemaphoreSlim _thumbnailGate = new(2, 2);
    private readonly List<Bitmap> _thumbnails = [];
    private IReadOnlyDictionary<string, IStorageFile> _files = new Dictionary<string, IStorageFile>();
    private Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, IStorageFile>>>? _findFiles;
    private Func<IStorageFile, Task<bool>>? _openFile;
    private Task _finding = Task.CompletedTask;
    private DownloadHistoryStore? _store;
    private int _loadVersion;
    private bool _clearing;
    public event EventHandler? Closed;

    public DownloadHistoryView()
    {
        var text = LocalizationService.Instance;
        _clear = new Button { Name = "ClearDownloadHistoryButton", Content = text.Get("DownloadHistory_Clear"), MinHeight = 48 };
        _close = new Button { Name = "CloseDownloadHistoryButton", Content = text.Get("DownloadHistory_Close"), MinHeight = 48 };
        _refresh = new Button { Name = "RefreshDownloadHistoryButton", Content = text.Get("DownloadHistory_Refresh"), MinHeight = 48 };
        _clear.Classes.Add("gallery-action");
        _close.Classes.Add("gallery-action");
        _refresh.Classes.Add("gallery-action");
        _clear.Click += async (_, _) => await ClearAsync();
        _refresh.Click += async (_, _) => await ReloadAsync();
        _close.Click += (_, _) => Close();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        _title = new TextBlock
        {
            Text = text.Get("DownloadHistory_Title"), FontSize = 21, FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(_title);
        Grid.SetColumn(_close, 1);
        header.Children.Add(_close);
        var footer = new StackPanel { Spacing = 8 };
        footer.Children.Add(_error);
        var actions = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 8 };
        _refresh.HorizontalAlignment = HorizontalAlignment.Stretch;
        _clear.HorizontalAlignment = HorizontalAlignment.Stretch;
        actions.Children.Add(_refresh);
        Grid.SetColumn(_clear, 1);
        actions.Children.Add(_clear);
        footer.Children.Add(actions);
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), RowSpacing = 12 };
        body.Children.Add(header);
        Grid.SetRow(_loading, 1);
        body.Children.Add(_loading);
        var scroll = new ScrollViewer
        {
            Content = _entries, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(scroll, 2);
        body.Children.Add(scroll);
        Grid.SetRow(footer, 3);
        body.Children.Add(footer);
        var background = new Grid { Background = Brush.Parse("#C015151C") };
        background.Children.Add(new Border
        {
            MaxWidth = 600, Margin = new Thickness(12), Padding = new Thickness(18), CornerRadius = new CornerRadius(12),
            Background = Brush.Parse("#20202C"), BorderBrush = Brush.Parse("#514560"), BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Stretch, MaxHeight = 660, Child = body
        });
        Content = background;
    }

    public async Task ShowAsync(DownloadHistoryStore store,
        Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, IStorageFile>>>? findFiles = null,
        Func<IStorageFile, Task<bool>>? openFile = null)
    {
        _findFiles = findFiles;
        _openFile = openFile;
        if (_store is not null) _store.Changed -= OnHistoryChanged;
        _store = store;
        _store.Changed += OnHistoryChanged;
        var text = LocalizationService.Instance;
        _title.Text = text.Get("DownloadHistory_Title");
        _clear.Content = text.Get("DownloadHistory_Clear");
        _close.Content = text.Get("DownloadHistory_Close");
        _refresh.Content = text.Get("DownloadHistory_Refresh");
        IsVisible = true;
        _close.Focus();
        await ReloadAsync();
    }

    public void Close()
    {
        if (_store is not null) _store.Changed -= OnHistoryChanged;
        ++_loadVersion;
        _loading.IsVisible = false;
        IsVisible = false;
        ClearEntries();
        Closed?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_store is not null) _store.Changed -= OnHistoryChanged;
        ++_loadVersion;
        ClearEntries();
        base.OnDetachedFromVisualTree(e);
    }

    private void ClearEntries()
    {
        _entries.Children.Clear();
        foreach (var thumbnail in _thumbnails) thumbnail.Dispose();
        _thumbnails.Clear();
        foreach (var file in _files.Values) DownloadFileNames.Release(file);
        _files = new Dictionary<string, IStorageFile>();
    }

    private async Task FindFilesAsync(string[] names, int version)
    {
        if (_findFiles is null || names.Length == 0) return;
        IReadOnlyDictionary<string, IStorageFile> files;
        try { files = await _findFiles(names, CancellationToken.None); }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to look up the saved files: {0}", error.GetType().Name);
            return;
        }
        if (version == _loadVersion) _files = files;
        else foreach (var file in files.Values) DownloadFileNames.Release(file);
    }

    private Button FileRow(string name, string? detail, int version)
    {
        var text = LocalizationService.Instance;
        var video = DownloadFileNames.IsVideo(name);
        var thumbnail = new Border
        {
            Width = 64, Height = 64, CornerRadius = new CornerRadius(6), ClipToBounds = true, Background = Brush.Parse("#3A3548"),
            Child = new PathIcon { Data = video ? PlayIcon : PictureIcon, Width = 26, Height = 26, Foreground = Brush.Parse("#E8D6F5") }
        };
        var label = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(new TextBlock { Text = name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (detail is not null)
            label.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = Brush.Parse("#D7C5E3"), TextWrapping = TextWrapping.Wrap });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        grid.Children.Add(thumbnail);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        var row = new Button
        {
            Content = grid, Padding = new Thickness(8), MinHeight = 48, Background = Brush.Parse("#292736"), BorderThickness = default,
            CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        row.Classes.Add("saved-file");
        AutomationProperties.SetName(row, string.Format(text.CurrentLanguage, text.Get("DownloadHistory_Open"), name));
        row.Click += async (_, _) => await OpenAsync(name);
        if (!video || App.ReadVideoThumbnail is not null)
        {
            // Files are only read when their row comes into view.
            var requested = false;
            row.EffectiveViewportChanged += (_, e) =>
            {
                if (requested || !e.EffectiveViewport.Intersects(new Rect(row.Bounds.Size))) return;
                requested = true;
                _ = ShowThumbnailAsync(name, video, thumbnail, version);
            };
        }
        return row;
    }

    private async Task OpenAsync(string name)
    {
        var version = _loadVersion;
        _error.IsVisible = false;
        await _finding;
        if (version != _loadVersion || _openFile is null) return;
        var failure = !_files.TryGetValue(name, out var file) ? "DownloadHistory_FileMissing"
            : await _openFile(file) ? null : "DownloadHistory_OpenFailed";
        if (failure is null || version != _loadVersion) return;
        _error.Text = LocalizationService.Instance.Get(failure);
        _error.IsVisible = true;
    }

    private async Task ShowThumbnailAsync(string name, bool video, Border target, int version)
    {
        await _finding;
        await _thumbnailGate.WaitAsync();
        try
        {
            if (version != _loadVersion || !_files.TryGetValue(name, out var file)) return;
            var picture = await Task.Run(async () =>
            {
                await using var stream = video ? App.ReadVideoThumbnail!(file.Path) : await file.OpenReadAsync().ConfigureAwait(false);
                return Bitmap.DecodeToWidth(stream, 160, BitmapInterpolationMode.MediumQuality);
            });
            if (version != _loadVersion)
            {
                picture.Dispose();
                return;
            }
            _thumbnails.Add(picture);
            var preview = new Panel { Children = { new Image { Source = picture, Stretch = Stretch.UniformToFill } } };
            if (video)
                preview.Children.Add(new Border
                {
                    Width = 30, Height = 30, CornerRadius = new CornerRadius(15), Background = Brush.Parse("#B0000000"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Child = new PathIcon { Data = PlayIcon, Width = 14, Height = 14, Foreground = Brushes.White }
                });
            target.Child = preview;
        }
        catch (Exception error)
        {
            // Formats without a decoder keep the icon.
            Trace.TraceWarning("Unable to show a saved picture: {0}", error.GetType().Name);
        }
        finally { _thumbnailGate.Release(); }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_store is not null && IsVisible)
        {
            _store.Changed -= OnHistoryChanged;
            _store.Changed += OnHistoryChanged;
            _ = ReloadAsync();
        }
    }

    private void OnHistoryChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(async () => await RefreshIfOpenAsync());

    public Task RefreshIfOpenAsync() => IsVisible && !_clearing ? ReloadAsync() : Task.CompletedTask;

    private async Task ReloadAsync()
    {
        var version = ++_loadVersion;
        _error.IsVisible = false;
        _clear.IsEnabled = false;
        _refresh.IsEnabled = false;
        _loading.IsVisible = true;
        if (_store is null)
        {
            _loading.IsVisible = false;
            _refresh.IsEnabled = true;
            return;
        }
        var text = LocalizationService.Instance;
        try
        {
            var entries = await _store.ReadAsync();
            if (version != _loadVersion || !IsVisible) return;
            ClearEntries();
            _finding = FindFilesAsync(entries.SelectMany(entry => (entry.RecentFiles ?? []).Append(entry.IsBulk ? null : entry.FileName))
                .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), version);
            if (entries.Count == 0)
                _entries.Children.Add(new TextBlock { Text = text.Get("DownloadHistory_Empty"), TextWrapping = TextWrapping.Wrap });
            foreach (var entry in entries)
            {
                var origin = entry.Source + " · " + entry.CompletedAt.ToLocalTime().ToString("g", text.CurrentLanguage);
                if (!entry.IsBulk && entry.FileName is { Length: > 0 } saved &&
                    entry.Outcome is DownloadHistoryOutcome.Succeeded or DownloadHistoryOutcome.Skipped)
                {
                    _entries.Children.Add(FileRow(saved, origin, version));
                    continue;
                }
                var row = new StackPanel { Spacing = 4 };
                var title = entry.IsBulk ? text.Get("DownloadHistory_Bulk") : entry.FileName ?? text.Get("DownloadHistory_Single");
                row.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
                row.Children.Add(new TextBlock
                {
                    Text = origin, FontSize = 12, Foreground = Brush.Parse("#D7C5E3"), TextWrapping = TextWrapping.Wrap
                });
                var state = text.Get("DownloadHistory_" + entry.Outcome);
                if (entry.IsBulk)
                    state += " · " + string.Format(text.CurrentLanguage, text.Get("DownloadHistory_Summary"), entry.Saved, entry.Skipped, entry.Failed);
                row.Children.Add(new TextBlock { Text = state, TextWrapping = TextWrapping.Wrap });
                if (entry.IsBulk && entry.RecentFiles is { Length: > 0 } files)
                {
                    var list = new StackPanel { Spacing = 6 };
                    list.Children.AddRange(files.Select(file => FileRow(file, null, version)));
                    row.Children.Add(new Expander
                    {
                        Header = text.Get("DownloadHistory_Files"),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Content = list
                    });
                }
                _entries.Children.Add(new Border
                {
                    Background = Brush.Parse("#292736"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10), Child = row
                });
            }
            if (_store.LastRecoveryBackupPath is not null)
            {
                _error.Text = text.Get("DownloadHistory_Recovered");
                _error.IsVisible = true;
            }
            _clear.IsEnabled = entries.Count > 0;
        }
        catch
        {
            if (version != _loadVersion || !IsVisible) return;
            _error.Text = text.Get("DownloadHistory_LoadFailed");
            _error.IsVisible = true;
            _clear.IsEnabled = true;
        }
        finally
        {
            if (version == _loadVersion)
            {
                _loading.IsVisible = false;
                _refresh.IsEnabled = true;
            }
        }
    }

    private async Task ClearAsync()
    {
        if (_store is null || _clearing) return;
        _clearing = true;
        _clear.IsEnabled = false;
        _refresh.IsEnabled = false;
        try
        {
            await _store.ClearAsync();
            await ReloadAsync();
        }
        catch
        {
            _error.Text = LocalizationService.Instance.Get("DownloadHistory_LoadFailed");
            _error.IsVisible = true;
            _clear.IsEnabled = true;
        }
        finally
        {
            _clearing = false;
            _refresh.IsEnabled = true;
        }
    }
}
