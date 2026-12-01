using System.Net;
using SteamKit2;
using Xunit;

namespace Steamphone.Core.Tests;

public sealed class FriendAlertTests : IAsyncLifetime
{
    private const ulong Account = 76561190000000001, Friend = 76561190000000002;
    private const EClientPersonaStateFlag Reply = EClientPersonaStateFlag.PlayerName | EClientPersonaStateFlag.GameExtraInfo;
    private const EClientPersonaStateFlag Push = Reply | EClientPersonaStateFlag.Status;
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("steamphone-alerts");
    private readonly ManualClock clock = new();
    private readonly List<FriendAlertMessage> sent = [];
    private AppDatabase database = null!;
    private ulong account = Account;
    private Func<Task> duringLookup = () => Task.CompletedTask;

    public Task InitializeAsync() { database = new(Path.Combine(directory.FullName, "data.db3")); return Task.CompletedTask; }
    public async Task DisposeAsync() { await database.CloseAsync(); directory.Delete(true); }

    private sealed class Store(Func<Task> before) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
        {
            await before();
            return new(HttpStatusCode.OK)
            { Content = new StringContent("""{"570":{"success":true,"data":{"name":"Dota 2","steam_appid":570}}}""") };
        }
    }
    private FriendAlertService Service() => new(database,
        new SteamGameCatalog(new HttpClient(new Store(() => duringLookup())), database), () => account, sent.Add, clock);
    private static SteamFriend Playing(uint appId = 570, string? name = null) => new(Friend, "Friend", EPersonaState.Online, appId, name);
    private static SteamFriend Idle => Playing(0);

    [Fact]
    public void FriendsAlreadyPlayingOnConnectOrReconnectAreOnlyABaseline()
    {
        var starts = new GameStartDetector();
        Assert.False(starts.Observe(Playing(), Push));
        Assert.False(starts.Observe(Playing(), Push));
        Assert.True(starts.Observe(Playing(730), Push));
        starts.Reset();
        Assert.False(starts.Observe(Playing(440), Push));
        Assert.False(starts.Observe(Idle, Push));
        Assert.True(starts.Observe(Playing(440), Push));
    }

    [Fact]
    public void RefreshRepliesNeverCountAndCannotSetTheBaseline()
    {
        var starts = new GameStartDetector();
        Assert.False(starts.Observe(Idle, Reply));
        Assert.False(starts.Observe(Playing(), Push));
        Assert.False(starts.Observe(Playing(730), Reply));
        Assert.False(starts.Observe(Idle, Reply));
        Assert.False(starts.Observe(Playing(), Push));
    }

    [Fact]
    public void GamesLeftFromBeforeGoingOfflineAndNonSteamGamesAreHandled()
    {
        var starts = new GameStartDetector();
        starts.Observe(Playing(), Push);
        starts.Observe(Playing() with { State = EPersonaState.Offline }, Push);
        Assert.False(starts.Observe(Playing(), EClientPersonaStateFlag.Status));
        Assert.True(starts.Observe(Playing(0, "Custom game"), Push));
        Assert.False(starts.Observe(Playing(0, "Custom game"), Push));
    }

    [Fact]
    public async Task OnlyChosenFriendsOfThisAccountSendAlerts()
    {
        var service = Service();
        await service.HandleAsync(Playing());
        Assert.Empty(sent);
        await database.SetFriendAlertAsync(Account, Friend, true);
        account = Account + 7;
        await service.HandleAsync(Playing());
        account = 0;
        await service.HandleAsync(Playing());
        Assert.Empty(sent);
        account = Account;
        await service.HandleAsync(Playing());
        // Names stay off the lock screen by default.
        Assert.Equal(new FriendAlertMessage(Friend, "Friend", "Dota 2", false), Assert.Single(sent));
        await database.SetFriendAlertAsync(Account, Friend, false);
        Assert.Empty(await database.GetFriendAlertsAsync(Account));
    }

    [Fact]
    public async Task AccountsThatShareAFriendKeepSeparateChoices()
    {
        await database.SetFriendAlertAsync(Account, Friend, true);
        await database.SetFriendAlertAsync(Account + 7, Friend, true);
        await database.SetFriendAlertAsync(Account + 7, Friend, false);
        Assert.Equal([Friend], await database.GetFriendAlertsAsync(Account));
        Assert.Empty(await database.GetFriendAlertsAsync(Account + 7));
    }

    [Fact]
    public async Task CooldownLimitsAlertsAndLogoutClearsEverything()
    {
        var service = Service();
        await database.SetFriendAlertAsync(Account, Friend, true);
        await service.HandleAsync(Playing());
        clock.Advance(AlertCooldown.Interval - TimeSpan.FromSeconds(1));
        await service.HandleAsync(Playing(0, "Custom game"));
        Assert.Single(sent);
        clock.Advance(TimeSpan.FromSeconds(1));
        await service.HandleAsync(Playing(0, "Custom game"));
        Assert.Equal("Custom game", sent[^1].Game);
        await service.ClearAsync();
        Assert.Empty(await database.GetFriendAlertsAsync(Account));
        await service.HandleAsync(Playing());
        Assert.Equal(2, sent.Count);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("logout")]
    [InlineData("turned-off")]
    public async Task ChangesDuringTheTitleLookupStopTheAlert(string change)
    {
        await database.SetFriendAlertAsync(Account, Friend, true);
        duringLookup = () => change switch
        {
            "local" => database.UpdateSettingsAsync(x => x.Visibility = VisibilityMode.LocalOnly),
            "logout" => database.ClearFriendAlertsAsync(),
            _ => database.SetFriendAlertAsync(Account, Friend, false)
        };
        await Service().HandleAsync(Playing());
        Assert.Empty(sent);
    }

    [Fact]
    public async Task LocalModeNeverSendsAlerts()
    {
        await database.SetFriendAlertAsync(Account, Friend, true);
        await database.UpdateSettingsAsync(x => x.Visibility = VisibilityMode.LocalOnly);
        await Service().HandleAsync(Playing(0, "Custom game"));
        Assert.Empty(sent);
    }

    [Fact]
    public void LiveUpdatesBeforeTheFriendListAreKeptButRepliesStayIncomplete()
    {
        var early = new EarlyPersonas();
        SteamFriend Merge(SteamFriend x, EClientPersonaStateFlag fields, EPersonaState state, uint appId) =>
            x.MergePersona(fields, state, 0, DateTime.UnixEpoch, appId, null);
        early.Receive(1, x => Merge(x, Push, EPersonaState.Away, 570));
        early.Receive(1, x => Merge(x, Reply, EPersonaState.Offline, 0));
        early.Receive(2, x => Merge(x, Reply, EPersonaState.Offline, 0));
        var online = early.Take(1)!;
        Assert.Equal((EPersonaState.Away, 570u), (online.State, online.AppId));
        Assert.Null(early.Take(1));
        Assert.False(early.Take(2)!.IsOnline);
        early.Receive(3, x => x);
        early.Clear();
        Assert.Null(early.Take(3));
        for (ulong id = 0; id < EarlyPersonas.Maximum + 10; id++) early.Receive(id, x => x);
        Assert.Null(early.Take(EarlyPersonas.Maximum + 1));
    }
}
