using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Microsoft.Extensions.DependencyInjection;
using Steamphone.Core;
using Steamphone.Core.Localization;
using Steamphone.Services;

namespace Steamphone.Platforms.Android;

/// <summary>Android calls this service on the main thread. Each run's cleanup returns there before changing its state.</summary>
[Service(Name = "com.steamphone.app.PresenceService", Exported = false,
    ForegroundServiceType = ForegroundService.TypeSpecialUse)]
public sealed class PresenceService : Service
{
    public const string StopAction = "com.steamphone.app.STOP";
    private readonly ServiceRuns runs = new();
    private CancellationTokenSource? cancellation;
    private PowerManager.WakeLock? wakeLock;
    private volatile string? lastText;
    private bool destroyed;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == StopAction)
        {
            AndroidMonitoringController.IsWanted = false;
            if (runs.Stop(startId)) cancellation?.Cancel();
            else StopSelf(startId);
            return StartCommandResult.NotSticky;
        }
        AndroidMonitoringController.IsWanted = true;
        AndroidNotifications.CancelRestartReminder(this);
        // Android requires this after every foreground start request, including repeated ones.
        var notification = AndroidNotifications.Monitoring(this, lastText ?? AppText.Current["Monitor_Starting"]);
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            StartForeground(AndroidNotifications.MonitoringId, notification, ForegroundService.TypeSpecialUse);
        else StartForeground(AndroidNotifications.MonitoringId, notification);
        var monitor = IPlatformApplication.Current!.Services.GetRequiredService<MonitorState>();
        if (runs.Start(startId, ending: monitor.Snapshot.Fault is not null)) BeginRun();
        return StartCommandResult.Sticky;
    }

    private void BeginRun()
    {
        var current = cancellation = new CancellationTokenSource();
        var power = (PowerManager)GetSystemService(PowerService)!;
        var runLock = wakeLock = power.NewWakeLock(WakeLockFlags.Partial, "Steamphone:Presence");
        runLock?.SetReferenceCounted(false);
        var services = IPlatformApplication.Current!.Services;
        var worker = services.GetRequiredService<MonitoringWorker>();
        var monitor = services.GetRequiredService<MonitorState>();
        var device = services.GetRequiredService<IDeviceServices>();
        var steam = services.GetRequiredService<SteamConnection>();
        services.GetRequiredService<FriendAlertService>();
        // From here, a fault means that this run is ending.
        monitor.Update(x => x with { Fault = null });
        lastText = null;
        _ = Task.Run(async () =>
        {
            var renewAt = SystemClock.ElapsedRealtime() + 5 * 60 * 1000L;
            try
            {
                await worker.RunAsync(message =>
                {
                    var snapshot = monitor.Snapshot;
                    var hold = snapshot.KeepConnectionWhenLocked && !device.IsInteractive && device.HasInternet &&
                        snapshot.Visibility != VisibilityMode.LocalOnly && steam.State.Phase != ConnectionPhase.NeedsLogin;
                    if (!hold && runLock?.IsHeld == true) runLock.Release();
                    if (hold && (runLock?.IsHeld != true || SystemClock.ElapsedRealtime() >= renewAt))
                    {
                        runLock?.Acquire(10 * 60 * 1000L);
                        renewAt = SystemClock.ElapsedRealtime() + 5 * 60 * 1000L;
                    }
                    if (lastText != message) AndroidNotifications.UpdateMonitoring(this, message);
                    lastText = message;
                }, current.Token);
            }
            finally
            {
                if (runLock?.IsHeld == true) runLock.Release();
                MainThread.BeginInvokeOnMainThread(() => FinishRun(current, monitor));
            }
        });
    }

    private void FinishRun(CancellationTokenSource finished, MonitorState monitor)
    {
        finished.Dispose();
        if (cancellation == finished) cancellation = null;
        if (destroyed)
        {
            // The run's last message may have been posted after Android removed the notification.
            // Android ignores this if a newer service is already using it.
            AndroidNotifications.CancelMonitoring(this);
            return;
        }
        if (runs.Finished() is not { } stopId)
        {
            BeginRun();
            return;
        }
        if (monitor.Snapshot.Fault is not null) AndroidMonitoringController.IsWanted = false;
        StopForeground(StopForegroundFlags.Remove);
        // The ID keeps the service alive if Android already queued a newer start.
        StopSelf(stopId);
    }

    public override void OnDestroy()
    {
        destroyed = true;
        cancellation?.Cancel();
        if (wakeLock?.IsHeld == true) wakeLock.Release();
        base.OnDestroy();
    }
}
