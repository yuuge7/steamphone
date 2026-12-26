using SQLite;

namespace Steamphone.Core;

public sealed class AppDatabase : IPrivateGameStore
{
    static AppDatabase() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_e_sqlite3());
    private readonly SQLiteAsyncConnection connection;
    private readonly object initializeSync = new();
    private Task? initialization;
    private readonly SemaphoreSlim settingsGate = new(1, 1);
    private long configurationRevision;
    public long ConfigurationRevision => Interlocked.Read(ref configurationRevision);
    public event Action? ConfigurationChanged;
    private void NotifyConfigurationChanged()
    {
        Interlocked.Increment(ref configurationRevision);
        ConfigurationChanged?.Invoke();
    }

    public AppDatabase(string path)
    {
        connection = new SQLiteAsyncConnection(path, SQLiteOpenFlags.ReadWrite |
            SQLiteOpenFlags.Create | SQLiteOpenFlags.FullMutex);
    }

    // A failure such as full storage can pass, so the next call tries again instead of failing until the app restarts.
    private Task EnsureInitializedAsync()
    {
        lock (initializeSync)
        {
            if (initialization is null or { IsFaulted: true } or { IsCanceled: true }) initialization = InitializeAsync();
            return initialization;
        }
    }

    private async Task InitializeAsync()
    {
        await connection.EnableWriteAheadLoggingAsync();
        await connection.CreateTableAsync<AppMapping>();
        await connection.CreateTableAsync<PlaytimeStats>();
        await connection.CreateTableAsync<AppSettings>();
        await connection.CreateTableAsync<SteamGameTitle>();
        await connection.CreateTableAsync<DeletedSession>();
        await connection.CreateTableAsync<FriendAlert>();
        await connection.CreateTableAsync<PrivateGame>();
        await connection.ExecuteAsync("PRAGMA user_version = 1");
    }

    public async Task<List<AppMapping>> GetMappingsAsync()
    {
        await EnsureInitializedAsync();
        return await connection.Table<AppMapping>().OrderBy(x => x.DisplayName).ToListAsync();
    }

    public async Task<List<SteamGameTitle>> GetSteamGameTitlesAsync()
    {
        await EnsureInitializedAsync();
        return await connection.Table<SteamGameTitle>().ToListAsync();
    }
    public async Task<SteamGameTitle?> GetSteamGameTitleAsync(uint appId)
    {
        await EnsureInitializedAsync();
        return await connection.FindAsync<SteamGameTitle>(appId);
    }
    public async Task SaveSteamGameTitleAsync(SteamGameTitle title)
    {
        await EnsureInitializedAsync();
        await connection.InsertOrReplaceAsync(title);
    }

    public async Task SaveMappingAsync(AppMapping mapping)
    {
        if (string.IsNullOrWhiteSpace(mapping.PackageName) || string.IsNullOrWhiteSpace(mapping.DisplayName))
            throw new AppException(AppError.SelectApp);
        if (mapping.SteamAppId is <= 0 or > uint.MaxValue)
            throw new AppException(AppError.InvalidAppId);
        await EnsureInitializedAsync();
        await connection.InsertOrReplaceAsync(mapping);
        NotifyConfigurationChanged();
    }

    public async Task DeleteMappingAsync(string packageName)
    {
        await EnsureInitializedAsync();
        await connection.DeleteAsync<AppMapping>(packageName);
        NotifyConfigurationChanged();
    }

    public async Task<AppSettings> GetSettingsAsync()
    {
        await EnsureInitializedAsync();
        return await connection.FindAsync<AppSettings>(1) ?? new AppSettings();
    }

    public async Task SaveSettingsAsync(AppSettings settings)
    {
        await settingsGate.WaitAsync();
        try { await SaveSettingsCoreAsync(settings); }
        finally { settingsGate.Release(); }
        NotifyConfigurationChanged();
    }

    public async Task UpdateSettingsAsync(Action<AppSettings> update)
    {
        await settingsGate.WaitAsync();
        try
        {
            var settings = await GetSettingsAsync();
            update(settings);
            await SaveSettingsCoreAsync(settings);
        }
        finally { settingsGate.Release(); }
        NotifyConfigurationChanged();
    }

    private async Task SaveSettingsCoreAsync(AppSettings settings)
    {
        if (!Enum.IsDefined(settings.Visibility) || !Enum.IsDefined(settings.DefaultStatus))
            throw new AppException(AppError.InvalidSettings);
        await EnsureInitializedAsync();
        settings.Id = 1;
        settings.PollSeconds = Math.Clamp(settings.PollSeconds, 1, 10);
        if (!GameExitDelay.AllowedSeconds.Contains(settings.ExitDelaySeconds)) settings.ExitDelaySeconds = 0;
        await connection.InsertOrReplaceAsync(settings);
    }

    public async Task SaveSessionAsync(PlaytimeStats session)
    {
        await EnsureInitializedAsync();
        await connection.InsertOrReplaceAsync(session);
    }

    /// <summary>Sessions that touch a UTC range, newest first. Reversed clocks count at their start.</summary>
    public async Task<List<PlaytimeStats>> GetSessionsAsync(DateTime startUtc, DateTime endUtc)
    {
        await EnsureInitializedAsync();
        return await connection.QueryAsync<PlaytimeStats>("SELECT * FROM PlaytimeStats WHERE StartedUtcTicks < ? AND " +
            "MAX(StartedUtcTicks, LastObservedUtcTicks) >= ? ORDER BY StartedUtcTicks DESC", endUtc.Ticks, startUtc.Ticks);
    }

    public async Task<DateTime?> GetFirstSessionUtcAsync()
    {
        await EnsureInitializedAsync();
        var first = await connection.Table<PlaytimeStats>().OrderBy(x => x.StartedUtcTicks).FirstOrDefaultAsync();
        return first is null ? null : new DateTime(first.StartedUtcTicks, DateTimeKind.Utc);
    }

    /// <summary>Use PlaytimeTracker.DeleteSessionAsync instead, so the active session cannot be deleted.</summary>
    internal async Task DeleteSessionAsync(string sessionId)
    {
        await EnsureInitializedAsync();
        await connection.RunInTransactionAsync(db =>
        {
            db.Delete<PlaytimeStats>(sessionId);
            db.InsertOrReplace(new DeletedSession { SessionId = sessionId, DeletedUtcTicks = DateTime.UtcNow.Ticks });
        });
    }

    public async Task<HashSet<ulong>> GetFriendAlertsAsync(ulong accountId)
    {
        await EnsureInitializedAsync();
        var account = (long)accountId;
        return (await connection.Table<FriendAlert>().Where(x => x.AccountId == account).ToListAsync())
            .Select(x => (ulong)x.FriendId).ToHashSet();
    }
    public async Task SetFriendAlertAsync(ulong accountId, ulong friendId, bool enabled)
    {
        await EnsureInitializedAsync();
        var id = FriendAlert.CreateId(accountId, friendId);
        if (enabled) await connection.InsertOrReplaceAsync(new FriendAlert
        { Id = id, AccountId = (long)accountId, FriendId = (long)friendId });
        else await connection.DeleteAsync<FriendAlert>(id);
    }
    public async Task ClearFriendAlertsAsync()
    {
        await EnsureInitializedAsync();
        await connection.DeleteAllAsync<FriendAlert>();
    }

    public async Task<HashSet<uint>> GetPrivateGamesAsync(ulong accountId)
    {
        await EnsureInitializedAsync();
        var account = (long)accountId;
        return (await connection.Table<PrivateGame>().Where(x => x.AccountId == account).ToListAsync())
            .Select(x => (uint)x.SteamAppId).ToHashSet();
    }
    public async Task SetPrivateGameAsync(ulong accountId, uint appId, bool marked)
    {
        await EnsureInitializedAsync();
        var id = PrivateGame.CreateId(accountId, appId);
        if (marked) await connection.InsertOrReplaceAsync(new PrivateGame { Id = id, AccountId = (long)accountId, SteamAppId = appId });
        else await connection.DeleteAsync<PrivateGame>(id);
    }

    // On process death, keep only time already checkpointed. Never count the downtime.
    public async Task RecoverSessionsAsync()
    {
        await EnsureInitializedAsync();
        await connection.ExecuteAsync("UPDATE PlaytimeStats SET IsOpen = 0 WHERE IsOpen = 1");
    }

    public async Task<List<GameTotal>> GetTotalsAsync()
    {
        await EnsureInitializedAsync();
        var sums = await connection.QueryAsync<TotalRow>(
            "SELECT PackageName, SteamAppId, MAX(DisplayName) AS DisplayName, " +
            "SUM(DurationTicks) AS DurationTicks FROM PlaytimeStats GROUP BY PackageName, SteamAppId");
        var totals = sums.Select(x => new GameTotal(x.PackageName, x.DisplayName, x.SteamAppId, x.DurationTicks))
            .ToDictionary(x => (x.PackageName, x.SteamAppId));
        foreach (var mapping in await GetMappingsAsync())
        {
            var key = (mapping.PackageName, mapping.SteamAppId);
            totals[key] = totals.TryGetValue(key, out var existing)
                ? existing with { DisplayName = mapping.DisplayName }
                : new GameTotal(mapping.PackageName, mapping.DisplayName, mapping.SteamAppId, 0);
        }
        return totals.Values.OrderByDescending(x => x.DurationTicks).ThenBy(x => x.DisplayName).ToList();
    }

    public async Task CloseAsync() { await EnsureInitializedAsync(); await connection.CloseAsync(); }

    public async Task<BackupFile> ExportAsync()
    {
        await EnsureInitializedAsync();
        var backup = new BackupFile();
        await connection.RunInTransactionAsync(db =>
        {
            var settings = db.Find<AppSettings>(1) ?? new AppSettings();
            backup.Settings = new(settings.DefaultStatus, settings.Theme, settings.PollSeconds,
                settings.Visibility, settings.KeepConnectionWhenLocked, settings.AnnounceGameWhileInvisible,
                settings.ExitDelaySeconds == 0 ? null : settings.ExitDelaySeconds, settings.RemindAfterReboot ? true : null);
            backup.Mappings = db.Table<AppMapping>().ToList()
                .Select(x => new BackupMapping(x.PackageName, x.DisplayName, x.SteamAppId, x.Enabled, x.HideOnSteam)).ToList();
            backup.Sessions = db.Table<PlaytimeStats>().ToList().Select(x => new BackupSession(x.SessionId,
                x.PackageName, x.DisplayName, x.SteamAppId, x.StartedUtcTicks, x.LastObservedUtcTicks, x.DurationTicks)).ToList();
        });
        return backup;
    }

    /// <summary>
    /// All-or-nothing merge. Session IDs make repeat imports idempotent. Sessions deleted on this phone stay deleted,
    /// and an import can hide a game from Steam but never reveal a hidden one.
    /// </summary>
    public async Task<ImportSummary> ImportAsync(BackupFile backup)
    {
        BackupCodec.Validate(backup);
        // A settings change that has already read the old values must not overwrite the imported ones.
        await settingsGate.WaitAsync();
        int skipped;
        try { skipped = await ImportCoreAsync(backup); }
        finally { settingsGate.Release(); }
        NotifyConfigurationChanged();
        return new ImportSummary(backup.Mappings.Count, backup.Sessions.Count - skipped, skipped);
    }

    private async Task<int> ImportCoreAsync(BackupFile backup)
    {
        await EnsureInitializedAsync();
        var skipped = 0;
        await connection.RunInTransactionAsync(db =>
        {
            skipped = 0;
            foreach (var mapping in backup.Mappings)
                db.InsertOrReplace(new AppMapping { PackageName = mapping.PackageName, DisplayName = mapping.DisplayName,
                    SteamAppId = mapping.SteamAppId, Enabled = mapping.Enabled,
                    HideOnSteam = mapping.HideOnSteam || db.Find<AppMapping>(mapping.PackageName)?.HideOnSteam == true });
            var deleted = db.Table<DeletedSession>().ToList().Select(x => x.SessionId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in backup.Sessions)
            {
                // This app writes lowercase IDs. SQLite would treat another casing as a different session.
                var session = item with { SessionId = item.SessionId.ToLowerInvariant() };
                if (deleted.Contains(session.SessionId)) { skipped++; continue; }
                var existing = db.Find<PlaytimeStats>(session.SessionId);
                if (existing is not null && (existing.PackageName != session.PackageName || existing.SteamAppId != session.SteamAppId ||
                    existing.StartedUtcTicks != session.StartedUtcTicks))
                    throw new AppException(AppError.SessionConflict);
                if (existing is not null && existing.DurationTicks >= session.DurationTicks) continue;
                db.InsertOrReplace(new PlaytimeStats { SessionId = session.SessionId, PackageName = session.PackageName,
                    DisplayName = session.DisplayName, SteamAppId = session.SteamAppId, StartedUtcTicks = session.StartedUtcTicks,
                    LastObservedUtcTicks = session.LastObservedUtcTicks, DurationTicks = session.DurationTicks, IsOpen = false });
            }
            // Check merged totals as well, before committing the transaction.
            try { _ = db.Table<PlaytimeStats>().ToList().Aggregate(0L, (sum, x) => checked(sum + x.DurationTicks)); }
            catch (OverflowException ex) { throw new AppException(AppError.TotalTooLarge, ex); }
            // Preferences that are missing from the file keep their value on this phone.
            var settings = db.Find<AppSettings>(1) ?? new AppSettings();
            settings.DefaultStatus = backup.Settings.DefaultStatus;
            settings.Theme = backup.Settings.Theme;
            settings.PollSeconds = backup.Settings.PollSeconds;
            settings.Visibility = backup.Settings.Visibility;
            settings.KeepConnectionWhenLocked = backup.Settings.KeepConnectionWhenLocked;
            settings.AnnounceGameWhileInvisible = backup.Settings.AnnounceGameWhileInvisible;
            settings.ExitDelaySeconds = backup.Settings.ExitDelaySeconds ?? settings.ExitDelaySeconds;
            settings.RemindAfterReboot = backup.Settings.RemindAfterReboot ?? settings.RemindAfterReboot;
            db.InsertOrReplace(settings);
        });
        return skipped;
    }

    public sealed class TotalRow
    {
        public string PackageName { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public long SteamAppId { get; set; }
        public long DurationTicks { get; set; }
    }
}
