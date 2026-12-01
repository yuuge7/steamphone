using System.Collections.Concurrent;
using Xunit;

namespace Steamphone.Core.Tests;

public sealed class ReconnectTests
{
    private sealed class FakeSteam : ISteamLink
    {
        public SteamState State { get; private set; } = new(ConnectionPhase.Disconnected, SteamStatus.Disconnected);
        public event Action<SteamState>? Changed;
        public Func<int, CancellationToken, Task<bool>> Attempt = (_, _) => Task.FromResult(true);
        public int Attempts, Disconnects;
        public SemaphoreSlim Attempted { get; } = new(0);
        public void Publish(SteamState state) { State = state; Changed?.Invoke(state); }
        public async Task<bool> ReconnectAsync(CancellationToken cancellation)
        {
            var number = Interlocked.Increment(ref Attempts);
            Attempted.Release();
            return await Attempt(number, cancellation);
        }
        public Task DisconnectAsync()
        {
            Disconnects++;
            Publish(new(ConnectionPhase.Disconnected, SteamStatus.Disconnected));
            return Task.CompletedTask;
        }
    }

    private sealed class Delays
    {
        private readonly BlockingCollection<(TimeSpan Time, TaskCompletionSource Done)> waits = [];
        public Task Wait(TimeSpan time, CancellationToken token)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => done.TrySetCanceled(token));
            waits.Add((time, done));
            return done.Task;
        }
        public (TimeSpan Time, TaskCompletionSource Done) Next() =>
            waits.TryTake(out var wait, 5000) ? wait : throw new TimeoutException("No retry delay was started.");
        public bool IsEmpty => waits.Count == 0;
    }

    private static async Task RunAsync(FakeSteam steam, Func<SteamReconnector, Delays, ConcurrentQueue<int?>, Task> test,
        Func<Task<bool>>? mayConnect = null)
    {
        var delays = new Delays();
        var scheduled = new ConcurrentQueue<int?>();
        var reconnector = new SteamReconnector(steam, mayConnect ?? (() => Task.FromResult(true)), scheduled.Enqueue, delays.Wait);
        using var stop = new CancellationTokenSource();
        var loop = Task.Run(() => reconnector.RunAsync(stop.Token));
        try { await test(reconnector, delays, scheduled); }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public Task TimeoutsWaitWithBackoffInsteadOfRetryingAtOnce()
    {
        // Both kinds of timeout: the connection's own limit and an unanswered request.
        var steam = new FakeSteam
        { Attempt = (n, _) => n % 2 == 1 ? throw new OperationCanceledException() : throw new TimeoutException() };
        return RunAsync(steam, async (_, delays, scheduled) =>
        {
            foreach (var expected in new[] { 2, 4, 8, 16, 32, 64, 120, 120 })
            {
                var (time, done) = delays.Next();
                Assert.InRange(time.TotalSeconds, expected, expected + 1);
                Assert.Equal(expected, scheduled.Last());
                var attempts = steam.Attempts;
                await Task.Delay(30);
                Assert.Equal(attempts, steam.Attempts);
                done.SetResult();
            }
        });
    }

    [Fact]
    public Task SettingsAndNetworkChangesInterruptTheDelay()
    {
        var steam = new FakeSteam { Attempt = (_, _) => throw new TimeoutException() };
        return RunAsync(steam, async (reconnector, delays, _) =>
        {
            for (var i = 1; i <= 3; i++)
            {
                delays.Next();
                Assert.Equal(i, steam.Attempts);
                reconnector.Refresh();
                Assert.True(await WaitForAttemptAsync(steam, i + 1));
            }
        });
    }

    [Fact]
    public Task SettingsAndNetworkChangesCancelTheAttemptAndRetryWithoutADelay()
    {
        var steam = new FakeSteam
        {
            Attempt = async (n, token) =>
            {
                if (n == 1) await Task.Delay(Timeout.Infinite, token);
                return true;
            }
        };
        return RunAsync(steam, async (reconnector, delays, scheduled) =>
        {
            Assert.True(await WaitForAttemptAsync(steam, 1));
            reconnector.Refresh();
            Assert.True(await WaitForAttemptAsync(steam, 2));
            Assert.True(delays.IsEmpty);
            Assert.DoesNotContain(scheduled, x => x is not null);
        });
    }

    [Fact]
    public Task LateDisconnectFromTheFailedAttemptDoesNotShortenTheDelay()
    {
        var steam = new FakeSteam { Attempt = (_, _) => throw new AppException(AppError.ConnectionClosed) };
        return RunAsync(steam, async (_, delays, _) =>
        {
            delays.Next();
            steam.Publish(new(ConnectionPhase.Disconnected, SteamStatus.ConnectionLost));
            await Task.Delay(100);
            Assert.Equal(1, steam.Attempts);
        });
    }

    [Fact]
    public Task ExplicitRetryByTheUserEndsTheDelay()
    {
        var steam = new FakeSteam { Attempt = (_, _) => throw new TimeoutException() };
        return RunAsync(steam, async (_, delays, _) =>
        {
            delays.Next();
            steam.Publish(new(ConnectionPhase.NeedsLogin, SteamStatus.SignInFailed));
            steam.Publish(new(ConnectionPhase.Disconnected, SteamStatus.RetryRequested));
            Assert.True(await WaitForAttemptAsync(steam, 2));
        });
    }

    [Fact]
    public async Task LocalModeOrNoInternetDisconnectsAndNeverConnects()
    {
        var steam = new FakeSteam();
        steam.Publish(new(ConnectionPhase.Connected, SteamStatus.Connected));
        await RunAsync(steam, async (reconnector, _, _) =>
        {
            for (var i = 0; i < 100 && steam.Disconnects == 0; i++) await Task.Delay(20);
            reconnector.Refresh();
            await Task.Delay(50);
            Assert.Equal(1, steam.Disconnects);
            Assert.Equal(0, steam.Attempts);
        }, () => Task.FromResult(false));
    }

    [Fact]
    public async Task NeedingALoginStopsAttemptsUntilTheUserContinues()
    {
        var steam = new FakeSteam();
        steam.Publish(new(ConnectionPhase.NeedsLogin, SteamStatus.SignInFailed));
        await RunAsync(steam, async (reconnector, _, _) =>
        {
            reconnector.Refresh();
            await Task.Delay(50);
            Assert.Equal(0, steam.Attempts);
            steam.Publish(new(ConnectionPhase.Disconnected, SteamStatus.RetryRequested));
            Assert.True(await WaitForAttemptAsync(steam, 1));
        });
    }

    private static async Task<bool> WaitForAttemptAsync(FakeSteam steam, int count)
    {
        for (var i = 0; i < 250 && steam.Attempts < count; i++) await Task.Delay(20);
        return steam.Attempts >= count;
    }
}
