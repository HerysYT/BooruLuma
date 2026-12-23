using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace KinoshitaProductions.BooruNav.Views;

public partial class MainView
{
    private TaskCompletionSource<BooruEdit?>? _mobileBooruEditor;

    private async Task<BooruEdit?> ShowMobileBooruEditorAsync(
        Grid editor, TaskCompletionSource<BooruEdit?> result, CancellationTokenSource lifetime)
    {
        if (Content is not Control gallery)
            return null;

        _mobileBooruEditor = result;
        var galleryWasEnabled = gallery.IsEnabled;
        // The editor is dark by design; without this, a phone in light mode draws dark text on it.
        var overlay = new ThemeVariantScope
        {
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            Child = new Grid { Background = Brush.Parse("#20202C"), Children = { editor } }
        };
        editor.Margin = new Thickness(12);
        Content = null;
        var container = new Grid { Children = { gallery, overlay } };
        gallery.IsEnabled = false;
        Content = container;
        void CancelWhenDetached(object? sender, VisualTreeAttachmentEventArgs args) => result.TrySetResult(null);
        void CancelOnBack(object? sender, KeyEventArgs args)
        {
            if (args.Key is Key.Escape or Key.BrowserBack)
            {
                args.Handled = true;
                result.TrySetResult(null);
            }
        }
        DetachedFromVisualTree += CancelWhenDetached;
        AddHandler(KeyDownEvent, CancelOnBack, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        try
        {
            editor.Focus();
            return await result.Task;
        }
        finally
        {
            lifetime.Cancel();
            DetachedFromVisualTree -= CancelWhenDetached;
            RemoveHandler(KeyDownEvent, CancelOnBack);
            Content = null;
            container.Children.Clear();
            gallery.IsEnabled = galleryWasEnabled;
            Content = gallery;
            _mobileBooruEditor = null;
        }
    }
}
