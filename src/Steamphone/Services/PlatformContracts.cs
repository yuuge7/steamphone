using Steamphone.Core;

namespace Steamphone.Services;

public sealed record InstalledApp(string PackageName, string DisplayName, byte[] IconBytes, bool IsSystem)
{
    public ImageSource Icon => ImageSource.FromStream(() => new MemoryStream(IconBytes, false));
}

public interface IDeviceServices
{
    bool HasUsageAccess { get; }
    bool BatteryOptimized { get; }
    bool NotificationsAllowed { get; }
    bool IsScreenOn { get; }
    /// <summary>The screen is on and the phone is unlocked.</summary>
    bool IsInteractive { get; }
    bool HasInternet { get; }
    event Action? EnvironmentChanged;
    Task<IReadOnlyList<InstalledApp>> GetInstalledAppsAsync(CancellationToken cancellation);
    bool IsInstalled(string packageName);
    string? GetForegroundPackage();
    void OpenUsageSettings();
    void OpenBatterySettings();
    void OpenNotificationSettings();
    void CancelFriendAlerts();
}

public interface IMonitoringController
{
    /// <param name="askForNotifications">Only true while the app is visible. Android does not show the request otherwise.</param>
    Task StartAsync(bool askForNotifications = true);
    Task StopAsync();
}
