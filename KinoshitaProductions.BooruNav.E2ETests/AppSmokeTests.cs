using Microsoft.Extensions.DependencyInjection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Shouldly;

namespace KinoshitaProductions.BooruNav.E2ETests;

/// <summary>
/// End-to-end smoke tests that drive the real <see cref="MainWindow"/> — the same window the
/// Desktop head shows — wired up exactly as <c>App.OnFrameworkInitializationCompleted</c> does
/// it. In-process and cross-platform (runs on Linux/CI with no display server).
/// </summary>
public class AppSmokeTests
{
    private static MainWindow ShowMainWindow()
    {
        var shell = new ShellViewModel(BooruNav.App.Services.GetRequiredService<MainViewModel>());
        var window = new MainWindow { DataContext = shell };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaFact]
    public void Main_window_hosts_the_main_view()
    {
        var window = ShowMainWindow();

        window.GetVisualDescendants().OfType<MainView>().Count().ShouldBe(1);
        window.GetVisualDescendants().OfType<WelcomeView>().ShouldBeEmpty();
        var gallery = window.GetVisualDescendants().OfType<MainView>().Single();
        var selector = gallery.FindControl<ComboBox>("BooruSelector").ShouldNotBeNull();
        selector.Items.Cast<BooruSite>().ShouldBe([BooruSite.Safebooru, BooruSite.Gelbooru]);
        selector.SelectedItem.ShouldBe(BooruSite.Safebooru);
        gallery.FindControl<Button>("AddBooruButton")!.IsVisible.ShouldBeTrue();
        window.Title.ShouldBe("BooruLuma");
        window.Close();
    }

    [AvaloniaFact]
    public void Gallery_status_flows_end_to_end_to_the_rendered_text()
    {
        var window = ShowMainWindow();

        var gallery = window.GetVisualDescendants().OfType<MainView>().Single();
        gallery.FindControl<TextBlock>("GalleryStatus")!.Text
            .ShouldBe(LocalizationService.Instance.Get("Gallery_Ready"));
        window.Close();
    }
}
