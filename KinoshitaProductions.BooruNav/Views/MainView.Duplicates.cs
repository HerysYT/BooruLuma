using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using KinoshitaProductions.BooruNav.Controls;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Nozomi;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private CancellationTokenSource? _copiesRequest;
    private Control? _copiesReturnFocus;

    private void OnViewCopies(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: GalleryTile tile } || Gallery is not { } model || model.IsBulkSelecting)
            return;
        OpenCopies(false);
        _copiesReturnFocus = sender as Control;
        DisplayCopies(model.GetCopies(tile.Post));
    }

    private async void OnFindSimilarCopies(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (Gallery is not { CanFindSimilarCopies: true, SelectedPost: { } post } model ||
            App.Services?.GetService<ImageLoader>() is not { } loader)
            return;
        PreviewOptionsButton.Flyout?.Hide();
        OpenCopies(true);
        _copiesReturnFocus = PreviewOptionsButton;
        var request = new CancellationTokenSource();
        _copiesRequest = request;
        try
        {
            var posts = await model.FindSimilarCopiesAsync(post, loader, request.Token);
            if (_copiesRequest == request && CopiesOverlay.IsVisible)
                DisplayCopies(posts);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("Unable to compare loaded copies: {0}", error.GetType().Name);
            if (_copiesRequest == request)
                CopiesStatus.Text = LocalizationService.Instance.Get("Copies_Failed");
        }
        finally
        {
            if (_copiesRequest == request) _copiesRequest = null;
            request.Dispose();
        }
    }

    private void OpenCopies(bool suggestions)
    {
        CloseCopies();
        CopiesHeading.Text = LocalizationService.Instance.Get(suggestions ? "Copies_Suggestions" : "Copies_View");
        CopiesStatus.Text = LocalizationService.Instance.Get(suggestions ? "Copies_Checking" : "Copies_Hint");
        CopiesOverlay.IsVisible = true;
        RefreshPreviewVideoSurface();
        CloseCopiesButton.Focus();
    }

    private void DisplayCopies(IReadOnlyList<NozomiPost> posts)
    {
        CopiesStatus.Text = LocalizationService.Instance.Get(posts.Count == 0 ? "Copies_Empty" : "Copies_Hint");
        CopiesResults.ItemTemplate ??= new FuncDataTemplate<NozomiPost>((post, _) =>
            post is null ? null : CreateCopyButton(post));
        CopiesResults.ItemsSource = posts;
        if (posts.Count > 0)
            CopiesResults.ScrollIntoView(0);
    }

    private Button CreateCopyButton(NozomiPost post)
    {
        var label = post.Width > 0 && post.Height > 0
            ? string.Format(LocalizationService.Instance.CurrentLanguage,
                LocalizationService.Instance.Get("Copies_Open"), post.Width, post.Height)
            : LocalizationService.Instance.Get("Copies_OpenUnknown");
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("72,*"), ColumnSpacing = 12 };
        if (post.ThumbnailUrl != post.MediaUrl && post.ThumbnailUrl != post.MediaItems[0].VideoPreview?.Url &&
            System.IO.Path.GetExtension(post.ThumbnailUrl.AbsolutePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".avif")
        {
            row.Children.Add(new RemoteImage
            {
                Request = new ImageRequest(post.ThumbnailUrl), IsThumbnail = true, DecodeSize = 96,
                Width = 72, Height = 72, Stretch = Stretch.Uniform
            });
        }
        var text = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var button = new Button { Classes = { "copy-result" }, Content = row,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 80, Padding = new Thickness(8) };
        Avalonia.Automation.AutomationProperties.SetName(button, label);
        button.Click += (_, args) =>
        {
            args.Handled = true;
            CloseCopies();
            Gallery?.ShowPreview(post);
        };
        return button;
    }

    private void OnCloseCopies(object? sender, RoutedEventArgs e) => CloseCopies();

    private void OnCopiesKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.BrowserBack)
        {
            CloseCopies();
            e.Handled = true;
        }
    }

    private void CloseCopies()
    {
        var request = _copiesRequest;
        _copiesRequest = null;
        request?.Cancel();
        CopiesOverlay.IsVisible = false;
        CopiesResults.ItemsSource = null;
        RefreshPreviewVideoSurface();
        var focus = _copiesReturnFocus;
        _copiesReturnFocus = null;
        if (focus?.IsVisible == true) focus.Focus();
    }
}
