namespace Steamphone.Core;

public interface ISteamLink
{
    SteamState State { get; }
    event Action<SteamState>? Changed;
    Task<bool> ReconnectAsync(CancellationToken cancellation);
    Task DisconnectAsync();
}

/// <summary>
/// Keeps the Steam connection open while it is allowed. Failures and timeouts wait with exponential backoff.
/// Only a settings or device change interrupts an attempt or its delay and retries at once.
/// </summary>
public sealed class SteamReconnector(ISteamLink steam, Func<Task<bool>> mayConnect, Action<int?> retryScheduled,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const int FirstRetrySeconds = 2;
    public const int MaximumRetrySeconds = 120;
    private readonly Func<TimeSpan, CancellationToken, Task> delay = delay ?? Task.Delay;
    private readonly SemaphoreSlim changed = new(0, 1);
    private readonly SemaphoreSlim retryNow = new(0, 1);
    private readonly object sync = new();
    private CancellationTokenSource? attempt;

    private static void Signal(SemaphoreSlim pulse)
    {
        try { pulse.Release(); }
        catch (SemaphoreFullException) { }
    }

    /// <summary>Call after a settings, network or screen change.</summary>
    public void Refresh()
    {
        lock (sync) attempt?.Cancel();
        Signal(retryNow);
        Signal(changed);
    }

    // A failed attempt reports its own disconnect late. That must not cut the retry delay short, but the user's retry must.
    private void OnSteamChanged(SteamState state)
    {
        Signal(changed);
        if (state.Phase == ConnectionPhase.Connected || state.Status == SteamStatus.RetryRequested) Signal(retryNow);
    }

    public async Task RunAsync(CancellationToken token)
    {
        steam.Changed += OnSteamChanged;
        try
        {
            var retrySeconds = FirstRetrySeconds;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!await mayConnect())
                {
                    retryScheduled(null);
                    if (steam.State.Phase is ConnectionPhase.Connected or ConnectionPhase.Connecting or ConnectionPhase.Authenticating)
                        await steam.DisconnectAsync();
                    await changed.WaitAsync(token);
                    continue;
                }
                retryScheduled(null);
                if (steam.State.Phase == ConnectionPhase.Disconnected)
                {
                    using var connecting = CancellationTokenSource.CreateLinkedTokenSource(token);
                    lock (sync) attempt = connecting;
                    // From here, a change cancels the attempt. Earlier signals are already covered by it.
                    while (retryNow.Wait(0)) { }
                    try
                    {
                        if (await steam.ReconnectAsync(connecting.Token)) retrySeconds = FirstRetrySeconds;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception) when (connecting.IsCancellationRequested) { continue; }
                    catch (Exception)
                    {
                        retryScheduled(retrySeconds);
                        await WaitToRetryAsync(TimeSpan.FromSeconds(retrySeconds + Random.Shared.NextDouble()), token);
                        retrySeconds = Math.Min(MaximumRetrySeconds, retrySeconds * 2);
                        continue;
                    }
                    finally { lock (sync) attempt = null; }
                }
                await changed.WaitAsync(token);
            }
        }
        finally { steam.Changed -= OnSteamChanged; }
    }

    private async Task WaitToRetryAsync(TimeSpan time, CancellationToken token)
    {
        using var finished = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task[] waits = [delay(time, finished.Token), retryNow.WaitAsync(finished.Token)];
        await Task.WhenAny(waits);
        await finished.CancelAsync();
        try { await Task.WhenAll(waits); }
        catch (OperationCanceledException) { }
        token.ThrowIfCancellationRequested();
    }
}
