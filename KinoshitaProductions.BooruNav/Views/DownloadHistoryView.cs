using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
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

    public async Task ShowAsync(DownloadHistoryStore store)
    {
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
        Closed?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_store is not null) _store.Changed -= OnHistoryChanged;
        ++_loadVersion;
        base.OnDetachedFromVisualTree(e);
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
            _entries.Children.Clear();
            if (entries.Count == 0)
                _entries.Children.Add(new TextBlock { Text = text.Get("DownloadHistory_Empty"), TextWrapping = TextWrapping.Wrap });
            foreach (var entry in entries)
            {
                var row = new StackPanel { Spacing = 4 };
                var title = entry.IsBulk ? text.Get("DownloadHistory_Bulk") : entry.FileName ?? text.Get("DownloadHistory_Single");
                row.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
                row.Children.Add(new TextBlock
                {
                    Text = entry.Source + " · " + entry.CompletedAt.ToLocalTime().ToString("g", text.CurrentLanguage),
                    FontSize = 12, Foreground = Brush.Parse("#D7C5E3"), TextWrapping = TextWrapping.Wrap
                });
                var state = text.Get("DownloadHistory_" + entry.Outcome);
                if (entry.IsBulk)
                    state += " · " + string.Format(text.CurrentLanguage, text.Get("DownloadHistory_Summary"), entry.Saved, entry.Skipped, entry.Failed);
                row.Children.Add(new TextBlock { Text = state, TextWrapping = TextWrapping.Wrap });
                if (entry.IsBulk && entry.RecentFiles is { Length: > 0 } files)
                    row.Children.Add(new Expander
                    {
                        Header = text.Get("DownloadHistory_Files"),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Content = new TextBlock { Text = string.Join(Environment.NewLine, files), TextWrapping = TextWrapping.Wrap }
                    });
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
