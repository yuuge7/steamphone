using Android.Content;
using AndroidX.Core.Content;
using Steamphone.Core;
using Steamphone.Services;
using Application = Android.App.Application;

namespace Steamphone.Platforms.Android;

public sealed class AndroidMonitoringController(MonitorState state) : IMonitoringController
{
    private const string WantedKey = "monitoring.wanted";

    /// <summary>True from a start until the user stops monitoring. It survives reboots for the optional reminder.</summary>
    public static bool IsWanted
    {
        get => Preferences.Default.Get(WantedKey, false);
        set => Preferences.Default.Set(WantedKey, value);
    }

    public async Task StartAsync(bool askForNotifications = true)
    {
        // Monitoring also works without its notification.
        if (askForNotifications && OperatingSystem.IsAndroidVersionAtLeast(33))
            await Permissions.RequestAsync<Permissions.PostNotifications>();
        // Always send the request. If an earlier run is still stopping, the service starts again after it.
        ContextCompat.StartForegroundService(Application.Context, new Intent(Application.Context, typeof(PresenceService)));
        var deadline = DateTime.UtcNow.AddSeconds(15);
        do await Task.Delay(100);
        while (!state.Snapshot.Running && DateTime.UtcNow < deadline);
        if (!state.Snapshot.Running) throw new AppException(AppError.ServiceNotStarted);
    }

    public async Task StopAsync()
    {
        IsWanted = false;
        if (!state.Snapshot.Running) return;
        var intent = new Intent(Application.Context, typeof(PresenceService)).SetAction(PresenceService.StopAction);
        Application.Context.StartService(intent);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (state.Snapshot.Running && DateTime.UtcNow < deadline) await Task.Delay(100);
        if (state.Snapshot.Running) throw new AppException(AppError.ServiceStillStopping);
    }
}
