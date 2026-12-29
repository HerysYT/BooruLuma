using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using CommunityToolkit.Mvvm.Messaging;
using KinoshitaProductions.BooruNav.Boorus;
using KinoshitaProductions.BooruNav.Gallery;
using KinoshitaProductions.BooruNav.Localization;
using KinoshitaProductions.BooruNav.Media;
using KinoshitaProductions.BooruNav.Nozomi;
using KinoshitaProductions.BooruNav.Presentation;
using KinoshitaProductions.BooruNav.ViewModels;
using KinoshitaProductions.BooruNav.Views;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav;

public partial class App : Application
{
    /// <summary>
    /// Composition root. Assigned once in <see cref="OnFrameworkInitializationCompleted"/>; controls
    /// that can't take constructor injection (created by XAML) resolve services from here.
    /// </summary>
    public static IServiceProvider Services { get; private set; } = default!;

    public static IBackgroundDownloadService? BackgroundDownloads { get; set; }
    public static IBooruKeyProtector? BooruKeyProtector { get; set; }
    public static Func<TopLevel, Task<string?>>? SignInToPixiv { get; set; }
    public static Func<Uri, bool>? HasDownloadFolderGrant { get; set; }
    public static Func<Uri, string, bool?>? DownloadDocumentExists { get; set; }
    /// <summary>Opens a saved document in another app. Null uses the launcher of the system.</summary>
    public static Func<Uri, bool>? OpenDocument { get; set; }
    /// <summary>Reads a frame of a saved video as an encoded picture. Null keeps the video icon.</summary>
    public static Func<Uri, System.IO.Stream>? ReadVideoThumbnail { get; set; }

    /// <summary>
    /// Whether the runtime device-switcher overlay is shown. A plain switch for now — replace this
    /// with a persisted user setting when one exists.
    /// </summary>
    public static bool ShowDeviceSwitcher { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var services = new ServiceCollection();
        ConfigureServices(services);
        Services = services.BuildServiceProvider();

        var shell = Services.GetRequiredService<ShellViewModel>();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow { DataContext = shell };
            desktop.Exit += (_, _) => shell.Current.SaveGallerySessionCheckpoint();
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime singleViewFactoryApplicationLifetime)
        {
            singleViewFactoryApplicationLifetime.MainViewFactory = () => new ShellView { DataContext = shell };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            singleViewPlatform.MainView = new ShellView { DataContext = shell };
        }

        // The gallery is already visible while the catalog and first page load.
        if (ApplicationLifetime is not null)
            _ = shell.InitializeAsync();

        base.OnFrameworkInitializationCompleted();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        // CommunityToolkit's messenger is the broadcast channel for ViewportChanged.
        services.AddSingleton<IMessenger>(WeakReferenceMessenger.Default);
        services.AddSingleton<IViewportService, ViewportService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<ILocalizationService>(LocalizationService.Instance);
        services.AddSingleton(_ => new NozomiClient());
        services.AddSingleton(_ => new RemoteBooruClient(CreateHttpClient(DecompressionMethods.All,
            allowRedirects: false, useCookies: false)));
        services.AddSingleton(_ => new BooruTagClient(CreateHttpClient(DecompressionMethods.All, allowRedirects: false)));
        services.AddSingleton(_ => new BooruCatalogStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav", "boorus.json"), BooruKeyProtector));
        services.AddSingleton(provider => new ImageLoader(CreateHttpClient(DecompressionMethods.All,
            mediaBooruClient: provider.GetRequiredService<RemoteBooruClient>())));
        services.AddSingleton(provider => new MediaDownloader(CreateHttpClient(DecompressionMethods.None,
            mediaBooruClient: provider.GetRequiredService<RemoteBooruClient>())));
        services.AddSingleton(_ => new DownloadFolderStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav", "download-folder.txt"),
            HasDownloadFolderGrant));
        services.AddSingleton(_ => new DownloadHistoryStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav", "download-history.json")));
        services.AddSingleton(_ => new VideoPreferencesStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav", "start-videos-muted.txt")));
        services.AddSingleton(_ => new TagBlockStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav", "blocked-tags.json")));
        services.AddSingleton(_ => new SearchLibraryStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav", "search-library.json")));
        services.AddSingleton(_ => new GallerySessionStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav", "gallery-session.json")));
        services.AddSingleton(_ => new FavoriteStore(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BooruNav", "favorites.json")));

        services.AddSingleton<ShellViewModel>();
        services.AddTransient<MainViewModel>();
        services.AddTransient<DeviceSwitcherViewModel>();
        services.AddTransient<LanguageSelectorViewModel>();
    }

    internal static SocketsHttpHandler CreateHttpHandler(DecompressionMethods decompression, bool allowRedirects = true,
        bool useCookies = true) => new()
    {
        AutomaticDecompression = decompression,
        AllowAutoRedirect = allowRedirects,
        UseCookies = useCookies,
        // Drop stalled handshakes and idle sockets quickly after mobile network switches or backgrounding.
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    internal static HttpClient CreateHttpClient(DecompressionMethods decompression, bool allowRedirects = true,
        RemoteBooruClient? mediaBooruClient = null, bool useCookies = true)
    {
        var handler = CreateHttpHandler(decompression, allowRedirects, useCookies);
        var client = new HttpClient(mediaBooruClient is null ? handler : new MediaRefererHandler(handler, mediaBooruClient));
        client.DefaultRequestHeaders.UserAgent.ParseAdd(NozomiClient.UserAgent);
        return client;
    }
}
