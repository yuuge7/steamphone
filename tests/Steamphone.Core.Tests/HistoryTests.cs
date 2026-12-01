using System.Text;
using Xunit;

namespace Steamphone.Core.Tests;

public sealed class HistoryTests : IAsyncLifetime
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("steamphone-history");
    private readonly ManualClock clock = new();
    private AppDatabase database = null!;
    private string DatabasePath => Path.Combine(directory.FullName, "data.db3");
    public Task InitializeAsync() { database = new(DatabasePath); return Task.CompletedTask; }
    public async Task DisposeAsync() { await database.CloseAsync(); directory.Delete(true); }

    private static readonly TimeZoneInfo Bucharest = TimeZoneInfo.FindSystemTimeZoneById("Europe/Bucharest");
    private static PlaytimeStats Session(DateTime start, TimeSpan span, TimeSpan? active = null) => new()
    {
        PackageName = "com.example.game", DisplayName = "Game", SteamAppId = 570, StartedUtcTicks = start.Ticks,
        LastObservedUtcTicks = (start + span).Ticks, DurationTicks = (active ?? span).Ticks
    };
    private static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public void SessionsAcrossMidnightAreSplitByLocalDayAndAddUpExactly()
    {
        // 23:30–01:00 in Bucharest (UTC+2), with 1 hour of active time in 90 minutes.
        var session = Session(Utc(2026, 11, 30, 21, 30), TimeSpan.FromMinutes(90), TimeSpan.FromHours(1));
        var days = PlaytimeCalendar.Window(PeriodKind.Day, new(2026, 12, 1), 0, 7, Bucharest);
        Assert.Equal(new DateOnly(2026, 11, 25), days[0].FirstDay);
        var shares = days.Select(x => PlaytimeCalendar.Share(session, x.StartUtc, x.EndUtc)).ToArray();
        Assert.Equal(TimeSpan.FromMinutes(20).Ticks, shares[5]);
        Assert.Equal(TimeSpan.FromMinutes(40).Ticks, shares[6]);

        var odd = Session(Utc(2026, 11, 26, 20, 7), TimeSpan.FromTicks(1_234_567_890_123), TimeSpan.FromTicks(777_777_777_777));
        Assert.Equal(odd.DurationTicks, days.Sum(x => PlaytimeCalendar.Share(odd, x.StartUtc, x.EndUtc)));
    }

    [Fact]
    public void DaylightSavingDaysKeepTheirRealLength()
    {
        double Hours(DateOnly day, TimeZoneInfo zone) =>
            (PlaytimeCalendar.StartOfDayUtc(day.AddDays(1), zone) - PlaytimeCalendar.StartOfDayUtc(day, zone)).TotalHours;
        Assert.Equal(23, Hours(new(2026, 3, 29), Bucharest));
        Assert.Equal(25, Hours(new(2026, 10, 25), Bucharest));
        Assert.Equal(24, Hours(new(2026, 10, 26), Bucharest));
        // In these zones, midnight itself is skipped or repeated.
        var saoPaulo = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");
        Assert.Equal(23, Hours(new(2018, 11, 4), saoPaulo));
        Assert.Equal(25, Hours(new(2018, 2, 17), saoPaulo));
        var havana = TimeZoneInfo.FindSystemTimeZoneById("America/Havana");
        Assert.Equal(25, Hours(new(2024, 11, 3), havana));
        Assert.Equal(23, Hours(new(2024, 3, 10), havana));
    }

    [Fact]
    public void WeeksStartOnMondayAndPagesTouchWithoutOverlapping()
    {
        foreach (var today in new DateOnly[] { new(2026, 11, 30), new(2026, 12, 3), new(2026, 12, 6) })
        {
            var weeks = PlaytimeCalendar.Window(PeriodKind.Week, today, 0, 8, Bucharest);
            Assert.Equal(new DateOnly(2026, 11, 30), weeks[^1].FirstDay);
            Assert.Equal(new DateOnly(2026, 12, 6), weeks[^1].LastDay);
            Assert.All(weeks.Zip(weeks.Skip(1)), x => Assert.Equal(x.First.EndUtc, x.Second.StartUtc));
            Assert.Equal(weeks[0].StartUtc, PlaytimeCalendar.Window(PeriodKind.Week, today, 1, 8, Bucharest)[^1].EndUtc);
        }
    }

    [Fact]
    public async Task UnusualClocksAndLargeValuesDoNotBreakTheSplit()
    {
        var start = Utc(2026, 11, 30, 10);
        var reversed = Session(start, TimeSpan.FromHours(-3), TimeSpan.FromMinutes(10));
        var day = PlaytimeCalendar.Window(PeriodKind.Day, new(2026, 11, 30), 0, 1, TimeZoneInfo.Utc)[0];
        Assert.Equal(TimeSpan.FromMinutes(10).Ticks, PlaytimeCalendar.Share(reversed, day.StartUtc, day.EndUtc));
        Assert.Equal(0, PlaytimeCalendar.Share(reversed, day.EndUtc, day.EndUtc.AddDays(1)));
        var huge = new PlaytimeStats { StartedUtcTicks = 0, LastObservedUtcTicks = DateTime.MaxValue.Ticks, DurationTicks = long.MaxValue };
        Assert.True(PlaytimeCalendar.Share(huge, day.StartUtc, day.EndUtc) > 0);

        await database.SaveSessionAsync(reversed);
        Assert.Single(await database.GetSessionsAsync(day.StartUtc, day.EndUtc));
        Assert.Empty(await database.GetSessionsAsync(day.StartUtc.AddDays(-1), day.StartUtc));
        Assert.Equal(start, await database.GetFirstSessionUtcAsync());
    }

    [Fact]
    public async Task ActiveSessionCannotBeDeletedButAFinishedOneCan()
    {
        var tracker = new PlaytimeTracker(database, clock);
        var mapping = new AppMapping { PackageName = "com.example.game", DisplayName = "Game", SteamAppId = 570 };
        await tracker.ObserveAsync(mapping);
        var id = tracker.ActiveSessionId!;
        Assert.Equal(AppError.ActiveSession, (await Assert.ThrowsAsync<AppException>(() => tracker.DeleteSessionAsync(id))).Error);
        clock.Advance(TimeSpan.FromSeconds(20));
        await tracker.StopAsync();
        Assert.Null(tracker.ActiveSessionId);
        await tracker.DeleteSessionAsync(id);
        Assert.Empty(await database.GetTotalsAsync());
    }

    [Fact]
    public async Task CrashedSessionCanBeDeletedBeforeMonitoringStartsAgain()
    {
        var session = Session(Utc(2026, 11, 30, 10), TimeSpan.FromMinutes(5));
        session.IsOpen = true;
        await database.SaveSessionAsync(session);
        await new PlaytimeTracker(database, clock).DeleteSessionAsync(session.SessionId);
        Assert.Empty(await database.GetTotalsAsync());
    }

    [Fact]
    public async Task DeletedSessionsStayDeletedAfterImportingAnOlderBackup()
    {
        var kept = Session(Utc(2026, 11, 29, 10), TimeSpan.FromMinutes(5));
        var removed = Session(Utc(2026, 11, 30, 10), TimeSpan.FromMinutes(7));
        await database.SaveSessionAsync(kept);
        await database.SaveSessionAsync(removed);
        var backup = await database.ExportAsync();
        await new PlaytimeTracker(database, clock).DeleteSessionAsync(removed.SessionId);
        // The file may write the same ID with capital letters.
        backup.Sessions = backup.Sessions.Select(x => x with
        { SessionId = x.SessionId == removed.SessionId ? x.SessionId.ToUpperInvariant() : x.SessionId }).ToList();

        var summary = await database.ImportAsync(backup);
        Assert.Equal(new ImportSummary(0, 1, 1), summary);
        Assert.Equal(kept.SessionId, Assert.Single((await database.ExportAsync()).Sessions).SessionId);
        await database.CloseAsync();
        database = new(DatabasePath);
        Assert.Equal(1, (await database.ImportAsync(backup)).SkippedDeleted);
    }

    [Fact]
    public async Task HidingAGameRoundTripsAndAnImportNeverRevealsOne()
    {
        await database.SaveMappingAsync(new AppMapping
        { PackageName = "com.example.game", DisplayName = "Game", SteamAppId = 570, HideOnSteam = true });
        await database.UpdateSettingsAsync(x => { x.ExitDelaySeconds = 30; x.RemindAfterReboot = true; x.ShowAlertNamesOnLockScreen = true; });
        using var stream = new MemoryStream(BackupCodec.Encode(await database.ExportAsync()));
        var backup = await BackupCodec.DecodeAsync(stream);
        Assert.True(Assert.Single(backup.Mappings).HideOnSteam);
        Assert.Equal(30, backup.Settings.ExitDelaySeconds);
        Assert.Equal(true, backup.Settings.RemindAfterReboot);

        const string old = """{"format":"steamphone-backup","version":1,"settings":{},"mappings":[{"packageName":"com.example.game","displayName":"Game","steamAppId":730,"enabled":true}],"sessions":[]}""";
        using var oldStream = new MemoryStream(Encoding.UTF8.GetBytes(old));
        await database.ImportAsync(await BackupCodec.DecodeAsync(oldStream));
        var mapping = Assert.Single(await database.GetMappingsAsync());
        Assert.Equal(730, mapping.SteamAppId);
        Assert.True(mapping.HideOnSteam);
        var settings = await database.GetSettingsAsync();
        // The old file has none of these, so the import leaves this phone's choices alone.
        Assert.Equal((30, true, true), (settings.ExitDelaySeconds, settings.RemindAfterReboot, settings.ShowAlertNamesOnLockScreen));
    }

    [Fact]
    public void BackupsUseNewFieldsOnlyWhenNeededSoOlderVersionsCanReadThem()
    {
        var backup = new BackupFile { Mappings = [new("com.example.game", "Game", 570, true)] };
        var json = Encoding.UTF8.GetString(BackupCodec.Encode(backup));
        foreach (var field in new[] { "hideOnSteam", "exitDelaySeconds", "remindAfterReboot", "friend", "language", "deleted" })
            Assert.DoesNotContain(field, json, StringComparison.OrdinalIgnoreCase);
        // An older version rejects this whole file instead of showing the hidden game.
        backup.Mappings = [backup.Mappings[0] with { HideOnSteam = true }];
        Assert.Contains("hideOnSteam", Encoding.UTF8.GetString(BackupCodec.Encode(backup)));
        backup.Settings = backup.Settings with { ExitDelaySeconds = 3600 };
        Assert.Throws<AppException>(() => BackupCodec.Validate(backup));
    }

    [Fact]
    public async Task ExistingDatabaseGainsTheNewColumnsWithSafeDefaults()
    {
        await database.CloseAsync();
        var path = Path.Combine(directory.FullName, "legacy.db3");
        using (var legacy = new SQLite.SQLiteConnection(path))
        {
            legacy.Execute("CREATE TABLE Mappings (PackageName TEXT PRIMARY KEY, DisplayName TEXT, SteamAppId INTEGER, Enabled INTEGER)");
            legacy.Execute("INSERT INTO Mappings VALUES ('com.example.game', 'Game', 570, 1)");
            legacy.Execute("CREATE TABLE Settings (Id INTEGER PRIMARY KEY, DefaultStatus INTEGER, Theme TEXT, PollSeconds INTEGER, " +
                "Visibility INTEGER, KeepConnectionWhenLocked INTEGER, AnnounceGameWhileInvisible INTEGER)");
            legacy.Execute("INSERT INTO Settings VALUES (1, 1, 'Light', 5, 1, 1, 1)");
        }
        database = new(path);
        var mapping = Assert.Single(await database.GetMappingsAsync());
        Assert.True(mapping.Enabled);
        Assert.False(mapping.HideOnSteam);
        var settings = await database.GetSettingsAsync();
        Assert.Equal((VisibilityMode.Invisible, "Light", 0, false, false), (settings.Visibility, settings.Theme,
            settings.ExitDelaySeconds, settings.RemindAfterReboot, settings.ShowAlertNamesOnLockScreen));
    }

    [Fact]
    public void AppsThatShareASteamGameAreReported()
    {
        AppMapping[] existing =
        [
            new() { PackageName = "a", DisplayName = "First", SteamAppId = 570 },
            new() { PackageName = "b", DisplayName = "Second", SteamAppId = 570 },
            new() { PackageName = "c", DisplayName = "Third", SteamAppId = 730 }
        ];
        Assert.Equal(["Second"], MappingDraft.SharedWith("a", 570, existing));
        Assert.Equal(["First", "Second"], MappingDraft.SharedWith(null, 570, existing));
        Assert.Empty(MappingDraft.SharedWith("c", 730, existing));
    }
}
