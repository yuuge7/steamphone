using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Steamphone.Core;
using Steamphone.Core.Localization;
using Steamphone.Services;

namespace Steamphone.ViewModels;

public partial class DashboardViewModel : BaseViewModel
{
    private readonly AppDatabase database;
    private readonly SteamConnection steam;
    private readonly IMonitoringController monitoring;
    private readonly MonitorState monitor;
    private readonly AppNavigator navigator;
    private readonly ICredentialStore credentials;
    private readonly SteamGameCatalog catalog;
    private readonly SemaphoreSlim settingsGate = new(1, 1);
    private bool loading;
    private int pendingSaves;
    private CancellationTokenSource? titleLifetime;
    private uint titleAppId;
    private string? title;
    [ObservableProperty] private string connectionMessage = "";
    [ObservableProperty] private string accountName = "";
    [ObservableProperty] private string currentGame = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasCurrentGameDetail))] private string currentGameDetail = "";
    [ObservableProperty] private string monitorMessage = "";
    [ObservableProperty] private bool isRunning;
    [ObservableProperty] private bool needsLogin;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ConnectionLabel))] private bool isConnected;
    [ObservableProperty] private string totalTime = "";
    [ObservableProperty] private int mappingCount;
    [ObservableProperty] private string mappingCountLabel = "";
    [ObservableProperty] private Choice<BaseStatus>[] statuses = [];
    [ObservableProperty] private Choice<BaseStatus>? selectedStatus;
    [ObservableProperty] private VisibilityMode selectedVisibility;
    [ObservableProperty] private bool privacySaving;
    [ObservableProperty] private bool usageMissing;
    [ObservableProperty] private bool playingBlocked;
    [ObservableProperty] private bool playingSessionPending;
    [ObservableProperty] private bool announceGameWhileInvisible;
    public bool IsPublic => SelectedVisibility == VisibilityMode.Public;
    public bool IsPrivate => !IsPublic;
    public bool IsLocalOnly => SelectedVisibility == VisibilityMode.LocalOnly;
    public bool ShowSignIn => !IsConnected && !IsLocalOnly;
    public bool HasCurrentGameDetail => CurrentGameDetail.Length > 0;
    public string ConnectionLabel => Text[IsConnected ? "Home_Connected" : "Home_Disconnected"];
    public string ModeLabel => Text[$"Mode_{SelectedVisibility}"];
    public string PresencePreview
    {
        get
        {
            var snapshot = monitor.Snapshot;
            if (PrivacySaving || (IsRunning && snapshot.Visibility != SelectedVisibility)) return Text["Preview_Applying"];
            if (!IsRunning) return Text["Preview_Stopped"];
            if (IsLocalOnly) return Text[IsConnected ? "Preview_Disconnecting" : "Preview_LocalOnly"];
            if (!IsConnected) return Text["Preview_WaitingForSteam"];
            var status = SelectedStatus?.Label ?? Text.Status(BaseStatus.Online);
            var game = snapshot.LeavingApp ?? (snapshot.CurrentHidden ? null : snapshot.CurrentApp);
            return SelectedVisibility switch
            {
                VisibilityMode.OnlineOnly => Text["Preview_OnlineOnly"],
                VisibilityMode.Invisible when !AnnounceGameWhileInvisible || snapshot.CurrentHidden => Text["Preview_Invisible"],
                VisibilityMode.Invisible => Text[game is null ? "Preview_InvisibleNoGame"
                    : PlayingSessionPending ? "Preview_InvisibleChecking"
                    : PlayingBlocked ? "Preview_InvisibleWaiting" : "Preview_InvisibleSent"],
                _ when snapshot.CurrentHidden => Text.Format("Preview_GameHidden",
                    SelectedVisibility == VisibilityMode.OnlinePrivate ? Text.Status(BaseStatus.Online) : status),
                _ when PlayingSessionPending => Text["Preview_Checking"],
                _ when PlayingBlocked => Text["Preview_Blocked"],
                VisibilityMode.OnlinePrivate => game is null ? Text.Format("Preview_NoGame", Text.Status(BaseStatus.Online))
                    : Text[AppText.PrivateGameKey(steam.State)],
                _ => game is null ? Text.Format("Preview_NoGame", status) : Text.Format("Preview_Playing", title ?? game)
            };
        }
    }
    public string PrivacyDetail => Text[SelectedVisibility == VisibilityMode.Invisible && AnnounceGameWhileInvisible
        ? "Privacy_InvisibleAnnounced" : $"Privacy_{SelectedVisibility}"];

    public DashboardViewModel(AppDatabase database, SteamConnection steam, IMonitoringController monitoring,
        MonitorState monitor, AppNavigator navigator, ICredentialStore credentials, SteamGameCatalog catalog)
    {
        this.database = database; this.steam = steam; this.monitoring = monitoring; this.catalog = catalog;
        this.monitor = monitor; this.navigator = navigator; this.credentials = credentials;
        steam.Changed += _ => MainThread.BeginInvokeOnMainThread(() => UpdateSteam(steam.State));
        monitor.Changed += _ => MainThread.BeginInvokeOnMainThread(() => UpdateMonitor(monitor.Snapshot));
        UpdateSteam(steam.State); UpdateMonitor(monitor.Snapshot);
    }
    private void UpdateSteam(SteamState value)
    {
        UpdateConnectionMessage();
        // Reading the saved account here would race with a logout, so only RefreshAsync does that.
        AccountName = value.Username ?? Text["Home_Account"];
        NeedsLogin = value.Phase == ConnectionPhase.NeedsLogin;
        IsConnected = value.Phase == ConnectionPhase.Connected;
        PlayingBlocked = value.PlayingBlocked;
        PlayingSessionPending = value.PlayingSessionPending;
        OnPropertyChanged(nameof(ConnectionLabel));
        OnPropertyChanged(nameof(PresencePreview));
        OnPropertyChanged(nameof(ShowSignIn));
    }
    private void UpdateMonitor(MonitorSnapshot value)
    {
        IsRunning = value.Running;
        MonitorMessage = Text.Monitoring(value);
        UsageMissing = value.Running && value.Activity != MonitorActivity.Starting && !value.UsageAccess;
        UpdateConnectionMessage();
        UpdateGame(value);
        OnPropertyChanged(nameof(PresencePreview));
    }
    // The retry delay has its own line, so app tracking updates cannot replace it.
    private void UpdateConnectionMessage()
    {
        var state = steam.State;
        ConnectionMessage = monitor.Snapshot is { Running: true, RetrySeconds: { } seconds } && state.Phase == ConnectionPhase.Disconnected
            ? Text.Format("Steam_RetryIn", Text.Count("Seconds", seconds)) : Text.Steam(state);
    }

    private void UpdateGame(MonitorSnapshot value)
    {
        if (titleAppId != value.GameAppId)
        {
            titleAppId = value.GameAppId;
            title = null;
            if (titleLifetime is not null && titleAppId > 0) _ = LoadTitleAsync(titleAppId, titleLifetime.Token);
        }
        var app = value.CurrentApp ?? value.LeavingApp;
        CurrentGame = app is null ? Text["Home_NoGame"] : title ?? app;
        // Show the Android name only when it adds something to the Steam title.
        CurrentGameDetail = app is null ? "" : string.Join(" · ", new[]
        {
            title is null || string.Equals(title, app, StringComparison.CurrentCultureIgnoreCase) ? "" : Text.Format("Home_AndroidApp", app),
            value.CurrentHidden ? Text["Mapping_HiddenLabel"] : ""
        }.Where(x => x.Length > 0));
    }
    private async Task LoadTitleAsync(uint appId, CancellationToken token)
    {
        try
        {
            var name = await catalog.GetNameAsync(appId, token);
            if (token.IsCancellationRequested || name is null || titleAppId != appId) return;
            title = name;
            UpdateMonitor(monitor.Snapshot);
        }
        catch (Exception) { } // Optional detail: the Android name stays visible.
    }

    /// <summary>Title lookups run only while this page is open.</summary>
    public void Activate()
    {
        Deactivate();
        titleLifetime = new();
        if (title is null && titleAppId > 0) _ = LoadTitleAsync(titleAppId, titleLifetime.Token);
    }
    public void Deactivate() { titleLifetime?.Cancel(); titleLifetime?.Dispose(); titleLifetime = null; }

    public override Task RefreshAsync() => PerformAsync(async () =>
    {
        // A choice made while this waits is newer than the stored one, so let its save finish first.
        AppSettings settings;
        do
        {
            await settingsGate.WaitAsync();
            try { settings = await database.GetSettingsAsync(); }
            finally { settingsGate.Release(); }
        } while (pendingSaves > 0);
        loading = true;
        try
        {
            Choice<BaseStatus>[] choices = [.. Enum.GetValues<BaseStatus>().Select(x => new Choice<BaseStatus>(x, Text.Status(x)))];
            // A new list clears the picker's selection, so replace it only when the language changes.
            if (!Statuses.SequenceEqual(choices)) Statuses = choices;
            SelectedStatus = Statuses.First(x => x.Value == settings.DefaultStatus);
            SelectedVisibility = settings.Visibility;
            AnnounceGameWhileInvisible = settings.AnnounceGameWhileInvisible;
        }
        finally { loading = false; }
        MappingCount = (await database.GetMappingsAsync()).Count;
        MappingCountLabel = Text.Count("Home_Mappings", MappingCount);
        TotalTime = Text.Duration((await database.GetTotalsAsync()).Sum(x => x.DurationTicks));
        UpdateSteam(steam.State); UpdateMonitor(monitor.Snapshot);
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(PrivacyDetail));
        if (steam.State.Username is null) AccountName = (await credentials.ReadAsync())?.Username ?? Text["Home_Account"];
    });

    partial void OnSelectedStatusChanged(Choice<BaseStatus>? value)
    {
        OnPropertyChanged(nameof(PresencePreview));
        if (!loading && value is not null) _ = SaveStatusAsync(value.Value);
    }
    private async Task SaveStatusAsync(BaseStatus value)
    {
        pendingSaves++;
        await settingsGate.WaitAsync();
        try
        {
            await database.UpdateSettingsAsync(settings => settings.DefaultStatus = value);
        }
        catch (Exception ex) { ShowError(ex); }
        finally { pendingSaves--; settingsGate.Release(); }
    }
    partial void OnSelectedVisibilityChanged(VisibilityMode value)
    {
        foreach (var name in new[] { nameof(IsPublic), nameof(IsPrivate), nameof(IsLocalOnly), nameof(ShowSignIn), nameof(ModeLabel), nameof(PresencePreview), nameof(PrivacyDetail) })
            OnPropertyChanged(name);
        if (!loading) _ = SaveVisibilityAsync(value);
    }
    partial void OnPrivacySavingChanged(bool value) => OnPropertyChanged(nameof(PresencePreview));
    partial void OnAnnounceGameWhileInvisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(PresencePreview)); OnPropertyChanged(nameof(PrivacyDetail));
    }
    private async Task SaveVisibilityAsync(VisibilityMode value)
    {
        pendingSaves++;
        await settingsGate.WaitAsync();
        PrivacySaving = true;
        Error = "";
        try { await database.UpdateSettingsAsync(settings => settings.Visibility = value); }
        catch (Exception ex)
        {
            Error = Text.Format("Home_ModeNotSaved", Text.Error(ex));
            var saved = await database.GetSettingsAsync();
            loading = true;
            try { SelectedVisibility = saved.Visibility; }
            finally { loading = false; }
        }
        finally { PrivacySaving = false; pendingSaves--; settingsGate.Release(); }
    }
    [RelayCommand] private Task OpenSettingsAsync() => Shell.Current.GoToAsync("//settings");
    [RelayCommand] private Task OpenFriendsAsync() => Shell.Current.GoToAsync("//friends");
    [RelayCommand] private Task StartAsync() => PerformAsync(async () => { steam.RetryConnection(); await monitoring.StartAsync(); });
    [RelayCommand] private Task StopAsync() => PerformAsync(monitoring.StopAsync);
    [RelayCommand] private Task SignInAsync() => PerformAsync(navigator.ShowLoginAsync);
    [RelayCommand] private Task AddMappingAsync() => PerformAsync(() => navigator.OpenMappingAsync());
}
