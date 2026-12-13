using System;
using Trace = System.Diagnostics.Trace;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using KinoshitaProductions.BooruNav.Localization;

namespace KinoshitaProductions.BooruNav.Android;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class DownloadForegroundService : Service
{
    private const string ChannelId = "booruchan-downloads";
    private const int NotificationId = 17040;
    private const long MaximumSessionMilliseconds = 6L * 60 * 60 * 1000;
    internal const string SessionExtra = "download-session";
    private AndroidBackgroundDownloadService.Session? _session;
    private PowerManager.WakeLock? _wakeLock;
    private Java.Lang.Runnable? _deadline;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var session = AndroidBackgroundDownloadService.Active;
        var matches = session is not null && !session.IsDisposed &&
            intent?.GetStringExtra(SessionExtra) == session.Id;
        // A delayed start from a finished session must not adopt or stop its replacement.
        if (!matches && _session is not null && ReferenceEquals(_session, session))
            return StartCommandResult.NotSticky;
        try
        {
            var notifications = (NotificationManager)GetSystemService(NotificationService)!;
            notifications.CreateNotificationChannel(new NotificationChannel(ChannelId, "Downloads", NotificationImportance.Low));
            // Even a canceled start must meet Android's foreground-promotion deadline before stopping.
            StartForeground(NotificationId, CreateNotification(matches ? session : null), ForegroundService.TypeDataSync);
            if (!matches)
            {
                StopForeground(StopForegroundFlags.Remove);
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }
            AndroidBackgroundDownloadService.Running = this;

            if (!ReferenceEquals(_session, session))
            {
                ReleaseWakeLock();
                _session = session;
                var power = (PowerManager)GetSystemService(PowerService)!;
                _wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "BooruChan:Downloads");
                _wakeLock!.SetReferenceCounted(false);
                _wakeLock.Acquire(MaximumSessionMilliseconds);
                // Bound the wake lock and transfer together, including on Android versions without OnTimeout.
                _deadline = new Java.Lang.Runnable(() =>
                {
                    if (!ReferenceEquals(_session, session)) return;
                    session!.Cancel();
                    StopDownload();
                });
                AndroidBackgroundDownloadService.MainHandler.PostDelayed(_deadline, MaximumSessionMilliseconds);
            }
            session!.Started();
            try { MainActivity.RequestDownloadNotificationPermission(); }
            catch (Exception error) { Trace.TraceWarning("Notification permission prompt failed: {0}", error.GetType().Name); }
        }
        catch (Exception error)
        {
            if (matches) session?.Failed(error);
            _session = null;
            StopDownload();
        }
        // Transfers are in-process and cannot safely resume after process death without a persisted queue.
        return StartCommandResult.NotSticky;
    }

    internal void UpdateNotification(AndroidBackgroundDownloadService.Session session)
    {
        if (!ReferenceEquals(_session, session)) return;
        try
        {
            var notifications = (NotificationManager)GetSystemService(NotificationService)!;
            notifications.Notify(NotificationId, CreateNotification(session));
        }
        catch (Exception error) { Trace.TraceWarning("Download notification update failed: {0}", error.GetType().Name); }
    }

    private Notification CreateNotification(AndroidBackgroundDownloadService.Session? session)
    {
        var text = LocalizationService.Instance;
        var open = new Intent(this, typeof(MainActivity));
        open.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        var content = PendingIntent.GetActivity(this, 0, open, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var description = text.Get("Library_Downloading");
        if (session is { Completed: > 0 } || session?.Total is not null)
            description += session!.Total is { } total ? $" ({session.Completed}/{total})" : $" ({session.Completed})";
        var builder = new Notification.Builder(this, ChannelId)
            .SetSmallIcon(Resource.Drawable.ic_download)
            .SetContentTitle("BooruLuma")
            .SetContentText(description)
            .SetContentIntent(content)
            .SetOngoing(true)
            .SetOnlyAlertOnce(true)
            .SetForegroundServiceBehavior((int)NotificationForegroundService.Immediate)
            .SetVisibility(NotificationVisibility.Private)
            .SetCategory(Notification.CategoryProgress)
            .SetProgress(session?.Total ?? 0, session?.Completed ?? 0, session?.Total is null);
        if (session is not null)
        {
            var cancel = new Intent(this, typeof(DownloadCancelReceiver));
            // PendingIntent identity includes the action, so an old notification cannot cancel a new session.
            cancel.SetAction("io.github.herysyt.booruchan.CANCEL_DOWNLOAD." + session.Id);
            cancel.PutExtra(SessionExtra, session.Id);
            var pending = PendingIntent.GetBroadcast(this, 0, cancel, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
            builder.AddAction(new Notification.Action.Builder((global::Android.Graphics.Drawables.Icon?)null,
                text.Get("Library_CancelDownload"), pending).Build());
        }
        return builder.Build();
    }

    public override void OnTimeout(int startId, ForegroundService fgsType)
    {
        _session?.Cancel();
        StopDownload();
    }

    internal void StopDownload()
    {
        ReleaseWakeLock();
        if (ReferenceEquals(AndroidBackgroundDownloadService.Running, this))
            AndroidBackgroundDownloadService.Running = null;
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    private void ReleaseWakeLock()
    {
        if (_deadline is not null)
        {
            AndroidBackgroundDownloadService.MainHandler.RemoveCallbacks(_deadline);
            _deadline.Dispose();
            _deadline = null;
        }
        if (_wakeLock is not null)
        {
            if (_wakeLock.IsHeld) _wakeLock.Release();
            _wakeLock.Dispose();
            _wakeLock = null;
        }
    }

    public override void OnDestroy()
    {
        if (ReferenceEquals(AndroidBackgroundDownloadService.Running, this))
            AndroidBackgroundDownloadService.Running = null;
        ReleaseWakeLock();
        _session?.Cancel();
        base.OnDestroy();
    }
}

[BroadcastReceiver(Enabled = true, Exported = false)]
public sealed class DownloadCancelReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        var session = AndroidBackgroundDownloadService.Active;
        if (session is not null && intent?.GetStringExtra(DownloadForegroundService.SessionExtra) == session.Id)
            session.Cancel();
    }
}
