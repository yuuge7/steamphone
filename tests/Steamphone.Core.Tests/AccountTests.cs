using System.Net.Sockets;
using System.Reflection;
using SteamKit2;
using SteamKit2.Authentication;
using Xunit;

namespace Steamphone.Core.Tests;

public sealed class AccountTests
{
    private sealed class Credentials : ICredentialStore
    {
        public SavedAccount? Saved;
        public Task<SavedAccount?> ReadAsync() => Task.FromResult(Saved);
        public Task WriteAsync(SavedAccount account) { Saved = account; return Task.CompletedTask; }
        public Task ClearAsync() { Saved = null; return Task.CompletedTask; }
    }

    [Fact]
    public async Task SignOutForgetsTheAccountOfflineButAnOrdinaryDisconnectKeepsItsName()
    {
        var credentials = new Credentials { Saved = new("account", "token", null) };
        await using var steam = new SteamConnection(credentials, new SteamGuardBroker(), "test");
        steam.Publish(new(ConnectionPhase.Disconnected, SteamStatus.ConnectionLost, "account"));
        await steam.DisconnectAsync();
        Assert.Equal("account", steam.State.Username);
        Assert.NotNull(credentials.Saved);

        // Offline, Steam cannot cancel the sign-in. Signing out on the phone still has to work.
        Assert.False(await steam.RevokeSessionAsync());
        await steam.SignOutAsync();
        Assert.Null(steam.State.Username);
        Assert.Equal(ConnectionPhase.Disconnected, steam.State.Phase);
        Assert.Null(credentials.Saved);
    }

    [Fact]
    public async Task ASignInThatEndsAfterTheConnectionClosedIsNotShownAsConnected()
    {
        await using var steam = new SteamConnection(new Credentials(), new SteamGuardBroker(), "test");
        steam.Publish(new(ConnectionPhase.Disconnected, SteamStatus.ConnectionLost, "account"));
        var error = Assert.Throws<AppException>(() => steam.CompleteLogOn("account"));
        Assert.Equal(AppError.ConnectionClosed, error.Error);
        Assert.Equal(ConnectionPhase.Disconnected, steam.State.Phase);
    }

    [Fact]
    public void ConnectsToWebSocketServersWithAHandlerThatSupportsThem()
    {
        // Steam can list no TCP servers at all. On Android only the managed handler can open a WebSocket.
        var configuration = SteamConnection.CreateConfiguration("test");
        Assert.True(configuration.ProtocolTypes.HasFlag(ProtocolTypes.WebSocket));
        using var http = configuration.HttpClientFactory(HttpClientPurpose.CMWebSocket);
        var handler = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(http);
        Assert.IsType<SocketsHttpHandler>(handler);
    }

    [Fact]
    public void EachInstallationKeepsItsOwnLoginId()
    {
        Assert.Equal(SteamConnection.CreateLoginId("phone"), SteamConnection.CreateLoginId("phone"));
        Assert.NotEqual(SteamConnection.CreateLoginId("phone"), SteamConnection.CreateLoginId("tablet"));
    }

    [Fact]
    public async Task WaitingReconnectKeepsTheFailedLoginStatus()
    {
        await using var steam = new SteamConnection(new Credentials(), new SteamGuardBroker(), "test");
        steam.Publish(new(ConnectionPhase.NeedsLogin, SteamStatus.SignInFailed));
        Assert.False(await steam.ReconnectAsync(CancellationToken.None));
        Assert.Equal(SteamStatus.SignInFailed, steam.State.Status);
        steam.RetryConnection();
        Assert.False(await steam.ReconnectAsync(CancellationToken.None));
        Assert.Equal(SteamStatus.SignInNeeded, steam.State.Status);
    }

    [Fact]
    public async Task LocalModeNeverConnectsForLoginOrLibrary()
    {
        await using var steam = new SteamConnection(new Credentials(), new SteamGuardBroker(), "test",
            () => Task.FromResult(new AppSettings { Visibility = VisibilityMode.LocalOnly }));
        var login = await Assert.ThrowsAsync<AppException>(() => steam.LoginAsync("account", "password", CancellationToken.None));
        Assert.Equal(AppError.LocalOnly, login.Error);
        var library = await Assert.ThrowsAsync<AppException>(() => steam.GetOwnedGamesAsync(CancellationToken.None));
        Assert.Equal(AppError.LibraryUnavailable, library.Error);
    }

    [Fact]
    public async Task CancelledLoginIsNotReportedAsAFailure()
    {
        // Cancels before any connection to Steam starts.
        using var cancelled = new CancellationTokenSource();
        await using var steam = new SteamConnection(new Credentials(), new SteamGuardBroker(), "test", async () =>
        {
            await cancelled.CancelAsync();
            throw new OperationCanceledException(cancelled.Token);
        });
        var error = await Assert.ThrowsAsync<LoginException>(() => steam.LoginAsync("account", "password", cancelled.Token));
        Assert.Equal(LoginFailure.Cancelled, error.Failure);
        Assert.Equal(SteamStatus.SignInNeeded, steam.State.Status);
    }

    [Theory]
    [InlineData(EResult.InvalidPassword, LoginFailure.WrongPassword)]
    [InlineData(EResult.RateLimitExceeded, LoginFailure.RateLimited)]
    [InlineData(EResult.AccountLoginDeniedThrottle, LoginFailure.RateLimited)]
    [InlineData(EResult.TwoFactorCodeMismatch, LoginFailure.GuardCodeRejected)]
    [InlineData(EResult.InvalidLoginAuthCode, LoginFailure.GuardCodeRejected)]
    [InlineData(EResult.Expired, LoginFailure.GuardExpired)]
    [InlineData(EResult.FileNotFound, LoginFailure.GuardExpired)]
    [InlineData(EResult.Timeout, LoginFailure.TimedOut)]
    [InlineData(EResult.ServiceUnavailable, LoginFailure.SteamUnreachable)]
    [InlineData(EResult.AccountDisabled, LoginFailure.AccountRestricted)]
    [InlineData(EResult.AccessDenied, LoginFailure.Refused)]
    [InlineData(EResult.Fail, LoginFailure.Unknown)]
    public void SteamResultsBecomeClearReasons(EResult result, LoginFailure expected)
    {
        Assert.Equal(expected, LoginException.Classify(new AuthenticationException("raw English text", result), false));
        Assert.Equal(expected, LoginException.Classify(new SteamLogonException(result), false));
    }

    [Fact]
    public void CancellationTimeoutsAndNetworkErrorsAreToldApart()
    {
        Assert.Equal(LoginFailure.Cancelled, LoginException.Classify(new OperationCanceledException(), true));
        Assert.Equal(LoginFailure.TimedOut, LoginException.Classify(new OperationCanceledException(), false));
        Assert.Equal(LoginFailure.TimedOut, LoginException.Classify(new TimeoutException(), false));
        foreach (var error in new Exception[] { new AppException(AppError.ConnectionClosed), new HttpRequestException(),
            new SocketException(), new IOException() })
            Assert.Equal(LoginFailure.SteamUnreachable, LoginException.Classify(error, false));
        Assert.Equal(LoginFailure.NoInternet, LoginException.Classify(new LoginException(LoginFailure.NoInternet), false));
        Assert.Equal(LoginFailure.Unknown, LoginException.Classify(new InvalidOperationException(), false));
    }

    [Fact]
    public void QuickStopAndStartRunsAgainAndOldCleanupCannotEndIt()
    {
        var runs = new ServiceRuns();
        Assert.True(runs.Start(1));
        Assert.False(runs.Start(2));
        Assert.True(runs.Stop(3));
        Assert.False(runs.Start(4)); // Cleanup is still running, so this start waits.
        Assert.Null(runs.Finished());
        // The second run ends by itself. Only its newest start ID can stop the service.
        Assert.Equal(4, runs.Finished());
        Assert.True(runs.Start(5));
    }

    [Fact]
    public void LastRequestWinsWhileCleanupRuns()
    {
        var runs = new ServiceRuns();
        Assert.False(runs.Stop(1));
        Assert.True(runs.Start(2));
        Assert.True(runs.Stop(3));
        Assert.False(runs.Start(4));
        Assert.True(runs.Stop(5));
        Assert.Equal(5, runs.Finished());
        Assert.True(runs.Start(6));
        // A repeated start does not cause a second run.
        Assert.False(runs.Start(7));
        Assert.Equal(7, runs.Finished());
    }

    [Fact]
    public void StartDuringCleanupAfterAFaultRunsAgain()
    {
        var runs = new ServiceRuns();
        Assert.True(runs.Start(1));
        Assert.False(runs.Start(2, ending: true));
        // Another start after the fault must not cancel the one that is waiting.
        Assert.False(runs.Start(3));
        Assert.Null(runs.Finished());
        Assert.Equal(3, runs.Finished());
    }

    [Fact]
    public void FaultsAndRetriesAreNotHiddenByOtherUpdates()
    {
        var state = new MonitorState();
        state.Update(x => x.Started(new AppSettings()));
        state.Update(x => x with { RetrySeconds = 8 });
        state.Update(x => x with { Activity = MonitorActivity.Waiting });
        Assert.Equal(8, state.Snapshot.RetrySeconds);
        var fault = new AppException(AppError.TotalTooLarge);
        state.Update(x => x with { Fault = fault });
        state.Update(x => x.Stopped());
        Assert.Same(fault, state.Snapshot.Fault);
        Assert.Null(state.Snapshot.RetrySeconds);
        Assert.Contains(Localization.AppText.English.Error(fault), Localization.AppText.English.Monitoring(state.Snapshot));
        state.Update(x => x.Started(new AppSettings()));
        Assert.Null(state.Snapshot.Fault);
    }
}
