using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Steamphone.Core;
using Steamphone.Core.Localization;
using Steamphone.Services;

namespace Steamphone.ViewModels;

public partial class SettingsViewModel(AppDatabase database, IDeviceServices device,
    ICredentialStore credentials, IMonitoringController monitoring, SteamConnection steam, AppNavigator navigator,
    IBackupDocuments documents, MonitorState monitor, PlaytimeTracker tracker, FriendAlertService friendAlerts,
    LoginViewModel login) : BaseViewModel
{
    private const string AuthorizedDevicesUrl = "https://store.steampowered.com/account/authorizeddevices";
    [ObservableProperty] private string usageLabel = "";
    [ObservableProperty] private string batteryLabel = "";
    [ObservableProperty] private string notificationLabel = "";
    [ObservableProperty] private Choice<string>[] themes = [];
    [ObservableProperty] private Choice<string>? theme;
    [ObservableProperty] private Choice<AppLanguage>[] languages = [];
    [ObservableProperty] private Choice<AppLanguage>? language;
    [ObservableProperty] private Choice<int>[] intervals = [];
    [ObservableProperty] private Choice<int>? interval;
    [ObservableProperty] private Choice<int>[] exitDelays = [];
    [ObservableProperty] private Choice<int>? exitDelay;
    [ObservableProperty] private string savedMessage = "";
    [ObservableProperty] private string backupMessage = "";
    [ObservableProperty] private bool keepConnectionWhenLocked;
    [ObservableProperty] private bool announceGameWhileInvisible;
    [ObservableProperty] private bool remindAfterReboot;
    [ObservableProperty] private bool showAlertNamesOnLockScreen;
    private object? shownForm;
    private AppText? shownText;

    private object Form => (Theme?.Value, Language?.Value, Interval?.Value, ExitDelay?.Value, KeepConnectionWhenLocked,
        AnnounceGameWhileInvisible, RemindAfterReboot, ShowAlertNamesOnLockScreen);
    // An empty picker is not a choice. It is waiting for its list.
    private bool HasUnsavedChanges => shownForm is not null && shownText == Text && Theme is not null && Language is not null &&
        Interval is not null && ExitDelay is not null && !Form.Equals(shownForm);

    public override Task RefreshAsync() => PerformAsync(LoadAsync);
    private async Task LoadAsync()
    {
        var settings = await database.GetSettingsAsync();
        // This also runs when the user returns from Android's settings. Keep choices that are not saved yet.
        if (HasUnsavedChanges) SavedMessage = "";
        else ShowSettings(settings);
        UsageLabel = Text[device.HasUsageAccess ? "Settings_UsageGranted" : "Settings_UsageNeeded"];
        BatteryLabel = Text[device.BatteryOptimized ? "Settings_BatteryOptimized" : "Settings_BatteryFree"];
        NotificationLabel = Text[device.NotificationsAllowed ? "Settings_NotificationsAllowed" : "Settings_NotificationsNeeded"];
    }

    private void ShowSettings(AppSettings settings)
    {
        // New lists clear the pickers' selections, so build them again only when the language changes.
        Choice<string>[] themeChoices = [.. new[] { "System", "Dark", "Light" }.Select(x => new Choice<string>(x, Text[$"Theme_{x}"]))];
        if (!Themes.SequenceEqual(themeChoices))
        {
            Themes = themeChoices;
            Languages = [new(AppLanguage.System, Text["Language_System"]), new(AppLanguage.Romanian, "Română"),
                new(AppLanguage.English, "English")];
            Intervals = [.. new[] { 1, 2, 3, 5, 10 }.Select(x => new Choice<int>(x, Text.Count("Seconds", x)))];
            ExitDelays = [.. GameExitDelay.AllowedSeconds.Select(x => new Choice<int>(x,
                x == 0 ? Text["Settings_ExitDelayOff"] : Text.Duration(TimeSpan.FromSeconds(x))))];
        }
        Theme = Themes.FirstOrDefault(x => x.Value == settings.Theme) ?? Themes[0];
        Language = Languages.First(x => x.Value == LanguageService.Choice);
        Interval = Intervals.FirstOrDefault(x => x.Value == settings.PollSeconds) ?? Intervals[1];
        ExitDelay = ExitDelays.FirstOrDefault(x => x.Value == settings.ExitDelaySeconds) ?? ExitDelays[0];
        KeepConnectionWhenLocked = settings.KeepConnectionWhenLocked;
        AnnounceGameWhileInvisible = settings.AnnounceGameWhileInvisible;
        RemindAfterReboot = settings.RemindAfterReboot;
        ShowAlertNamesOnLockScreen = settings.ShowAlertNamesOnLockScreen;
        (shownForm, shownText) = (Form, Text);
    }
    private static void ApplyTheme(string? theme) => Application.Current!.UserAppTheme =
        theme switch { "Dark" => AppTheme.Dark, "Light" => AppTheme.Light, _ => AppTheme.Unspecified };

    [RelayCommand] private Task UsageAsync() => PerformAsync(() => { device.OpenUsageSettings(); return Task.CompletedTask; });
    [RelayCommand] private Task BatteryAsync() => PerformAsync(() => { device.OpenBatterySettings(); return Task.CompletedTask; });
    [RelayCommand] private Task NotificationsAsync() => PerformAsync(() => { device.OpenNotificationSettings(); return Task.CompletedTask; });
    [RelayCommand] private Task SaveAsync() => PerformAsync(async () =>
    {
        SavedMessage = "";
        if (Theme is not { } theme || Interval is not { } interval || ExitDelay is not { } exitDelay || Language is not { } language) return;
        await database.UpdateSettingsAsync(settings =>
        {
            settings.Theme = theme.Value; settings.PollSeconds = interval.Value; settings.ExitDelaySeconds = exitDelay.Value;
            settings.KeepConnectionWhenLocked = KeepConnectionWhenLocked;
            settings.AnnounceGameWhileInvisible = AnnounceGameWhileInvisible;
            settings.RemindAfterReboot = RemindAfterReboot;
            settings.ShowAlertNamesOnLockScreen = ShowAlertNamesOnLockScreen;
        });
        shownForm = Form;
        ApplyTheme(theme.Value);
        if (RemindAfterReboot && OperatingSystem.IsAndroidVersionAtLeast(33))
            await Permissions.RequestAsync<Permissions.PostNotifications>();
        var previous = Text;
        LanguageService.Choice = language.Value;
        SavedMessage = Text[RemindAfterReboot && !device.NotificationsAllowed ? "Settings_SavedNoNotifications" : "Settings_Saved"];
        if (Text != previous)
        {
            BackupMessage = "";
            // The new page cannot refresh this view model while this command is still running.
            await LoadAsync();
            await navigator.ReloadSettingsAsync();
        }
    });
    [RelayCommand] private Task ExportAsync() => PerformAsync(async () =>
    {
        BackupMessage = "";
        await tracker.FlushAsync();
        var backup = await database.ExportAsync();
        var name = await documents.SaveAsync($"steamphone-backup-{DateTime.Now:yyyyMMdd-HHmmss}.json", BackupCodec.Encode(backup));
        BackupMessage = name is null ? Text["Backup_ExportCancelled"] : Text.Format("Backup_Saved", name);
    });
    [RelayCommand] private Task ImportAsync() => PerformAsync(async () =>
    {
        BackupMessage = "";
        using var document = await documents.OpenAsync();
        if (document is null) { BackupMessage = Text["Backup_ImportCancelled"]; return; }
        var backup = await BackupCodec.DecodeAsync(document.Content);
        var confirmed = await Shell.Current.DisplayAlertAsync(Text["Backup_ImportTitle"],
            Text.Format("Backup_ImportText", Text.Count("Mappings", backup.Mappings.Count), Text.Count("Sessions", backup.Sessions.Count)),
            Text["Backup_Import"], Text["Cancel"]);
        if (!confirmed) { BackupMessage = Text["Backup_ImportCancelled"]; return; }
        var restart = monitor.Snapshot.Running;
        ImportSummary summary;
        try
        {
            await monitoring.StopAsync();
            summary = await database.ImportAsync(backup);
        }
        finally { if (restart) await monitoring.StartAsync(); }
        ShowSettings(await database.GetSettingsAsync());
        ApplyTheme(Theme?.Value);
        BackupMessage = Text.Format("Backup_Imported", Text.Count("Mappings", summary.Mappings), Text.Count("Sessions", summary.Sessions)) +
            (summary.SkippedDeleted == 0 ? "" : " " + Text.Count("Backup_Skipped", summary.SkippedDeleted));
    });
    [RelayCommand] private Task LogoutAsync() => PerformAsync(async () =>
    {
        if (!await Shell.Current.DisplayAlertAsync(Text["Logout_Title"], Text["Logout_Text"], Text["Logout_Confirm"], Text["Cancel"])) return;
        var signedIn = await credentials.ReadAsync() is not null;
        // Steam can only cancel the sign-in over an open connection. Everything after this also works offline.
        var revoked = signedIn && await steam.RevokeSessionAsync();
        // The saved sign-in may no longer work. Always delete it here, even if monitoring is slow to stop.
        Exception? stopError = null;
        try { await monitoring.StopAsync(); }
        catch (Exception ex) { stopError = ex; }
        await steam.SignOutAsync();
        await friendAlerts.ClearAsync();
        device.CancelFriendAlerts();
        login.ForgetAccount();
        if (signedIn && !revoked && await Shell.Current.DisplayAlertAsync(Text["Logout_NotRevokedTitle"],
            Text["Logout_NotRevokedText"], Text["Logout_OpenDevices"], Text["Close"]))
            await Browser.Default.OpenAsync(AuthorizedDevicesUrl, BrowserLaunchMode.External);
        await navigator.ShowLoginAsync();
        if (stopError is not null) login.ShowError(stopError);
    });
}
