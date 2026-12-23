using Android.App;
using Android.Content.PM;
using Android.OS;
using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Android;
using KinoshitaProductions.BooruNav.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace KinoshitaProductions.BooruNav.Android;

[Activity(
    Label = "BooruLuma",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/booruchan",
    MainLauncher = true,
    WindowSoftInputMode = global::Android.Views.SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public class MainActivity : AvaloniaMainActivity
{
    private static WeakReference<MainActivity>? _current;
    private bool _resumed;
    private PixivLoginDialog? _pixivLogin;
    internal static bool IsForeground { get; private set; }
    internal static event Action<bool>? ForegroundChanged;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _current = new(this);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        IsForeground = true;
        ForegroundChanged?.Invoke(true);
        App.Services?.GetService<ShellViewModel>()?.Current.RequestDownloadFolderRefresh();
    }

    protected override void OnPause()
    {
        App.Services?.GetService<ShellViewModel>()?.Current.SaveGallerySessionCheckpoint();
        _resumed = false;
        IsForeground = false;
        ForegroundChanged?.Invoke(false);
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _pixivLogin?.Dismiss();
        base.OnDestroy();
    }

    internal static async Task<string?> SignInToPixivAsync()
    {
        if (_current is null || !_current.TryGetTarget(out var activity) || !activity._resumed ||
            activity.IsFinishing || activity.IsDestroyed || activity._pixivLogin is not null)
            return null;

        using var dialog = new PixivLoginDialog(activity);
        activity._pixivLogin = dialog;
        try
        {
            return await dialog.OpenAsync();
        }
        finally
        {
            if (dialog.IsShowing)
                dialog.Dismiss();
            activity._pixivLogin = null;
        }
    }

    internal static void RequestDownloadNotificationPermission()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33) ||
            _current is null || !_current.TryGetTarget(out var activity) || !activity._resumed ||
            activity.IsFinishing || activity.IsDestroyed ||
            activity.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications) == Permission.Granted)
            return;

        var preferences = activity.GetSharedPreferences("download-notifications", global::Android.Content.FileCreationMode.Private)!;
        if (preferences.GetBoolean("requested", false))
            return;
        // A denial must not prevent the foreground service or cause another prompt next download.
        preferences.Edit()!.PutBoolean("requested", true)!.Apply();
        activity.RequestPermissions([global::Android.Manifest.Permission.PostNotifications], 17041);
    }
}
