using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;
using Xunit;

namespace KinoshitaProductions.BooruNav.UiTests;

public class VideoPreviewTests
{
    [AvaloniaTheory]
    [InlineData(320, true)]
    [InlineData(800, false)]
    public async Task Video_autoplays_muted_shows_buffering_and_releases_when_closed_during_load(int width, bool mobile)
    {
        var previousFactory = VideoPlayback.CreateSession;
        var sessions = new List<FakeSession>();
        VideoPlayback.CreateSession = () =>
        {
            var session = new FakeSession();
            sessions.Add(session);
            return session;
        };
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance);
        var view = new MainView { DataContext = model };
        if (mobile) view.Classes.Add("mobile");
        var window = new Window { Width = width, Height = 650, Content = view };
        window.Show();
        try
        {
            var status = view.FindControl<StackPanel>("PreviewVideoStatus").ShouldNotBeNull();
            var progress = view.FindControl<ProgressBar>("PreviewVideoProgress").ShouldNotBeNull();
            var play = view.FindControl<Button>("PreviewPlayButton").ShouldNotBeNull();
            var mute = view.FindControl<Button>("PreviewMuteButton").ShouldNotBeNull();
            var volume = view.FindControl<Slider>("PreviewVolumeSlider").ShouldNotBeNull();
            var first = Video(1);
            model.ShowPreview(first);
            Dispatcher.UIThread.RunJobs();

            var session = sessions.Single();
            session.Source.ShouldBe(first.MediaItems[0].MediaUrl);
            session.Muted.ShouldBeTrue();
            status.IsVisible.ShouldBeTrue();
            progress.IsIndeterminate.ShouldBeTrue();
            play.IsEnabled.ShouldBeTrue();
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            session.Paused.ShouldBeTrue();
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            session.Paused.ShouldBeFalse();
            if (mobile)
            {
                var controls = view.FindControl<Grid>("PreviewVideoControls").ShouldNotBeNull();
                var actions = view.FindControl<Grid>("PhonePreviewActions").ShouldNotBeNull();
                window.UpdateLayout();
                var statusTop = status.TranslatePoint(default, view).ShouldNotBeNull().Y;
                var controlsTop = controls.TranslatePoint(default, view).ShouldNotBeNull().Y;
                var actionsTop = actions.TranslatePoint(default, view).ShouldNotBeNull().Y;
                (statusTop + status.Bounds.Height).ShouldBeLessThanOrEqualTo(controlsTop);
                (controlsTop + controls.Bounds.Height).ShouldBeLessThanOrEqualTo(actionsTop);
                (actionsTop + actions.Bounds.Height).ShouldBeLessThanOrEqualTo(view.Bounds.Height);
                foreach (var control in new Control[] { play, mute, volume, view.FindControl<TextBlock>("PreviewVideoTime").ShouldNotBeNull() })
                {
                    var position = control.TranslatePoint(default, view).ShouldNotBeNull();
                    position.X.ShouldBeGreaterThanOrEqualTo(0);
                    (position.X + control.Bounds.Width).ShouldBeLessThanOrEqualTo(width);
                }
                view.FindControl<Border>("PreviewImageSurface").ShouldNotBeNull().Bounds.Height.ShouldBeGreaterThan(200);
                mute.Bounds.Width.ShouldBeGreaterThanOrEqualTo(48);
                mute.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
                volume.Bounds.Height.ShouldBeGreaterThanOrEqualTo(48);
                volume.Bounds.Width.ShouldBeGreaterThan(80);
            }

            // A slow UI consumes the latest state rather than replaying an obsolete callback backlog.
            for (var index = 0; index < 100; index++)
                session.Report(new VideoPlaybackState(VideoPlaybackPhase.Loading, BufferProgress: index / 100d));
            session.Report(new VideoPlaybackState(VideoPlaybackPhase.Loading, BufferProgress: .45));
            Dispatcher.UIThread.RunJobs();
            progress.IsIndeterminate.ShouldBeFalse();
            progress.Value.ShouldBe(45);

            session.Report(new VideoPlaybackState(VideoPlaybackPhase.Playing, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(8)));
            Dispatcher.UIThread.RunJobs();
            status.IsVisible.ShouldBeFalse();
            view.FindControl<Slider>("PreviewVideoSeek").ShouldNotBeNull().Value.ShouldBe(.25);
            mute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            session.Muted.ShouldBeFalse();
            session.Volume.ShouldBe(100);
            volume.Value = 35;
            Dispatcher.UIThread.RunJobs();
            model.VideoVolume.ShouldBe(35);
            await UntilAsync(() => session.Volume == 35);
            session.Volume.ShouldBe(35);
            mute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            session.Muted.ShouldBeTrue();
            volume.Value.ShouldBe(35);
            mute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            session.Volume.ShouldBe(35);
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            session.Paused.ShouldBeTrue();

            model.ShowPreview(Video(2));
            Dispatcher.UIThread.RunJobs();
            session.Disposed.ShouldBeTrue();
            sessions[1].Muted.ShouldBeTrue();
            status.IsVisible.ShouldBeTrue();

            // A report queued before closing must not update the next preview.
            sessions[1].Report(new VideoPlaybackState(VideoPlaybackPhase.Failed));
            model.ClosePreviewCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            sessions[1].Disposed.ShouldBeTrue();
            status.IsVisible.ShouldBeFalse();
        }
        finally
        {
            window.Close();
            VideoPlayback.CreateSession = previousFactory;
        }
    }

    [AvaloniaFact]
    public async Task Start_muted_preference_is_saved_and_used_for_the_next_video_after_reopening()
    {
        var previousFactory = VideoPlayback.CreateSession;
        var session = new FakeSession();
        VideoPlayback.CreateSession = () => session;
        using var client = new NozomiClient();
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "video.txt");
        var store = new VideoPreferencesStore(path);
        var original = new MainViewModel(client, LocalizationService.Instance, videoPreferences: store);
        var reopened = new MainViewModel(client, LocalizationService.Instance, videoPreferences: new VideoPreferencesStore(path));
        var view = new MainView { DataContext = reopened };
        var window = new Window { Width = 800, Height = 650, Content = view };
        try
        {
            await original.InitializeVideoPreferencesAsync();
            original.StartVideosMuted.ShouldBeTrue();
            original.StartVideosMuted = false;
            original.VideoVolume = 28;
            await original.FlushVideoPreferencesAsync();
            window.Show();

            reopened.ShowPreview(Video(1));
            await UntilAsync(() => session.Source is not null);
            reopened.StartVideosMuted.ShouldBeFalse();
            session.Muted.ShouldBeFalse();
            reopened.VideoVolume.ShouldBe(28);
            session.Volume.ShouldBe(28);
        }
        finally
        {
            window.Close();
            VideoPlayback.CreateSession = previousFactory;
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [AvaloniaTheory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public async Task Legacy_video_preferences_keep_start_muted_choice_and_default_volume(string stored, bool muted)
    {
        using var client = new NozomiClient();
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "video.txt");
        try
        {
            await File.WriteAllTextAsync(path, stored, TestContext.Current.CancellationToken);
            var model = new MainViewModel(client, LocalizationService.Instance, videoPreferences: new VideoPreferencesStore(path));
            await model.InitializeVideoPreferencesAsync();
            model.StartVideosMuted.ShouldBe(muted);
            model.VideoVolume.ShouldBe(100);
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [AvaloniaFact]
    public async Task Rapid_volume_changes_preserve_latest_value_and_muted_choice_after_reopening()
    {
        using var client = new NozomiClient();
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "video.txt");
        try
        {
            var model = new MainViewModel(client, LocalizationService.Instance, videoPreferences: new VideoPreferencesStore(path));
            await model.InitializeVideoPreferencesAsync();
            model.StartVideosMuted = false;
            foreach (var value in new[] { 25, 40, 40, 0, 0, 75, 31 })
                model.VideoVolume = value;
            await model.FlushVideoPreferencesAsync();

            var reopened = new MainViewModel(client, LocalizationService.Instance, videoPreferences: new VideoPreferencesStore(path));
            await reopened.InitializeVideoPreferencesAsync();
            reopened.StartVideosMuted.ShouldBeFalse();
            reopened.VideoVolume.ShouldBe(31);

            reopened.VideoVolume = 0;
            reopened.StartVideosMuted = true;
            await reopened.FlushVideoPreferencesAsync();
            var silent = new MainViewModel(client, LocalizationService.Instance, videoPreferences: new VideoPreferencesStore(path));
            await silent.InitializeVideoPreferencesAsync();
            silent.VideoVolume.ShouldBe(0);
            silent.StartVideosMuted.ShouldBeTrue();
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    [AvaloniaFact]
    public async Task Changing_volume_before_loading_preserves_the_saved_start_muted_choice()
    {
        using var client = new NozomiClient();
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "video.txt");
        try
        {
            await File.WriteAllTextAsync(path, "false", TestContext.Current.CancellationToken);
            var model = new MainViewModel(client, LocalizationService.Instance, videoPreferences: new VideoPreferencesStore(path));
            model.VideoVolume = 33;
            await model.FlushVideoPreferencesAsync();

            var reopened = new MainViewModel(client, LocalizationService.Instance, videoPreferences: new VideoPreferencesStore(path));
            await reopened.InitializeVideoPreferencesAsync();
            reopened.VideoVolume.ShouldBe(33);
            reopened.StartVideosMuted.ShouldBeFalse();
        }
        finally
        {
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        while (!ready()) await Task.Delay(10, limit.Token);
    }

    [AvaloniaFact]
    public void Video_starts_with_the_light_copy_and_switches_to_the_original_when_asked()
    {
        var previousFactory = VideoPlayback.CreateSession;
        var sessions = new List<FakeSession>();
        VideoPlayback.CreateSession = () =>
        {
            sessions.Add(new FakeSession());
            return sessions[^1];
        };
        using var client = new NozomiClient();
        var model = new MainViewModel(client, LocalizationService.Instance);
        var view = new MainView { DataContext = model };
        var window = new Window { Width = 800, Height = 650, Content = view };
        window.Show();
        try
        {
            var video = Video(1);
            var light = new VideoPreview(new Uri("https://media.example.invalid/1-480.mp4"), 640, 480);
            model.ShowPreview(video with { MediaItems = [video.MediaItems[0] with { HasOriginal = true, VideoPreview = light }] });
            Dispatcher.UIThread.RunJobs();
            sessions.Single().Media!.VideoPreview.ShouldBe(light);
            var button = view.FindControl<Button>("ViewOriginalVideoButton").ShouldNotBeNull();
            button.IsVisible.ShouldBeTrue();

            button.Command!.Execute(null);
            Dispatcher.UIThread.RunJobs();
            sessions.Count.ShouldBe(2);
            sessions[0].Disposed.ShouldBeTrue();
            sessions[1].Media!.VideoPreview.ShouldBeNull();
            button.IsVisible.ShouldBeFalse();
        }
        finally
        {
            window.Close();
            VideoPlayback.CreateSession = previousFactory;
        }
    }

    private static NozomiPost Video(uint id)
    {
        var thumbnail = new Uri("fixture://gallery/thumbnail.webp");
        var source = new Uri($"https://media.example.invalid/{id}.mp4");
        return new NozomiPost(id, [new NozomiMedia(thumbnail, thumbnail, source, true, 640, 480, "mp4")], []);
    }

    private sealed class FakeSession : IVideoPlaybackSession
    {
        private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Control Surface { get; } = new Border();
        public event Action<VideoPlaybackState>? StateChanged;
        public Uri? Source { get; private set; }
        public int Volume { get; private set; }
        public bool Muted => Volume == 0;
        public bool Paused { get; private set; }
        public bool Disposed { get; private set; }

        public NozomiMedia? Media { get; private set; }

        public Task StartAsync(NozomiMedia media, int volume)
        {
            Media = media;
            return StartAsync(media.MediaUrl, volume);
        }

        public Task StartAsync(Uri source, int volume)
        {
            Source = source;
            Volume = volume;
            return _opened.Task;
        }

        public void Report(VideoPlaybackState state) => StateChanged?.Invoke(state);

        public Task SetVolumeAsync(int volume)
        {
            Volume = volume;
            return Task.CompletedTask;
        }

        public Task SetPausedAsync(bool paused)
        {
            Paused = paused;
            return Task.CompletedTask;
        }

        public Task SeekAsync(double position) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _opened.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
