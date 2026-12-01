using SteamKit2;
using Xunit;

namespace Steamphone.Core.Tests;

public sealed class HiddenGameAndExitDelayTests
{
    private readonly ManualClock clock = new();
    private readonly AppSettings settings = new() { ExitDelaySeconds = 30 };
    private readonly Dictionary<string, AppMapping> mappings = new()
    {
        ["game"] = new() { PackageName = "game", DisplayName = "Game", SteamAppId = 570 },
        ["other"] = new() { PackageName = "other", DisplayName = "Other", SteamAppId = 730 },
        ["secret"] = new() { PackageName = "secret", DisplayName = "Secret", SteamAppId = 440, HideOnSteam = true }
    };
    private GameExitDelay Create() => new(clock);

    [Fact]
    public void HiddenGamesNeverLeaveThePhoneAndNeverWeakenAnyMode()
    {
        foreach (var mode in Enum.GetValues<VisibilityMode>())
        foreach (var idle in Enum.GetValues<BaseStatus>())
        foreach (var announce in new[] { false, true })
        {
            var hidden = SteamPresence.Resolve(new(440, idle, mode, announce, true));
            Assert.Null(hidden.AppId);
            Assert.Empty(SteamPresence.GamesPlayed(hidden.AppId).Body.games_played);
            // Friends see exactly the same as with no game open.
            Assert.Equal(SteamPresence.Resolve(null, idle, mode, announce), hidden);
            // Without hiding, the global mode alone decides.
            Assert.Equal(SteamPresence.Resolve(570, idle, mode, announce), SteamPresence.Resolve(new(570, idle, mode, announce)));
        }
    }

    [Theory]
    [InlineData(VisibilityMode.Public, false)]
    [InlineData(VisibilityMode.Invisible, true)]
    public void EveryChangeToAHiddenGameClearsThePreviousGameBeforeTheStatus(VisibilityMode mode, bool announce)
    {
        var packets = new List<string>();
        var writer = new SteamPresenceWriter(x => packets.Add($"persona:{x}"), x => packets.Add($"game:{x}"));
        var options = new AppSettings { Visibility = mode, AnnounceGameWhileInvisible = announce, DefaultStatus = BaseStatus.Away };
        void Show(AppMapping? game) => writer.Apply(SteamPresence.Resolve(PresenceRequest.For(game, options)), false);

        Show(mappings["game"]);
        Assert.Equal("game:570", packets[^1]);
        packets.Clear();
        Show(mappings["secret"]);
        Assert.Equal("game:", packets[0]);
        if (mode == VisibilityMode.Public) Assert.Equal(["game:", "persona:Away"], packets);
        Show(mappings["other"]);
        // The user hides a game while it is open.
        mappings["other"].HideOnSteam = true;
        Show(mappings["other"]);
        // A reconnect during a hidden game.
        writer.Reset();
        Show(mappings["secret"]);
        Assert.DoesNotContain("game:440", packets);
        Assert.Equal("game:", packets.Last(x => x.StartsWith("game:")));
        Assert.Single(packets, "game:730");
    }

    [Fact]
    public void OffByDefaultAndTheGameEndsImmediately()
    {
        Assert.Equal(0, new AppSettings().ExitDelaySeconds);
        var delay = Create();
        settings.ExitDelaySeconds = 0;
        Assert.Equal("game", delay.Observe(mappings["game"], true, settings, mappings).Game?.PackageName);
        Assert.Null(delay.Observe(null, true, settings, mappings).Game);
    }

    [Fact]
    public void GameStaysForTheDelayAndReturningStartsAFreshOne()
    {
        var delay = Create();
        delay.Observe(mappings["game"], true, settings, mappings);
        clock.Advance(TimeSpan.FromMinutes(20));
        var first = delay.Observe(null, true, settings, mappings);
        Assert.Equal(570, first.Game?.SteamAppId);
        Assert.Equal(TimeSpan.FromSeconds(30), first.Remaining);
        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(TimeSpan.FromSeconds(1), delay.Observe(null, true, settings, mappings).Remaining);
        Assert.Null(delay.Observe(mappings["game"], true, settings, mappings).Remaining);
        Assert.Equal(TimeSpan.FromSeconds(30), delay.Observe(null, true, settings, mappings).Remaining);
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(new(null, null), delay.Observe(null, true, settings, mappings));
        Assert.Null(delay.Observe(null, true, settings, mappings).Game);
    }

    [Fact]
    public void AnotherMappedGameReplacesItImmediatelyIncludingAHiddenOne()
    {
        var delay = Create();
        delay.Observe(mappings["game"], true, settings, mappings);
        delay.Observe(null, true, settings, mappings);
        Assert.Equal("other", delay.Observe(mappings["other"], true, settings, mappings).Game?.PackageName);
        delay.Observe(null, true, settings, mappings);
        var hidden = delay.Observe(mappings["secret"], true, settings, mappings);
        Assert.Null(SteamPresence.Resolve(PresenceRequest.For(hidden.Game, settings)).AppId);
        // The earlier game must not return after the hidden one closes.
        Assert.Null(delay.Observe(null, true, settings, mappings).Game);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("invisible")]
    [InlineData("online-only")]
    [InlineData("local")]
    [InlineData("announce-off")]
    [InlineData("less-private")]
    [InlineData("disabled")]
    [InlineData("other-app-id")]
    [InlineData("hidden")]
    [InlineData("turned-off")]
    public void LocksPrivacyAndMappingChangesEndItForGood(string change)
    {
        var delay = Create();
        if (change is "announce-off" or "less-private")
        {
            settings.Visibility = VisibilityMode.Invisible;
            settings.AnnounceGameWhileInvisible = true;
        }
        delay.Observe(mappings["game"], true, settings, mappings);
        Assert.NotNull(delay.Observe(null, true, settings, mappings).Remaining);
        var unlocked = true;
        switch (change)
        {
            case "lock": unlocked = false; break;
            case "invisible": settings.Visibility = VisibilityMode.Invisible; break;
            case "online-only": settings.Visibility = VisibilityMode.OnlineOnly; break;
            case "local": settings.Visibility = VisibilityMode.LocalOnly; break;
            case "announce-off": settings.AnnounceGameWhileInvisible = false; break;
            case "less-private": settings.Visibility = VisibilityMode.Public; break;
            case "disabled": mappings.Remove("game"); break;
            case "other-app-id": mappings["game"] = new() { PackageName = "game", SteamAppId = 10 }; break;
            case "hidden": mappings["game"] = new() { PackageName = "game", SteamAppId = 570, HideOnSteam = true }; break;
            case "turned-off": settings.ExitDelaySeconds = 0; break;
        }
        Assert.Null(delay.Observe(null, unlocked, settings, mappings).Game);
        // Undoing the change does not bring back a game that has already ended.
        settings.Visibility = VisibilityMode.Public;
        settings.ExitDelaySeconds = 30;
        mappings["game"] = new() { PackageName = "game", SteamAppId = 570 };
        Assert.Null(delay.Observe(null, true, settings, mappings).Game);
    }

    [Theory]
    [InlineData(VisibilityMode.Invisible)]
    [InlineData(VisibilityMode.OnlineOnly)]
    [InlineData(VisibilityMode.LocalOnly)]
    public void GamesThatWereNotAnnouncedAreNeverKept(VisibilityMode mode)
    {
        settings.Visibility = mode;
        var delay = Create();
        delay.Observe(mappings["game"], true, settings, mappings);
        Assert.Null(delay.Observe(null, true, settings, mappings).Game);
    }

    [Fact]
    public async Task TheDelayIsNeverAddedToLocalPlaytime()
    {
        var directory = Directory.CreateTempSubdirectory("steamphone-delay");
        var database = new AppDatabase(Path.Combine(directory.FullName, "data.db3"));
        try
        {
            var tracker = new PlaytimeTracker(database, clock, TimeSpan.MaxValue);
            var delay = Create();
            async Task<ExitDelayResult> Tick(AppMapping? front)
            {
                await tracker.ObserveAsync(front);
                return delay.Observe(front, true, settings, mappings);
            }
            await Tick(mappings["game"]);
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.NotNull((await Tick(null)).Remaining);
            for (var i = 0; i < 4; i++)
            {
                clock.Advance(TimeSpan.FromSeconds(5));
                Assert.NotNull((await Tick(null)).Game);
            }
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.Null((await Tick(null)).Game);
            await tracker.StopAsync();
            Assert.Equal(TimeSpan.FromMinutes(5).Ticks, Assert.Single(await database.GetTotalsAsync()).DurationTicks);
        }
        finally
        {
            await database.CloseAsync();
            directory.Delete(true);
        }
    }
}
