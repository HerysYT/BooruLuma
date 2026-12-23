using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

public sealed class DownloadHistoryViewTests
{
    [AvaloniaFact]
    public async Task Saved_files_are_listed_as_buttons_and_a_missing_one_is_explained()
    {
        var directory = Path.Combine(Path.GetTempPath(), "BooruLuma-History-UI-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var store = new DownloadHistoryStore(Path.Combine(directory, "history.json"));
        await store.AppendAsync(new DownloadHistoryEntry(DateTimeOffset.UtcNow, "Fixture", "failed.png", false, DownloadHistoryOutcome.Failed, 0, 0, 1));
        await store.AppendAsync(new DownloadHistoryEntry(DateTimeOffset.UtcNow, "Fixture", "clip.mp4", false, DownloadHistoryOutcome.Succeeded, 1, 0, 0));
        string[] requested = [];
        var history = new DownloadHistoryView();
        var window = new Window { Width = 400, Height = 700, Content = history };
        window.Show();
        try
        {
            await history.ShowAsync(store, (names, _) =>
            {
                requested = [.. names];
                return Task.FromResult<IReadOnlyDictionary<string, IStorageFile>>(new Dictionary<string, IStorageFile>());
            }, _ => Task.FromResult(true));
            window.UpdateLayout();
            requested.ShouldContain("clip.mp4");
            var row = history.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("saved-file"));
            row.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
            row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            history.GetVisualDescendants().OfType<TextBlock>()
                .ShouldContain(block => block.IsVisible && block.Text == LocalizationService.Instance.Get("DownloadHistory_FileMissing"));
        }
        finally
        {
            history.Close();
            window.Close();
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaTheory]
    [InlineData(320, 480)]
    [InlineData(1100, 760)]
    public async Task History_controls_fit_and_new_downloads_appear_while_open(int width, int height)
    {
        var directory = Path.Combine(Path.GetTempPath(), "BooruLuma-History-UI-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var store = new DownloadHistoryStore(Path.Combine(directory, "history.json"));
        var history = new DownloadHistoryView();
        var window = new Window { Width = width, Height = height, Content = history };
        window.Show();
        try
        {
            await history.ShowAsync(store);
            window.UpdateLayout();
            var buttons = history.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Name is "ClearDownloadHistoryButton" or "CloseDownloadHistoryButton" or
                    "RefreshDownloadHistoryButton").ToArray();
            buttons.Length.ShouldBe(3);
            foreach (var button in buttons)
            {
                button.IsEffectivelyVisible.ShouldBeTrue();
                var point = button.TranslatePoint(default, history)!.Value;
                point.X.ShouldBeGreaterThanOrEqualTo(0);
                point.Y.ShouldBeGreaterThanOrEqualTo(0);
                (point.Y + button.Bounds.Height).ShouldBeLessThanOrEqualTo(history.Bounds.Height + 1);
            }
            await store.AppendAsync(new DownloadHistoryEntry(DateTimeOffset.UtcNow, "Fixture", "new-image.png",
                false, DownloadHistoryOutcome.Succeeded, 1, 0, 0));
            for (var attempt = 0; attempt < 100; attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                if (history.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == "new-image.png"))
                    break;
                await Task.Delay(10, TestContext.Current.CancellationToken);
            }
            history.GetVisualDescendants().OfType<TextBlock>().ShouldContain(block => block.Text == "new-image.png");
            history.Close();
        }
        finally
        {
            history.Close();
            window.Close();
            Directory.Delete(directory, recursive: true);
        }
    }
}
