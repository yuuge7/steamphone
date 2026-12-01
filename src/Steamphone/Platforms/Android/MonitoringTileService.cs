using Android.App;
using Android.Content;
using Android.OS;
using Android.Service.QuickSettings;
using Microsoft.Extensions.DependencyInjection;
using Steamphone.Core;
using Steamphone.Core.Localization;
using Steamphone.Services;

namespace Steamphone.Platforms.Android;

/// <summary>
/// Starts or stops monitoring from Quick Settings. A locked phone must be unlocked first, because this changes what
/// friends see. If app detection or the Steam login is missing, a tap opens the app instead.
/// </summary>
[Service(Name = "com.steamphone.app.MonitoringTileService", Exported = true, Label = "Steamphone",
    Icon = "@drawable/presence_notification", Permission = "android.permission.BIND_QUICK_SETTINGS_TILE")]
[IntentFilter([ActionQsTile])]
[MetaData("android.service.quicksettings.TOGGLEABLE_TILE", Value = "true")]
public sealed class MonitoringTileService : TileService
{
    private static IServiceProvider Services => IPlatformApplication.Current!.Services;
    private MonitorState? observed;
    private bool busy;

    public override void OnStartListening()
    {
        base.OnStartListening();
        StopObserving();
        observed = Services.GetRequiredService<MonitorState>();
        observed.Changed += OnMonitorChanged;
        Render(observed.Snapshot);
    }

    public override void OnStopListening()
    {
        StopObserving();
        base.OnStopListening();
    }

    public override void OnDestroy()
    {
        StopObserving();
        base.OnDestroy();
    }

    private void StopObserving()
    {
        if (observed is not null) observed.Changed -= OnMonitorChanged;
        observed = null;
    }

    private void OnMonitorChanged(MonitorSnapshot value) => MainThread.BeginInvokeOnMainThread(() =>
    {
        if (observed is not null) Render(observed.Snapshot);
    });

    private void Render(MonitorSnapshot snapshot)
    {
        if (QsTile is not { } tile) return;
        tile.State = busy ? TileState.Unavailable : snapshot.Running ? TileState.Active : TileState.Inactive;
        tile.Label = "Steamphone";
        var text = AppText.Current[!snapshot.Running ? "Tile_Off" : $"Visibility_{snapshot.Visibility}"];
        if (OperatingSystem.IsAndroidVersionAtLeast(29)) tile.Subtitle = text;
        tile.ContentDescription = $"Steamphone, {text}";
        tile.UpdateTile();
    }

    public override void OnClick()
    {
        base.OnClick();
        if (IsLocked) UnlockAndRun(new Java.Lang.Runnable(() => _ = ToggleAsync()));
        else _ = ToggleAsync();
    }

    private async Task ToggleAsync()
    {
        if (busy) return;
        busy = true;
        var monitor = Services.GetRequiredService<MonitorState>();
        try
        {
            var controller = Services.GetRequiredService<IMonitoringController>();
            if (monitor.Snapshot.Running) await controller.StopAsync();
            else if (await CanStartAsync())
            {
                Services.GetRequiredService<SteamConnection>().RetryConnection();
                await controller.StartAsync(askForNotifications: false);
            }
            else OpenApp();
        }
        // Android can refuse to start a service from the background. Opening the app always works.
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            OpenApp();
        }
        finally
        {
            busy = false;
            Render(monitor.Snapshot);
        }
    }

    private static async Task<bool> CanStartAsync()
    {
        if (!Services.GetRequiredService<IDeviceServices>().HasUsageAccess) return false;
        return (await Services.GetRequiredService<AppDatabase>().GetSettingsAsync()).Visibility == VisibilityMode.LocalOnly ||
            await Services.GetRequiredService<ICredentialStore>().ReadAsync() is not null;
    }

    private void OpenApp()
    {
        var intent = new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask | ActivityFlags.SingleTop);
        if (OperatingSystem.IsAndroidVersionAtLeast(34))
            StartActivityAndCollapse(PendingIntent.GetActivity(this, 3, intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!);
        else
#pragma warning disable CA1422 // Android 14 replaced this overload.
            StartActivityAndCollapse(intent);
#pragma warning restore CA1422
    }
}
