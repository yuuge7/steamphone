using SQLite;

namespace Steamphone.Core;

public enum PrivateGameStatus { None, Preparing, Ready, Failed }

/// <summary>A game that this app marked private on a Steam account and must make public again.</summary>
[Table("PrivateGames")]
public sealed class PrivateGame
{
    [PrimaryKey] public string Id { get; set; } = "";
    [Indexed] public long AccountId { get; set; }
    public long SteamAppId { get; set; }
    public static string CreateId(ulong accountId, uint appId) => $"{accountId}:{appId}";
}

public interface IPrivateGameStore
{
    Task<HashSet<uint>> GetPrivateGamesAsync(ulong accountId);
    Task SetPrivateGameAsync(ulong accountId, uint appId, bool marked);
}

/// <summary>The account's private games on Steam. Failures throw.</summary>
public interface ISteamPrivacy
{
    Task<HashSet<uint>> GetPrivateGamesAsync(CancellationToken cancellation);
    Task SetPrivateAsync(uint appId, bool isPrivate, CancellationToken cancellation);
}

/// <summary>
/// Makes a game private on Steam before it is announced, so friends see only the online status while hours can count.
/// The setting belongs to the whole Steam account, so it is undone when the game ends. Each mark is saved before it is
/// sent, so a crash or a lost connection cannot leave a game private forever. Games that the user made private stay so.
/// </summary>
public sealed class PrivateGameGuard(ISteamPrivacy steam, IPrivateGameStore? store, Action changed,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    // Reopening a game soon must not change the account twice. It also lets Steam process the end of the game first.
    public static readonly TimeSpan RestoreDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(60);
    private readonly Func<TimeSpan, CancellationToken, Task> delay = delay ?? Task.Delay;
    private readonly SemaphoreSlim requested = new(0, 1);
    private readonly object sync = new();
    private CancellationTokenSource? run;
    private Task running = Task.CompletedTask;
    private ulong account;
    private uint? wanted;
    private PrivateGameStatus status;

    public PrivateGameStatus Status { get { lock (sync) return status; } }

    /// <summary>True only after Steam confirmed on this connection that the game is private.</summary>
    public bool IsReady(uint appId) { lock (sync) return wanted == appId && status == PrivateGameStatus.Ready; }

    public void Start(ulong accountId)
    {
        lock (sync)
        {
            StopCore();
            if (store is null || accountId == 0) return;
            account = accountId;
            run = new();
            var token = run.Token;
            var previous = running;
            running = Task.Run(async () => { await previous; await RunAsync(token); });
        }
    }

    public void Stop() { lock (sync) StopCore(); }

    private void StopCore()
    {
        run?.Cancel();
        run = null;
        wanted = null;
        status = PrivateGameStatus.None;
    }

    /// <summary>The game that needs to be private now, or null. Call it after ending the previous game on Steam.</summary>
    public void Request(uint? appId)
    {
        lock (sync)
        {
            if (wanted == appId) return;
            wanted = appId;
            status = appId is null ? PrivateGameStatus.None : run is null ? PrivateGameStatus.Failed : PrivateGameStatus.Preparing;
            if (requested.CurrentCount == 0) requested.Release();
        }
    }

    /// <summary>Makes every marked game public again before the connection closes. What fails is retried after the next one.</summary>
    public async Task ReleaseAsync(TimeSpan limit)
    {
        Task finished;
        bool active;
        lock (sync) { active = run is not null; StopCore(); finished = running; }
        if (!active) return;
        using var timeout = new CancellationTokenSource(limit);
        try
        {
            await finished.WaitAsync(timeout.Token);
            await RestoreAsync(null, timeout.Token);
        }
        catch (Exception) { } // The saved marks remain.
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            uint? target;
            bool prepare;
            lock (sync)
            {
                requested.Wait(0); // This pass handles the newest request, so do not repeat it.
                target = wanted;
                prepare = target is not null && status != PrivateGameStatus.Ready;
            }
            var wait = Timeout.InfiniteTimeSpan;
            try
            {
                if (target is { } appId && prepare)
                {
                    await MarkAsync(appId, token);
                    Report(target, PrivateGameStatus.Ready, token);
                }
                if (target is null && (await store!.GetPrivateGamesAsync(account)).Count > 0 &&
                    await WaitAsync(RestoreDelay, token)) continue;
                await RestoreAsync(target, token);
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
            catch (Exception)
            {
                if (prepare) Report(target, PrivateGameStatus.Failed, token);
                wait = RetryDelay;
            }
            try { await WaitAsync(wait, token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void Report(uint? target, PrivateGameStatus value, CancellationToken token)
    {
        lock (sync)
        {
            // A newer request, or a game that is already confirmed, must not change.
            if (token.IsCancellationRequested || wanted != target || status is PrivateGameStatus.Ready || status == value) return;
            status = value;
        }
        changed();
    }

    /// <summary>Returns true when a new request ended the wait early.</summary>
    private async Task<bool> WaitAsync(TimeSpan time, CancellationToken token)
    {
        using var finished = CancellationTokenSource.CreateLinkedTokenSource(token);
        var request = requested.WaitAsync(finished.Token);
        var timer = delay(time, finished.Token);
        await Task.WhenAny(request, timer);
        await finished.CancelAsync();
        try { await Task.WhenAll(request, timer); }
        catch (OperationCanceledException) { }
        token.ThrowIfCancellationRequested();
        return request.IsCompletedSuccessfully;
    }

    private async Task MarkAsync(uint appId, CancellationToken token)
    {
        if ((await steam.GetPrivateGamesAsync(token)).Contains(appId)) return;
        await store!.SetPrivateGameAsync(account, appId, true);
        await steam.SetPrivateAsync(appId, true, token);
        // Steam can accept the request without applying it. Never announce the game on that basis.
        if (!(await steam.GetPrivateGamesAsync(token)).Contains(appId)) throw new InvalidOperationException("Not private");
    }

    /// <param name="handled">The game of this pass. If it ends meanwhile, the next pass restores it after the delay.</param>
    private async Task RestoreAsync(uint? handled, CancellationToken token)
    {
        var marked = await store!.GetPrivateGamesAsync(account);
        lock (sync)
        {
            // Stopping also clears the wanted game. A stopped run must not mistake that for the end of the game.
            token.ThrowIfCancellationRequested();
            marked.RemoveWhere(x => x == handled || x == wanted);
        }
        if (marked.Count == 0) return;
        var actual = await steam.GetPrivateGamesAsync(token);
        foreach (var appId in marked)
        {
            // If this game was requested again meanwhile, the loop checks it again before it is announced.
            token.ThrowIfCancellationRequested();
            if (actual.Contains(appId)) await steam.SetPrivateAsync(appId, false, token);
            await store.SetPrivateGameAsync(account, appId, false);
        }
    }
}
