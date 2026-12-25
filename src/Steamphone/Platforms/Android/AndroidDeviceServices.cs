using Android.App;
using Android.App.Usage;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Steamphone.Core;
using Steamphone.Services;
using Application = Android.App.Application;

namespace Steamphone.Platforms.Android;

public sealed class AndroidDeviceServices : IDeviceServices
{
    private readonly Context context = Application.Context;
    private readonly ForegroundTimeline timeline = new();
    private readonly ScreenReceiver screenReceiver;

    public AndroidDeviceServices()
    {
        screenReceiver = new ScreenReceiver(() => EnvironmentChanged?.Invoke());
        var filter = new IntentFilter();
        filter.AddAction(Intent.ActionScreenOn);
        filter.AddAction(Intent.ActionScreenOff);
        filter.AddAction(Intent.ActionUserPresent);
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) context.RegisterReceiver(screenReceiver, filter, ReceiverFlags.NotExported);
        else context.RegisterReceiver(screenReceiver, filter);
        Connectivity.Current.ConnectivityChanged += (_, _) => EnvironmentChanged?.Invoke();
    }

    public event Action? EnvironmentChanged;
    public bool HasInternet => Connectivity.Current.NetworkAccess == NetworkAccess.Internet;
    public bool IsScreenOn => ((PowerManager)context.GetSystemService(Context.PowerService)!).IsInteractive;
    public bool IsInteractive => IsScreenOn &&
        !((KeyguardManager)context.GetSystemService(Context.KeyguardService)!).IsKeyguardLocked;

    private sealed class ScreenReceiver(Action changed) : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => changed();
    }

    public bool HasUsageAccess
    {
        get
        {
            var manager = (AppOpsManager)context.GetSystemService(Context.AppOpsService)!;
            return manager.CheckOpNoThrow(AppOpsManager.OpstrGetUsageStats!, global::Android.OS.Process.MyUid(), context.PackageName!) == AppOpsManagerMode.Allowed;
        }
    }
    public bool BatteryOptimized => !((PowerManager)context.GetSystemService(Context.PowerService)!)
        .IsIgnoringBatteryOptimizations(context.PackageName!);
    public bool NotificationsAllowed => ((NotificationManager)context.GetSystemService(Context.NotificationService)!).AreNotificationsEnabled();

    public Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(CancellationToken cancellation) => Task.Run<IReadOnlyList<InstalledApp>>(() =>
    {
        var manager = context.PackageManager!;
        var result = new List<InstalledApp>();
        // QUERY_ALL_PACKAGES is intentional: show installed system apps as well as launcher apps.
        foreach (var application in manager.GetInstalledApplications(PackageInfoFlags.MetaData))
        {
            cancellation.ThrowIfCancellationRequested();
            if (application.PackageName == context.PackageName) continue;
            try
            {
                var label = manager.GetApplicationLabel(application)?.ToString();
                var packageName = application.PackageName!;
                result.Add(new InstalledApp(packageName, string.IsNullOrWhiteSpace(label) ? packageName : label,
                    LoadIcon(manager, application), (application.Flags & ApplicationInfoFlags.System) != 0));
            }
            catch (PackageManager.NameNotFoundException) { } // The package may be uninstalled while scanning.
        }
        return result.OrderBy(x => x.IsSystem).ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }, cancellation);

    private static byte[] LoadIcon(PackageManager manager, ApplicationInfo application)
    {
        try { return Render(manager.GetApplicationIcon(application)); }
        catch (PackageManager.NameNotFoundException) { throw; }
        // One app with a broken icon must not hide every other app.
        catch (Exception) { return Render(manager.DefaultActivityIcon); }
    }

    private static byte[] Render(global::Android.Graphics.Drawables.Drawable? drawable)
    {
        using var icon = drawable;
        using var bitmap = Bitmap.CreateBitmap(72, 72, Bitmap.Config.Argb8888!)!;
        using (var canvas = new Canvas(bitmap))
        {
            icon?.SetBounds(0, 0, 72, 72);
            icon?.Draw(canvas);
        }
        using var stream = new MemoryStream();
        bitmap.Compress(Bitmap.CompressFormat.Png!, 100, stream);
        return stream.ToArray();
    }

    public bool IsInstalled(string packageName)
    {
        try { return context.PackageManager!.GetApplicationInfo(packageName, 0) is not null; }
        catch (PackageManager.NameNotFoundException) { return false; }
    }

    public string? GetForegroundPackage()
    {
        if (!HasUsageAccess) { timeline.Reset(); return null; }
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        // Events show when an app pauses. The UsageStats last-used time cannot do that reliably.
        var usage = (UsageStatsManager)context.GetSystemService(Context.UsageStatsService)!;
        using var events = usage.QueryEvents(timeline.QueryStart(now), now);
        if (events is null) return null;
        var recent = new List<UsageEvent>();
        using var item = new UsageEvents.Event();
        while (events.HasNextEvent)
        {
            events.GetNextEvent(item);
            UsageEventKind? kind = (int)item.EventType switch
            {
                1 => UsageEventKind.Resumed,
                2 => UsageEventKind.Paused,
                16 or 17 or 26 => UsageEventKind.Cleared, // Screen off, keyguard shown, device shutdown.
                _ => null
            };
            if (kind is { } known) recent.Add(new(item.TimeStamp, known, item.PackageName, item.ClassName));
        }
        var package = timeline.Process(now, recent);
        return IsInteractive ? package : null;
    }

    private void Open(string action, global::Android.Net.Uri? data = null)
    {
        var intent = new Intent(action);
        if (data is not null) intent.SetData(data);
        intent.AddFlags(ActivityFlags.NewTask);
        context.StartActivity(intent);
    }
    public void OpenUsageSettings()
    {
        try { Open(Settings.ActionUsageAccessSettings, global::Android.Net.Uri.Parse($"package:{context.PackageName}")); }
        catch (ActivityNotFoundException) { Open(Settings.ActionUsageAccessSettings); }
    }
    public void CancelFriendAlerts() => AndroidNotifications.CancelFriendAlerts(context);
    public void OpenBatterySettings() => Open(Settings.ActionIgnoreBatteryOptimizationSettings);
    public void OpenNotificationSettings()
    {
        var intent = new Intent(Settings.ActionAppNotificationSettings);
        intent.PutExtra(Settings.ExtraAppPackage, context.PackageName);
        intent.AddFlags(ActivityFlags.NewTask);
        context.StartActivity(intent);
    }
}
