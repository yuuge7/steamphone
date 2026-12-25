using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Steamphone.Core;
using Steamphone.Core.Localization;
using Steamphone.Services;

namespace Steamphone.ViewModels;

public enum FriendFilter { All, Playing, Online, Offline }

public partial class FriendsViewModel(SteamConnection steam, AppDatabase database, IMonitoringController monitoring,
    MonitorState monitor, AppNavigator navigator, ICredentialStore credentials, SteamImageCache images, SteamGameCatalog catalog,
    IDeviceServices device) : BaseViewModel
{
    private int dirty;
    private bool active;
    private CancellationTokenSource? viewLifetime;
    private CancellationTokenSource? detailLifetime;
    private CancellationTokenSource? imageWindow;
    private CancellationTokenSource? loadWindow;
    private bool warmingAvatars;
    private CancellationToken warmingToken;
    private readonly Dictionary<ulong, FriendRowViewModel> rows = [];
    private readonly Dictionary<uint, string> gameTitles = [];
    private readonly HashSet<uint> attemptedTitles = [];
    private CancellationToken titlesToken;
    private bool loadingTitles;
    private int firstVisible;
    private int lastVisible = 9;
    public event Action? UpdatesPending;
    public ObservableCollection<FriendRowViewModel> Friends { get; } = [];
    private readonly Dictionary<ulong, SteamFriendProfile?> profiles = [];
    [ObservableProperty] private string search = "";
    [ObservableProperty] private FriendFilter filter;
    [ObservableProperty] private string connectionMessage = "";
    [ObservableProperty] private bool isConnected;
    [ObservableProperty] private bool isLocalOnly;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CountsSummary))] private int playingCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CountsSummary))] private int onlineCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CountsSummary), nameof(FriendCountLabel))] private int friendCount;
    [ObservableProperty] private string emptyTitle = "";
    [ObservableProperty] private string emptyMessage = "";
    [ObservableProperty] private FriendRowViewModel? selectedFriend;
    [ObservableProperty] private bool profileLoading;
    [ObservableProperty] private string profileName = "";
    [ObservableProperty] private string profileLocation = "";
    [ObservableProperty] private string profileMemberSince = "";
    [ObservableProperty] private string profileMessage = "";
    [ObservableProperty] private string? gameArtwork;
    [ObservableProperty] private bool alertEnabled;
    [ObservableProperty] private bool alertReady;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAlertMessage))] private string alertMessage = "";
    private bool loadingAlert;
    private HashSet<ulong> alerts = [];
    [ObservableProperty] private bool loadExpired;
    [ObservableProperty] private string loadMessage = "";
    [ObservableProperty] private double loadFraction;
    public bool ShowConnect => !IsConnected && !IsLocalOnly;
    public bool HasFriends => Friends.Count > 0;
    public bool IsWaiting => IsConnected && !LoadExpired && (!steam.FriendsReady || steam.FriendsLoadedCount < FriendCount);
    public bool CanRetryLoad => IsConnected && !IsWaiting;
    public bool HasSelectedFriend => SelectedFriend is not null;
    public bool HasProfileName => ProfileName.Length > 0;
    public bool HasProfileLocation => ProfileLocation.Length > 0;
    public bool HasProfileMemberSince => ProfileMemberSince.Length > 0;
    public bool HasGameArtwork => GameArtwork is not null;
    public bool HasAlertMessage => AlertMessage.Length > 0;
    public string ConnectionBadge => Text[IsConnected ? "Friends_Live" : "Friends_Offline"];
    public string FriendCountLabel => Text[$"Friends_Word_{Text.PluralForm(FriendCount)}"];
    public string CountsSummary => Text.Format("Friends_Summary", PlayingCount, OnlineCount, Text.Count("Friends", FriendCount));

    public void Activate()
    {
        if (active) return;
        active = true;
        viewLifetime = new();
        steam.FriendsChanged += MarkDirty;
        steam.Changed += OnSteamChanged;
        monitor.Changed += OnMonitorChanged;
        steam.SetFriendsViewActive(true);
        MarkDirty();
    }
    public void Deactivate()
    {
        if (!active) return;
        active = false;
        steam.FriendsChanged -= MarkDirty;
        steam.Changed -= OnSteamChanged;
        monitor.Changed -= OnMonitorChanged;
        steam.SetFriendsViewActive(false);
        CloseFriend();
        imageWindow?.Cancel(); imageWindow?.Dispose(); imageWindow = null;
        loadWindow?.Cancel(); loadWindow?.Dispose(); loadWindow = null;
        viewLifetime?.Cancel();
        viewLifetime?.Dispose();
        viewLifetime = null;
        foreach (var row in rows.Values) row.Avatar = null;
        rows.Clear();
        profiles.Clear();
        attemptedTitles.Clear();
        Friends.Clear();
        IsConnected = false;
        Interlocked.Exchange(ref dirty, 0);
    }
    private void MarkDirty()
    {
        if (Interlocked.Exchange(ref dirty, 1) == 0) UpdatesPending?.Invoke();
    }
    private void OnSteamChanged(SteamState _) => MarkDirty();
    private void OnMonitorChanged(MonitorSnapshot _) => MarkDirty();
    public void FlushUpdates()
    {
        if (active && Interlocked.Exchange(ref dirty, 0) != 0) RenderRoster();
    }
    public override Task RefreshAsync() => PerformAsync(async () =>
    {
        IsLocalOnly = (await database.GetSettingsAsync()).Visibility == VisibilityMode.LocalOnly;
        if (active) RenderRoster();
    });
    partial void OnSearchChanged(string value) { firstVisible = 0; lastVisible = 9; RenderRoster(); }
    partial void OnFilterChanged(FriendFilter value) { firstVisible = 0; lastVisible = 9; RenderRoster(); }
    partial void OnIsConnectedChanged(bool value)
    {
        OnPropertyChanged(nameof(ConnectionBadge));
        if (value)
        {
            StartLoadWindow();
            _ = LoadAlertsAsync();
        }
        else
        {
            imageWindow?.Cancel();
            loadWindow?.Cancel();
        }
    }
    partial void OnSelectedFriendChanged(FriendRowViewModel? value) => OnPropertyChanged(nameof(HasSelectedFriend));
    partial void OnProfileNameChanged(string value) => OnPropertyChanged(nameof(HasProfileName));
    partial void OnProfileLocationChanged(string value) => OnPropertyChanged(nameof(HasProfileLocation));
    partial void OnProfileMemberSinceChanged(string value) => OnPropertyChanged(nameof(HasProfileMemberSince));
    partial void OnGameArtworkChanged(string? value) => OnPropertyChanged(nameof(HasGameArtwork));
    private void RenderRoster()
    {
        if (!active) return;
        IsConnected = steam.State.Phase == ConnectionPhase.Connected;
        if (monitor.Snapshot.Running) IsLocalOnly = monitor.Snapshot.Visibility == VisibilityMode.LocalOnly;
        ConnectionMessage = IsLocalOnly ? Text["Friends_LocalOnly"] : Text.Steam(steam.State);
        var roster = IsConnected ? steam.GetFriendsSnapshot().Select(x => x.WithGameTitle(gameTitles)).ToArray()
            : Array.Empty<SteamFriend>();
        PlayingCount = roster.Count(x => x.Group == FriendGroup.Playing);
        OnlineCount = roster.Count(x => x.Group == FriendGroup.Online);
        FriendCount = roster.Length;
        var loaded = steam.FriendsLoadedCount;
        LoadFraction = FriendCount == 0 ? 0 : Math.Clamp((double)loaded / FriendCount, 0, 1);
        LoadMessage = IsWaiting ? FriendCount == 0 ? Text["Friends_LoadingList"] : Text.Format("Friends_LoadingActivity", loaded, FriendCount)
            : LoadExpired && (!steam.FriendsReady || loaded < FriendCount) ? Text["Friends_Slow"]
            : IsConnected ? Text.Format("Friends_Loaded", Text.Count("Friends", FriendCount)) : ConnectionMessage;
        var ids = roster.Select(x => x.SteamId).ToHashSet();
        foreach (var id in rows.Keys.Where(x => !ids.Contains(x)).ToArray()) rows.Remove(id);
        if (SelectedFriend is { } selected && !ids.Contains(selected.Friend.SteamId)) CloseFriend();
        foreach (var friend in roster)
        {
            if (rows.TryGetValue(friend.SteamId, out var row))
            {
                var gameChanged = SelectedFriend == row &&
                    (row.Friend.AppId != friend.AppId || row.Friend.IsPlaying != friend.IsPlaying);
                row.Update(friend);
                if (gameChanged)
                {
                    GameArtwork = null;
                    if (detailLifetime is not null) _ = LoadArtworkAsync(friend, detailLifetime.Token);
                }
            }
            else rows[friend.SteamId] = new(friend);
        }
        var query = Search.Trim();
        var visible = roster.Where(x => (Filter == FriendFilter.All || x.Group == Filter switch
            {
                FriendFilter.Playing => FriendGroup.Playing, FriendFilter.Online => FriendGroup.Online, _ => FriendGroup.Offline
            }) && (query.Length == 0 ||
             Text.FriendName(x.Name).Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             Text.Activity(x).Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             x.RichActivity.Contains(query, StringComparison.CurrentCultureIgnoreCase))).Select(x => rows[x.SteamId]).ToArray();
        string? previousSection = null;
        foreach (var row in visible)
        {
            var section = Text[$"Friends_Section{row.Friend.Group}"];
            row.Section = section != previousSection ? section : "";
            row.HasAlert = alerts.Contains(row.Friend.SteamId);
            previousSection = section;
        }
        Friends.Synchronize(visible);
        var empty = IsLocalOnly ? "LocalOnly" : !IsConnected ? "NotConnected"
            : !steam.FriendsReady ? LoadExpired ? "Slow" : "Loading" : roster.Length == 0 ? "NoFriends" : "NoMatch";
        EmptyTitle = Text[$"FriendsEmpty_{empty}Title"];
        EmptyMessage = Text[$"FriendsEmpty_{empty}Text"];
        OnPropertyChanged(nameof(ShowConnect));
        OnPropertyChanged(nameof(IsWaiting));
        OnPropertyChanged(nameof(CanRetryLoad));
        OnPropertyChanged(nameof(HasFriends));
        _ = LoadVisibleAvatarsAsync(firstVisible, lastVisible);
        // Fill the rest of the roster during the same bounded visit, after visible rows are queued.
        if (imageWindow is { IsCancellationRequested: false })
            _ = WarmAvatarsAsync(imageWindow.Token);
        if (viewLifetime is not null) _ = LoadGameTitlesAsync(viewLifetime.Token);
    }

    // One attempt per game and visit. The catalog handles caching, timeouts and retry delays.
    private async Task LoadGameTitlesAsync(CancellationToken token)
    {
        if (loadingTitles && titlesToken == token) return;
        loadingTitles = true;
        titlesToken = token;
        try
        {
            while (active && !token.IsCancellationRequested)
            {
                var next = rows.Values.Select(x => x.Friend).Where(x => x.NeedsGameTitle && !gameTitles.ContainsKey(x.AppId) &&
                    !attemptedTitles.Contains(x.AppId)).Select(x => x.AppId).Distinct().Take(4).ToArray();
                if (next.Length == 0) break;
                attemptedTitles.UnionWith(next);
                await Task.WhenAll(next.Select(x => LoadGameTitleAsync(x, token)));
                if (!token.IsCancellationRequested && next.Any(gameTitles.ContainsKey)) MarkDirty();
            }
        }
        finally { if (titlesToken == token) loadingTitles = false; }
    }

    private async Task LoadGameTitleAsync(uint appId, CancellationToken token)
    {
        try
        {
            if (await catalog.GetNameAsync(appId, token) is { } title && !token.IsCancellationRequested)
                gameTitles[appId] = title;
        }
        catch (Exception) { } // Optional detail: keep showing the AppID.
    }

    private async Task WarmAvatarsAsync(CancellationToken token)
    {
        if (warmingAvatars && warmingToken == token) return;
        warmingAvatars = true;
        warmingToken = token;
        try
        {
            while (active && !token.IsCancellationRequested)
            {
                // Small waves leave room for newly visible rows and an opened friend's artwork.
                var next = rows.Values.Where(x => x.CanLoadAvatar).Take(SteamImageCache.MaximumConcurrentDownloads).ToArray();
                if (next.Length == 0) break;
                await Task.WhenAll(next.Select(x => x.LoadAvatarAsync(images, token)));
            }
        }
        finally { if (warmingToken == token) warmingAvatars = false; }
    }

    private void StartLoadWindow()
    {
        if (!active || viewLifetime is null) return;
        loadWindow?.Cancel(); loadWindow?.Dispose();
        loadWindow = CancellationTokenSource.CreateLinkedTokenSource(viewLifetime.Token);
        imageWindow?.Cancel(); imageWindow?.Dispose();
        imageWindow = CancellationTokenSource.CreateLinkedTokenSource(viewLifetime.Token);
        imageWindow.CancelAfter(FriendLoadProgress.LoadBudget);
        LoadExpired = false;
        _ = FinishLoadWindowAsync(loadWindow.Token);
    }

    private async Task FinishLoadWindowAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8), token);
            if (active && !token.IsCancellationRequested && IsWaiting) steam.RefreshFriendDetails();
            await Task.Delay(FriendLoadProgress.LoadBudget - TimeSpan.FromSeconds(8), token);
            if (!active || token.IsCancellationRequested) return;
            LoadExpired = true;
            RenderRoster();
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand] private void RetryLoad()
    {
        if (!active || !IsConnected) return;
        foreach (var row in rows.Values) row.AllowAvatarRetry();
        attemptedTitles.Clear();
        StartLoadWindow();
        steam.RefreshFriendDetails();
        RenderRoster();
    }

    public async Task LoadVisibleAvatarsAsync(int first, int last)
    {
        var moved = firstVisible != Math.Max(0, first) || lastVisible != Math.Max(Math.Max(0, first), last);
        firstVisible = Math.Max(0, first);
        lastVisible = Math.Max(firstVisible, last);
        if (!active || viewLifetime is null) return;
        if (moved && imageWindow is { IsCancellationRequested: true })
        {
            imageWindow.Dispose();
            imageWindow = CancellationTokenSource.CreateLinkedTokenSource(viewLifetime.Token);
            imageWindow.CancelAfter(FriendLoadProgress.LoadBudget);
        }
        var token = imageWindow?.Token ?? viewLifetime.Token;
        var visible = Friends.Skip(firstVisible).Take(Math.Min(30, lastVisible - firstVisible + 1)).ToArray();
        await Task.WhenAll(visible.Select(x => x.LoadAvatarAsync(images, token)));
    }

    [RelayCommand] private void SelectFilter(FriendFilter value) => Filter = value;
    [RelayCommand] private Task ConnectAsync() => PerformAsync(async () =>
    {
        if (steam.State.Phase == ConnectionPhase.NeedsLogin || await credentials.ReadAsync() is null)
        { await navigator.ShowLoginAsync(); return; }
        steam.RetryConnection(); await monitoring.StartAsync();
        if (steam.State.Phase == ConnectionPhase.NeedsLogin) await navigator.ShowLoginAsync();
        RenderRoster();
    });
    [RelayCommand] private Task GoHomeAsync() => Shell.Current.GoToAsync("//home");
    [RelayCommand] private Task OpenStoreAsync() => PerformAsync(() => Browser.Default.OpenAsync("https://store.steampowered.com/", BrowserLaunchMode.External));
    [RelayCommand] private Task OpenLibraryAsync() => PerformAsync(() => Browser.Default.OpenAsync("https://steamcommunity.com/my/games/", BrowserLaunchMode.External));
    [RelayCommand] private Task OpenProfileAsync() => PerformAsync(() => Browser.Default.OpenAsync("https://steamcommunity.com/my/", BrowserLaunchMode.External));
    [RelayCommand] private async Task OpenFriendAsync(FriendRowViewModel row)
    {
        if (!active || viewLifetime is null) return;
        CloseFriend();
        SelectedFriend = row;
        ProfileName = ProfileLocation = ProfileMemberSince = ProfileMessage = "";
        ProfileLoading = true;
        detailLifetime = CancellationTokenSource.CreateLinkedTokenSource(viewLifetime.Token);
        var token = detailLifetime.Token;
        await Task.WhenAll(LoadProfileAsync(row.Friend.SteamId, token), LoadArtworkAsync(row.Friend, token),
            row.LoadAvatarAsync(images, token), LoadAlertAsync(row.Friend.SteamId, token));
    }
    private async Task LoadAlertsAsync()
    {
        try
        {
            alerts = await database.GetFriendAlertsAsync(steam.AccountId);
            MarkDirty();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); } // The detail sheet reports its own errors.
    }
    private async Task LoadAlertAsync(ulong id, CancellationToken token)
    {
        try
        {
            var account = steam.AccountId;
            var enabled = account != 0 && (await database.GetFriendAlertsAsync(account)).Contains(id);
            if (token.IsCancellationRequested) return;
            loadingAlert = true;
            AlertEnabled = enabled;
            loadingAlert = false;
            AlertReady = account != 0;
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) AlertMessage = Text.Error(ex); }
    }
    partial void OnAlertEnabledChanged(bool value)
    {
        if (!loadingAlert && AlertReady && SelectedFriend is { } row) _ = SaveAlertAsync(row.Friend.SteamId, value);
    }
    private async Task SaveAlertAsync(ulong id, bool value)
    {
        var saved = false;
        try
        {
            AlertMessage = "";
            if (steam.AccountId is not (> 0 and var account)) { ShowSavedAlert(id, !value); return; }
            await database.SetFriendAlertAsync(account, id, value);
            saved = true;
            await LoadAlertsAsync();
            if (!value) return;
            if (OperatingSystem.IsAndroidVersionAtLeast(33)) await Permissions.RequestAsync<Permissions.PostNotifications>();
            if (!device.NotificationsAllowed && SelectedFriend?.Friend.SteamId == id) AlertMessage = Text["Alert_NotificationsOff"];
        }
        catch (Exception ex)
        {
            if (!saved) ShowSavedAlert(id, !value);
            if (SelectedFriend?.Friend.SteamId == id) AlertMessage = Text.Error(ex);
        }
    }
    // The switch must not show a choice that was not saved.
    private void ShowSavedAlert(ulong id, bool value)
    {
        if (SelectedFriend?.Friend.SteamId != id) return;
        loadingAlert = true;
        AlertEnabled = value;
        loadingAlert = false;
    }
    private async Task LoadProfileAsync(ulong id, CancellationToken token)
    {
        try
        {
            if (!profiles.TryGetValue(id, out var profile))
            {
                profile = await steam.GetFriendProfileAsync(id, token);
                if (!token.IsCancellationRequested) profiles[id] = profile;
            }
            if (token.IsCancellationRequested) return;
            ProfileName = profile?.RealName ?? "";
            ProfileLocation = profile?.Location ?? "";
            ProfileMemberSince = profile?.CreatedUtc is { } created ? Text.Format("Profile_MemberSince", created.Year) : "";
            ProfileMessage = profile is null ? Text["Profile_Unavailable"]
                : ProfileName.Length + ProfileLocation.Length + ProfileMemberSince.Length == 0
                    ? Text["Profile_NoDetails"] : "";
        }
        catch (OperationCanceledException) { }
        catch (Exception) { if (!token.IsCancellationRequested) ProfileMessage = Text["Profile_Failed"]; }
        finally { if (!token.IsCancellationRequested) ProfileLoading = false; }
    }
    private async Task LoadArtworkAsync(SteamFriend friend, CancellationToken token)
    {
        if (!friend.IsPlaying) return;
        try
        {
            var path = await images.GetGameHeaderAsync(friend.AppId, token);
            // The friend may have changed games during the download.
            if (!token.IsCancellationRequested && SelectedFriend?.Friend is { IsPlaying: true } current && current.AppId == friend.AppId)
                GameArtwork = path;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException) { }
    }
    [RelayCommand] private void CloseFriend()
    {
        detailLifetime?.Cancel();
        detailLifetime?.Dispose();
        detailLifetime = null;
        AlertReady = false;
        AlertMessage = "";
        SelectedFriend = null;
        GameArtwork = null;
        ProfileLoading = false;
    }
    [RelayCommand] private Task OpenSelectedProfileAsync()
    {
        var url = SelectedFriend?.Friend.ProfileUrl;
        return url is null ? Task.CompletedTask : PerformAsync(() => Browser.Default.OpenAsync(url, BrowserLaunchMode.External));
    }
    [RelayCommand] private Task OpenSelectedGameAsync()
    {
        var friend = SelectedFriend?.Friend;
        return friend is not { IsPlaying: true, AppId: > 0 } ? Task.CompletedTask
            : PerformAsync(() => Browser.Default.OpenAsync($"https://store.steampowered.com/app/{friend.AppId}/", BrowserLaunchMode.External));
    }
    [RelayCommand] private Task RetryProfileAsync()
    {
        if (SelectedFriend is not { } row) return Task.CompletedTask;
        profiles.Remove(row.Friend.SteamId);
        return OpenFriendAsync(row);
    }
}

public partial class FriendRowViewModel(SteamFriend friend) : ObservableObject
{
    [ObservableProperty] private SteamFriend friend = friend;
    [ObservableProperty] private string? avatar;
    [ObservableProperty] private string section = "";
    [ObservableProperty] private bool hasAlert;
    private bool loading;
    private Task? avatarLoad;
    private string? attemptedHash;
    private DateTime retryAfter;
    public bool HasAvatar => Avatar is not null;
    public bool HasSection => Section.Length > 0;
    public string Name => AppText.Current.FriendName(Friend.Name);
    public string Activity => AppText.Current.Activity(Friend);
    public string SecondaryActivity => AppText.Current.SecondaryActivity(Friend, DateTime.UtcNow);
    public string OpenDescription => AppText.Current.Format("Friends_OpenDescription", Name);
    public bool HasSecondaryActivity => SecondaryActivity.Length > 0;
    public bool HasStoreGame => Friend.IsPlaying && Friend.AppId > 0;
    public bool CanLoadAvatar => !loading && !HasAvatar && Friend.AvatarHash is not null &&
        (attemptedHash != Friend.AvatarHash || DateTime.UtcNow >= retryAfter);
    public void Update(SteamFriend value)
    {
        if (Friend == value) return;
        if (Friend.AvatarHash != value.AvatarHash) Avatar = null;
        Friend = value;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Activity));
        OnPropertyChanged(nameof(SecondaryActivity));
        OnPropertyChanged(nameof(OpenDescription));
        OnPropertyChanged(nameof(HasSecondaryActivity));
        OnPropertyChanged(nameof(HasStoreGame));
    }
    partial void OnAvatarChanged(string? value) => OnPropertyChanged(nameof(HasAvatar));
    partial void OnSectionChanged(string value) => OnPropertyChanged(nameof(HasSection));
    public void AllowAvatarRetry() { attemptedHash = null; retryAfter = default; }
    public async Task LoadAvatarAsync(SteamImageCache images, CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        if (avatarLoad is { IsCompleted: false } pending) await pending;
        if (token.IsCancellationRequested || !CanLoadAvatar) return;
        avatarLoad = DownloadAvatarAsync(images, token);
        await avatarLoad;
    }

    private async Task DownloadAvatarAsync(SteamImageCache images, CancellationToken token)
    {
        loading = true;
        var hash = Friend.AvatarHash;
        attemptedHash = hash;
        retryAfter = DateTime.UtcNow.AddSeconds(30);
        try
        {
            var path = await images.GetAvatarAsync(hash, token);
            if (!token.IsCancellationRequested && Friend.AvatarHash == hash) Avatar = path;
        }
        catch (OperationCanceledException) { attemptedHash = null; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException) { }
        finally { loading = false; }
    }
}
