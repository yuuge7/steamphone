using Android.App;
using Android.Content;
using Microsoft.Extensions.DependencyInjection;
using Steamphone.Core;

namespace Steamphone.Platforms.Android;

/// <summary>After a reboot, offers to resume monitoring. It never starts monitoring and needs no Steam login.</summary>
[BroadcastReceiver(Name = "com.steamphone.app.RestartReminderReceiver", Exported = false)]
[IntentFilter([Intent.ActionBootCompleted])]
public sealed class RestartReminderReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action != Intent.ActionBootCompleted || !AndroidMonitoringController.IsWanted) return;
        var services = IPlatformApplication.Current?.Services;
        if (services is null || GoAsync() is not { } pending) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var settings = await services.GetRequiredService<AppDatabase>().GetSettingsAsync();
                // The user may have opened the app and started monitoring already.
                if (settings.RemindAfterReboot && !services.GetRequiredService<MonitorState>().Snapshot.Running)
                    AndroidNotifications.ShowRestartReminder(context);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            finally { pending.Finish(); }
        });
    }
}
