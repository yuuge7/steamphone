using System.Threading.Channels;
using Steamphone.Core.Localization;
using SteamKit2;
using Xunit;

namespace Steamphone.Core.Tests;

public sealed class PrivateGameTests
{
    private sealed class Steam : ISteamPrivacy
    {
        public readonly HashSet<uint> Private = [];
        public readonly List<string> Calls = [];
        public bool Ignore, Fail;
        public Task<HashSet<uint>> GetPrivateGamesAsync(CancellationToken cancellation)
        { lock (Private) return Fail ? throw new IOException() : Task.FromResult(Private.ToHashSet()); }
        public Task SetPrivateAsync(uint appId, bool isPrivate, CancellationToken cancellation)
        {
            lock (Private)
            {
                if (Fail) throw new IOException();
                Calls.Add($"{appId}:{isPrivate}");
                if (!Ignore) _ = isPrivate ? Private.Add(appId) : Private.Remove(appId);
            }
            return Task.CompletedTask;
        }
        public string[] Log { get { lock (Private) return [.. Calls]; } }
    }

    private sealed class Store : IPrivateGameStore
    {
        public readonly HashSet<(ulong, uint)> Marks = [];
        public Task<HashSet<uint>> GetPrivateGamesAsync(ulong accountId)
        { lock (Marks) return Task.FromResult(Marks.Where(x => x.Item1 == accountId).Select(x => x.Item2).ToHashSet()); }
        public Task SetPrivateGameAsync(ulong accountId, uint appId, bool marked)
        { lock (Marks) _ = marked ? Marks.Add((accountId, appId)) : Marks.Remove((accountId, appId)); return Task.CompletedTask; }
        public int Count { get { lock (Marks) return Marks.Count; } }
    }

    // Each finite wait blocks until the test lets it pass.
    private readonly Channel<TaskCompletionSource> waits = Channel.CreateUnbounded<TaskCompletionSource>();
    private readonly Steam steam = new();
    private readonly Store store = new();
    private PrivateGameGuard Create() => new(steam, store, () => { }, async (time, token) =>
    {
        if (time == Timeout.InfiniteTimeSpan) { await Task.Delay(time, token); return; }
        var wait = new TaskCompletionSource();
        waits.Writer.TryWrite(wait);
        await wait.Task.WaitAsync(token);
    });
    private async Task PassWaitAsync() =>
        (await waits.Reader.ReadAsync(new CancellationTokenSource(5000).Token)).SetResult();
    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; !condition(); i++) { Assert.True(i < 500, "Timed out"); await Task.Delay(10); }
    }

    [Fact]
    public async Task AGameIsReadyOnlyAfterSteamConfirmsItAndIsPublicAgainAfterItEnds()
    {
        var guard = Create();
        guard.Start(1);
        guard.Request(570);
        await Until(() => guard.IsReady(570));
        Assert.Contains(570u, steam.Private);
        Assert.False(guard.IsReady(730));
        guard.Request(null);
        Assert.False(guard.IsReady(570));
        await PassWaitAsync();
        await Until(() => store.Count == 0);
        Assert.Equal(["570:True", "570:False"], steam.Log);
    }

    [Fact]
    public async Task ReopeningAGameSoonDoesNotChangeTheAccountAgain()
    {
        var guard = Create();
        guard.Start(1);
        guard.Request(570);
        await Until(() => guard.IsReady(570));
        guard.Request(null);
        await waits.Reader.ReadAsync(new CancellationTokenSource(5000).Token);
        guard.Request(570);
        await Until(() => guard.IsReady(570));
        Assert.Equal(["570:True"], steam.Log);
    }

    [Fact]
    public async Task GamesThatTheUserMadePrivateStayPrivate()
    {
        steam.Private.Add(570);
        var guard = Create();
        guard.Start(1);
        guard.Request(570);
        await Until(() => guard.IsReady(570));
        await guard.ReleaseAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(steam.Log);
        Assert.Equal(0, store.Count);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AGameThatSteamDoesNotMakePrivateIsNeverReady(bool ignore, bool fail)
    {
        (steam.Ignore, steam.Fail) = (ignore, fail);
        var guard = Create();
        guard.Start(1);
        guard.Request(570);
        await Until(() => guard.Status == PrivateGameStatus.Failed);
        Assert.False(guard.IsReady(570));
        // It tries again later.
        (steam.Ignore, steam.Fail) = (false, false);
        await PassWaitAsync();
        await Until(() => guard.IsReady(570));
    }

    [Fact]
    public async Task AGameLeftPrivateByALostConnectionIsRestoredAfterTheNextOneForThatAccountOnly()
    {
        var guard = Create();
        guard.Start(1);
        guard.Request(570);
        await Until(() => guard.IsReady(570));
        guard.Stop();
        Assert.False(guard.IsReady(570));
        Assert.Equal(1, store.Count);

        guard = Create();
        guard.Start(2);
        await guard.ReleaseAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(570u, steam.Private);

        guard.Start(1);
        await PassWaitAsync();
        await Until(() => store.Count == 0);
        Assert.Empty(steam.Private);
    }

    [Fact]
    public async Task ClosingTheConnectionRestoresAtOnceAndSwitchingGamesRestoresTheFirst()
    {
        var guard = Create();
        guard.Start(1);
        guard.Request(570);
        await Until(() => guard.IsReady(570));
        guard.Request(730);
        await Until(() => guard.IsReady(730) && store.Count == 1);
        Assert.Equal(["570:True", "730:True", "570:False"], steam.Log);
        await guard.ReleaseAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(steam.Private);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void WithoutAConnectionOrStorageNothingIsReady()
    {
        var guard = new PrivateGameGuard(steam, null, () => { });
        guard.Start(1);
        guard.Request(570);
        Assert.False(guard.IsReady(570));
        Assert.Equal(PrivateGameStatus.Failed, guard.Status);
    }

    [Fact]
    public void TheModeIsAlwaysOnlineAndAsksForAPrivateGame()
    {
        foreach (var idle in Enum.GetValues<BaseStatus>())
        {
            Assert.Equal(new(570, EPersonaState.Online, true, true), SteamPresence.Resolve(570, idle, VisibilityMode.OnlinePrivate));
            Assert.Equal(new(null, EPersonaState.Online, true), SteamPresence.Resolve(null, idle, VisibilityMode.OnlinePrivate));
        }
        // Saved as a number. Existing settings must keep their meaning.
        Assert.Equal([0, 1, 2, 3, 4], new[] { VisibilityMode.Public, VisibilityMode.Invisible, VisibilityMode.OnlineOnly,
            VisibilityMode.LocalOnly, VisibilityMode.OnlinePrivate }.Select(x => (int)x));
    }

    [Fact]
    public void TheNotificationSaysTheGameIsSentOnlyOnceItIsPrivate()
    {
        var playing = new MonitorSnapshot(true, MonitorActivity.Playing, "Dota", 570, Visibility: VisibilityMode.OnlinePrivate);
        string Show(PrivateGameStatus status) => AppText.English.MonitoringNotification(playing,
            SteamState.ForSession("account", false) with { PrivateGame = status });
        Assert.Contains("sent to Steam, hidden from friends", Show(PrivateGameStatus.Ready));
        Assert.Contains("isn't sent", Show(PrivateGameStatus.Failed));
        Assert.DoesNotContain("sent", Show(PrivateGameStatus.Preparing));
    }

    [Fact]
    public async Task MarksAreSavedPerAccount()
    {
        var directory = Directory.CreateTempSubdirectory("steamphone-private");
        var database = new AppDatabase(Path.Combine(directory.FullName, "data.db3"));
        try
        {
            await database.SetPrivateGameAsync(ulong.MaxValue, uint.MaxValue, true);
            await database.SetPrivateGameAsync(1, 570, true);
            await database.SetPrivateGameAsync(1, 570, true);
            Assert.Equal([uint.MaxValue], await database.GetPrivateGamesAsync(ulong.MaxValue));
            await database.SetPrivateGameAsync(1, 570, false);
            Assert.Empty(await database.GetPrivateGamesAsync(1));
        }
        finally { await database.CloseAsync(); directory.Delete(true); }
    }
}
