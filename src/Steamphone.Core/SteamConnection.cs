using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;

namespace Steamphone.Core;

public enum ConnectionPhase { Disconnected, Connecting, Authenticating, Connected, NeedsLogin }
public enum SteamStatus
{
    Disconnected, Connecting, SigningIn, CheckingSession, PlayingElsewhere, Connected, ConnectionLost, RetryRequested,
    SignInFailed, SignInNeeded, SessionExpired, SessionElsewhere, ClosedBySteam, ProtocolError
}

/// <param name="Detail">A technical name, such as a Steam result code. It is shown but never translated.</param>
/// <param name="PrivateGame">Whether the current game is private on Steam, for the mode that needs it.</param>
public sealed record SteamState(ConnectionPhase Phase, SteamStatus Status, string? Username = null, string? Detail = null,
    PrivateGameStatus PrivateGame = PrivateGameStatus.None)
{
    public bool PlayingBlocked => Status == SteamStatus.PlayingElsewhere;
    public bool PlayingSessionPending => Status == SteamStatus.CheckingSession;

    // Null means Steam has not reported the session yet. It does not mean another device is playing.
    public static SteamState ForSession(string? username, bool? playingBlocked) => new(ConnectionPhase.Connected,
        playingBlocked switch
        {
            null => SteamStatus.CheckingSession,
            true => SteamStatus.PlayingElsewhere,
            false => SteamStatus.Connected
        }, username);
}

public sealed class SteamConnection : ISteamLink, IAsyncDisposable
{
    private readonly SteamClient client;
    private readonly SteamUser user;
    private readonly SteamFriends friends;
    private readonly SteamUnifiedMessages services;
    private readonly SteamPresenceWriter presence;
    private readonly PrivateGameGuard privateGames;
    private readonly CallbackManager callbacks;
    private readonly ICredentialStore credentials;
    private readonly SteamGuardBroker guard;
    private readonly Func<Task<AppSettings>>? loadSettings;
    private readonly uint loginId;
    private readonly object friendSync = new();
    private readonly Dictionary<ulong, SteamFriend> roster = [];
    private readonly FriendLoadProgress friendProgress = new();
    private readonly EarlyPersonas earlyPersonas = new();
    private readonly GameStartDetector gameStarts = new();
    private readonly SemaphoreSlim operation = new(1, 1);
    private readonly object sync = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task callbackTask;
    private readonly List<IDisposable> subscriptions = [];
    private TaskCompletionSource<bool>? connected;
    private TaskCompletionSource<bool>? disconnected;
    private TaskCompletionSource<EResult>? loggedOn;
    private CancellationTokenSource? activeLogin;
    private SteamState state = new(ConnectionPhase.Disconnected, SteamStatus.Disconnected);
    private bool? playingBlocked; // Null until Steam reports the session; never announce a game before then.
    private volatile bool transportStarted;
    private PresenceRequest desired = new();
    private IReadOnlyList<SteamGame>? ownedGames;
    private bool stopRequested;
    private bool offlinePersona;
    private bool closing; // The game was ended for the last time on this connection.
    private bool friendsViewActive;
    private DateTime detailsRequestedUtc;

    public event Action<SteamState>? Changed;
    public event Action? FriendsChanged;
    /// <summary>A live update showed that a friend started a game. Friends already playing on connection are excluded.</summary>
    public event Action<SteamFriend>? FriendStartedGame;
    public ulong AccountId => client.SteamID?.ConvertToUInt64() ?? 0;
    public bool FriendsReady { get; private set; }
    public int FriendsLoadedCount { get { lock (friendSync) return roster.Keys.Count(friendProgress.IsLoaded); } }
    public IReadOnlyList<SteamFriend> GetFriendsSnapshot()
    {
        lock (friendSync) return roster.Values.OrderBy(x => x.Group)
            .ThenBy(x => x.Name.Length == 0).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
    public SteamState State { get { lock (sync) return state; } }

    public SteamConnection(ICredentialStore credentials, SteamGuardBroker guard, string installationId,
        Func<Task<AppSettings>>? loadSettings = null, IPrivateGameStore? privateGameStore = null)
    {
        this.credentials = credentials;
        this.guard = guard;
        this.loadSettings = loadSettings;
        loginId = CreateLoginId(installationId);
        client = new SteamClient(CreateConfiguration(installationId));
        client.AddHandler(new SteamRichPresenceHandler());
        user = client.GetHandler<SteamUser>()!;
        friends = client.GetHandler<SteamFriends>()!;
        services = client.GetHandler<SteamUnifiedMessages>()!;
        presence = new SteamPresenceWriter(SendPersonaState, appId => client.Send(SteamPresence.GamesPlayed(appId)));
        privateGames = new PrivateGameGuard(new SteamPrivacy(services), privateGameStore, ApplyPresence);
        callbacks = new CallbackManager(client);
        subscriptions.Add(callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => connected?.TrySetResult(true)));
        subscriptions.Add(callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ =>
        {
            lock (sync) { presence.Reset(); playingBlocked = null; transportStarted = false; ownedGames = null; }
            privateGames.Stop();
            lock (friendSync)
            {
                roster.Clear(); friendProgress.Clear(); earlyPersonas.Clear(); gameStarts.Reset();
                FriendsReady = false; detailsRequestedUtc = default;
            }
            FriendsChanged?.Invoke();
            // Publish before releasing waiting operations. They publish their own state next, and this must not replace it.
            if (State.Phase != ConnectionPhase.NeedsLogin)
                Publish(new(ConnectionPhase.Disconnected, SteamStatus.ConnectionLost, State.Username));
            connected?.TrySetException(new AppException(AppError.ConnectionClosed));
            loggedOn?.TrySetException(new AppException(AppError.ConnectionClosed));
            disconnected?.TrySetResult(true);
        }));
        subscriptions.Add(callbacks.Subscribe<SteamUser.LoggedOnCallback>(result => loggedOn?.TrySetResult(result.Result)));
        subscriptions.Add(callbacks.Subscribe<SteamFriends.FriendsListCallback>(value =>
        {
            lock (friendSync)
            {
                var removed = roster.Keys.ToHashSet();
                for (var i = 0; i < friends.GetFriendCount(); i++) UpdateFriend(friends.GetFriendByIndex(i));
                for (var i = 0; i < friends.GetFriendCount(); i++) removed.Remove(friends.GetFriendByIndex(i).ConvertToUInt64());
                foreach (var id in removed) roster.Remove(id);
                friendProgress.Retain(roster.Keys.ToHashSet());
                earlyPersonas.Clear();
                FriendsReady = true;
                // SteamKit sends the initial persona request before this callback. Do not duplicate it.
                if (!value.Incremental) detailsRequestedUtc = DateTime.UtcNow;
            }
            RequestVisibleFriendDetails();
            FriendsChanged?.Invoke();
        }));
        subscriptions.Add(callbacks.Subscribe<SteamFriends.PersonaStateCallback>(value =>
        {
            SteamFriend? started = null;
            // SteamKit 3.5 caches game fields only for GameDataBlob. Extra-info packets also carry them.
            SteamFriend Merge(SteamFriend friend) => friend.MergePersona(value.StatusFlags, value.State, value.StateFlags,
                value.LastLogOff, value.GameID.AppID, value.GameName);
            lock (friendSync)
            {
                UpdateFriend(value.FriendID);
                var id = value.FriendID.ConvertToUInt64();
                friendProgress.Receive(id, value.StatusFlags);
                if (roster.TryGetValue(id, out var friend))
                {
                    roster[id] = friend = Merge(friend);
                    if (gameStarts.Observe(friend, value.StatusFlags)) started = friend;
                }
                // Steam has not sent the list yet, so this may still be a friend.
                else if (!FriendsReady)
                    earlyPersonas.Receive(id, waiting =>
                    {
                        var merged = Merge(waiting);
                        gameStarts.Observe(merged, value.StatusFlags);
                        return merged;
                    });
            }
            FriendsChanged?.Invoke();
            if (started is not null) FriendStartedGame?.Invoke(started);
        }));
        subscriptions.Add(callbacks.Subscribe<RichPresenceCallback>(value =>
        {
            lock (friendSync)
            {
                if (!friendsViewActive) return;
                foreach (var detail in value.Body.rich_presence)
                {
                    if (!roster.TryGetValue(detail.steamid_user, out var friend)) continue;
                    // Display human-readable game status; localization tokens are not user-facing text.
                    var status = detail.rich_presense.FirstOrDefault(x => x.key == "status")?.value ?? "";
                    roster[detail.steamid_user] = friend with
                    { RichActivity = status.StartsWith('#') ? "" : status[..Math.Min(status.Length, 240)] };
                }
            }
            FriendsChanged?.Invoke();
        }));
        subscriptions.Add(callbacks.Subscribe<SteamUser.LoggedOffCallback>(result =>
        {
            var needsLogin = IsPermanentFailure(result.Result) || result.Result is EResult.LoggedInElsewhere or EResult.LogonSessionReplaced;
            Publish(new(needsLogin ? ConnectionPhase.NeedsLogin : ConnectionPhase.Disconnected,
                SteamStatus.ClosedBySteam, State.Username, result.Result.ToString()));
            client.Disconnect();
        }));
        subscriptions.Add(callbacks.Subscribe<SteamUser.PlayingSessionStateCallback>(result =>
        {
            SteamState? updated = null;
            lock (sync)
            {
                presence.PlayingSessionChanged(playingBlocked, result.PlayingBlocked);
                playingBlocked = result.PlayingBlocked;
                if (state.Phase == ConnectionPhase.Connected)
                    state = updated = SteamState.ForSession(state.Username, result.PlayingBlocked) with { PrivateGame = state.PrivateGame };
            }
            if (updated is null) return;
            Changed?.Invoke(updated);
            ApplyPresence();
        }));
        callbackTask = Task.Run(async () =>
        {
            while (!lifetime.IsCancellationRequested)
            {
                try { await callbacks.RunWaitCallbackAsync(lifetime.Token); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    Publish(new(ConnectionPhase.Disconnected, SteamStatus.ProtocolError, State.Username, ex.GetType().Name));
                    client.Disconnect();
                }
            }
        });
    }

    // Steam decides which server types it lists. It can list only WebSocket servers, so TCP alone may find none.
    internal static SteamConfiguration CreateConfiguration(string installationId) => SteamConfiguration.Create(builder => builder
        .WithProtocolTypes(ProtocolTypes.WebSocket | ProtocolTypes.Tcp)
        .WithHttpClientFactory(CreateHttpClient)
        .WithConnectionTimeout(TimeSpan.FromSeconds(20))
        .WithDefaultPersonaStateFlags(FriendLoadProgress.RequiredFields | EClientPersonaStateFlag.GameDataBlob)
        .WithMachineInfoProvider(new InstallationMachineInfo(installationId)));

    // Android's default HTTP handler cannot open a WebSocket. The managed one can.
    private static HttpClient CreateHttpClient(HttpClientPurpose purpose)
    {
        var http = purpose == HttpClientPurpose.CMWebSocket ? new HttpClient(new SocketsHttpHandler()) : new HttpClient();
        http.DefaultRequestHeaders.UserAgent.ParseAdd("SteamKit");
        return http;
    }

    internal void Publish(SteamState value)
    {
        lock (sync) state = value;
        Changed?.Invoke(value);
    }

    // While our status is Offline, Steam may stop sending updates about friends. The next ones are a new baseline.
    private void SendPersonaState(EPersonaState value)
    {
        if (value == EPersonaState.Offline || offlinePersona) lock (friendSync) gameStarts.Reset();
        offlinePersona = value == EPersonaState.Offline;
        friends.SetPersonaState(value);
    }

    // Called only by the serialized callback pump. Presence and games come only from MergePersona:
    // SteamKit's cache treats missing reply fields as Offline and can keep values from an earlier connection.
    private void UpdateFriend(SteamID id)
    {
        if (friends.GetFriendRelationship(id) != EFriendRelationship.Friend) { roster.Remove(id.ConvertToUInt64()); return; }
        var key = id.ConvertToUInt64();
        if (!roster.TryGetValue(key, out var previous)) previous = earlyPersonas.Take(key);
        var appId = previous?.AppId ?? 0;
        var name = friends.GetFriendPersonaName(id);
        roster[key] = new(key, string.IsNullOrWhiteSpace(name) ? "" : name,
            previous?.State ?? EPersonaState.Offline, appId, previous?.GameName)
        {
            AvatarHash = SteamFriend.NormalizeAvatarHash(friends.GetFriendAvatar(id)),
            LastLogOffUtc = previous?.LastLogOffUtc,
            StateFlags = previous?.StateFlags ?? 0,
            RichActivity = previous?.AppId == appId ? previous.RichActivity : ""
        };
    }

    public void SetFriendsViewActive(bool active)
    {
        lock (friendSync) friendsViewActive = active;
        if (active) RequestVisibleFriendDetails();
    }

    public void RefreshFriendDetails() => RequestVisibleFriendDetails(retryMissing: true);

    private void RequestVisibleFriendDetails(bool retryMissing = false)
    {
        lock (friendSync)
        {
            if (!friendsViewActive || !client.IsConnected || !FriendsReady ||
                DateTime.UtcNow - detailsRequestedUtc < (retryMissing ? TimeSpan.FromSeconds(5) : TimeSpan.FromMinutes(2))) return;
            detailsRequestedUtc = DateTime.UtcNow;
            var missing = roster.Keys.Where(x => !friendProgress.IsLoaded(x)).ToArray();
            var ids = retryMissing && missing.Length > 0 ? missing : roster.Keys.ToArray();
            foreach (var batch in ids.Chunk(100))
                friends.RequestFriendInfo(batch.Select(x => new SteamID(x)),
                    FriendLoadProgress.RequiredFields | EClientPersonaStateFlag.GameDataBlob);
        }
    }

    public async Task<SteamFriendProfile?> GetFriendProfileAsync(ulong id, CancellationToken cancellation)
    {
        Task<SteamFriends.ProfileInfoCallback> response;
        lock (friendSync)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!friendsViewActive || !client.IsConnected || !roster.ContainsKey(id)) return null;
            var richRequest = new ClientMsgProtobuf<CMsgClientRichPresenceRequest>(EMsg.ClientRichPresenceRequest);
            richRequest.Body.steamid_request.Add(id);
            client.Send(richRequest);
            response = friends.RequestProfileInfo(new SteamID(id)).ToTask();
        }
        var profile = await response.WaitAsync(TimeSpan.FromSeconds(12), cancellation);
        if (profile.Result != EResult.OK) return null;
        return new(profile.RealName ?? "", string.Join(", ", new[] { profile.CityName, profile.StateName, profile.CountryName }
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()),
            profile.TimeCreated > DateTime.UnixEpoch ? profile.TimeCreated : null, profile.Headline ?? "");
    }

    /// <summary>The signed-in account's games, kept in memory until the connection closes.</summary>
    public async Task<IReadOnlyList<SteamGame>> GetOwnedGamesAsync(CancellationToken cancellation)
    {
        AsyncJob<SteamUnifiedMessages.ServiceMethodResponse<CPlayer_GetOwnedGames_Response>> request;
        lock (sync)
        {
            if (ownedGames is not null) return ownedGames;
            if (state.Phase != ConnectionPhase.Connected || desired.Visibility == VisibilityMode.LocalOnly || AccountId == 0)
                throw new AppException(AppError.LibraryUnavailable);
            request = services.CreateService<Player>().GetOwnedGames(new CPlayer_GetOwnedGames_Request
            { steamid = AccountId, include_appinfo = true, include_played_free_games = true, language = "english" });
        }
        var response = await request.ToTask().WaitAsync(TimeSpan.FromSeconds(15), cancellation);
        if (response.Result != EResult.OK) throw new AppException(AppError.LibraryUnavailable);
        var games = response.Body.games.Where(x => x.appid > 0 && !string.IsNullOrWhiteSpace(x.name))
            .Select(x => new SteamGame((uint)x.appid, x.name.Trim())).DistinctBy(x => x.AppId)
            .OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        // Do not keep the result if this connection closed while waiting, or an empty one that the user may retry.
        lock (sync) if (state.Phase == ConnectionPhase.Connected && games.Length > 0) ownedGames = games;
        return games;
    }

    /// <summary>
    /// Asks Steam to cancel the saved sign-in. Needs an open connection, so call it before stopping monitoring.
    /// Returns false when Steam did not confirm it; the caller still signs out locally.
    /// </summary>
    public async Task<bool> RevokeSessionAsync()
    {
        try
        {
            if (State.Phase != ConnectionPhase.Connected || await credentials.ReadAsync() is not { } account) return false;
            // Steam closes the connection after this, so undo private games first.
            await ClosePresenceAsync();
            var response = await services.CreateService<Authentication>().RevokeToken(new CAuthentication_Token_Revoke_Request
            {
                token = account.RefreshToken,
                revoke_action = EAuthTokenRevokeAction.k_EAuthTokenRevokePermanent
            }).ToTask().WaitAsync(TimeSpan.FromSeconds(5));
            return response.Result == EResult.OK;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Disconnects, deletes the saved sign-in and forgets the account name. Works offline.</summary>
    public async Task SignOutAsync()
    {
        try { await DisconnectAsync(); }
        finally
        {
            await operation.WaitAsync();
            try
            {
                await credentials.ClearAsync();
                Publish(new(ConnectionPhase.Disconnected, SteamStatus.Disconnected));
            }
            finally { operation.Release(); }
        }
    }

    private async Task LoadPresenceSettingsAsync()
    {
        if (loadSettings is null) return;
        var settings = await loadSettings();
        lock (sync)
        {
            desired = desired with { IdleStatus = settings.DefaultStatus, Visibility = settings.Visibility,
                AnnounceGameWhileInvisible = settings.AnnounceGameWhileInvisible };
        }
    }

    public async Task LoginAsync(string username, string password, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new AppException(AppError.CredentialsRequired);
        await operation.WaitAsync(cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        lock (sync) { activeLogin = timeout; stopRequested = false; }
        guard.Begin(timeout.Token);
        try
        {
            await DisconnectCoreAsync();
            await ConnectCoreAsync(username.Trim(), timeout.Token);
            Publish(new(ConnectionPhase.Authenticating, SteamStatus.SigningIn, username.Trim()));
            var saved = await credentials.ReadAsync();
            var guardData = saved?.Username.Equals(username.Trim(), StringComparison.OrdinalIgnoreCase) == true ? saved.GuardData : null;
            var session = await client.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
            {
                Username = username.Trim(), Password = password,
                IsPersistentSession = true, Authenticator = guard,
                GuardData = guardData,
                DeviceFriendlyName = "Steamphone · Android",
                ClientOSType = EOSType.AndroidUnknown,
                PlatformType = EAuthTokenPlatformType.k_EAuthTokenPlatformType_SteamClient
            }).WaitAsync(timeout.Token);
            var result = await session.PollingWaitForResultAsync(timeout.Token);
            var account = new SavedAccount(result.AccountName, result.RefreshToken, result.NewGuardData ?? guardData);
            await LogOnCoreAsync(account, timeout.Token);
            await credentials.WriteAsync(account);
        }
        catch (Exception ex)
        {
            bool cancelled;
            lock (sync) cancelled = stopRequested || cancellation.IsCancellationRequested;
            var failure = LoginException.Classify(ex, cancelled);
            await DisconnectCoreAsync();
            // Cancelling is the user's choice, so do not call it a failure.
            Publish(new(ConnectionPhase.NeedsLogin,
                failure == LoginFailure.Cancelled ? SteamStatus.SignInNeeded : SteamStatus.SignInFailed));
            if (ex is AppException { Error: AppError.LocalOnly }) throw;
            throw new LoginException(failure, ex);
        }
        finally { lock (sync) activeLogin = null; guard.Cancel(); operation.Release(); }
    }

    public async Task<bool> ReconnectAsync(CancellationToken cancellation)
    {
        await operation.WaitAsync(cancellation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            if (State.Phase == ConnectionPhase.Connected) return true;
            // A login failed while this attempt was waiting. Keep its status; only the user can continue.
            if (State.Phase == ConnectionPhase.NeedsLogin) return false;
            var account = await credentials.ReadAsync();
            if (account is null)
            {
                Publish(new(ConnectionPhase.NeedsLogin, SteamStatus.SignInNeeded));
                return false;
            }
            await DisconnectCoreAsync();
            await ConnectCoreAsync(account.Username, timeout.Token);
            await LogOnCoreAsync(account, timeout.Token);
            return true;
        }
        catch (SteamLogonException ex) when (IsPermanentFailure(ex.Result))
        {
            await credentials.ClearAsync();
            await DisconnectCoreAsync();
            Publish(new(ConnectionPhase.NeedsLogin, SteamStatus.SessionExpired));
            return false;
        }
        catch (SteamLogonException ex) when (ex.Result is EResult.LoggedInElsewhere or EResult.LogonSessionReplaced)
        {
            await DisconnectCoreAsync();
            Publish(new(ConnectionPhase.NeedsLogin, SteamStatus.SessionElsewhere));
            return false;
        }
        catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested)
        {
            // This method's own time limit is a failure. It must not look like the caller cancelled.
            await DisconnectCoreAsync();
            throw new TimeoutException(ex.Message, ex);
        }
        catch
        {
            await DisconnectCoreAsync();
            throw;
        }
        finally { operation.Release(); }
    }

    private async Task ConnectCoreAsync(string username, CancellationToken token)
    {
        await LoadPresenceSettingsAsync();
        lock (sync)
            if (desired.Visibility == VisibilityMode.LocalOnly) throw new AppException(AppError.LocalOnly);
        Publish(new(ConnectionPhase.Connecting, SteamStatus.Connecting, username));
        connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (sync) { transportStarted = true; playingBlocked = null; closing = false; }
        client.Connect();
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
    }

    private async Task LogOnCoreAsync(SavedAccount account, CancellationToken token)
    {
        loggedOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        user.LogOn(new SteamUser.LogOnDetails
        {
            Username = account.Username, AccessToken = account.RefreshToken,
            ShouldRememberPassword = true, LoginID = loginId,
            ClientOSType = EOSType.AndroidUnknown
        });
        var result = await loggedOn.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
        if (result != EResult.OK) throw new SteamLogonException(result);
        await LoadPresenceSettingsAsync();
        CompleteLogOn(account.Username);
    }

    // The connection can close, or Steam can report the playing session, while the settings load. Checking and changing
    // the state together keeps a closed connection from looking open and never loses that report.
    internal void CompleteLogOn(string username)
    {
        SteamState ready;
        lock (sync)
        {
            if (!transportStarted) throw new AppException(AppError.ConnectionClosed);
            presence.Reset();
            privateGames.Start(AccountId);
            state = ready = SteamState.ForSession(username, playingBlocked);
        }
        Changed?.Invoke(ready);
        ApplyPresence();
    }

    public void SetPresence(PresenceRequest request)
    {
        lock (sync) desired = request;
        ApplyPresence();
    }

    private void ApplyPresence()
    {
        SteamState? updated = null;
        lock (sync)
        {
            if (state.Phase != ConnectionPhase.Connected || closing) return;
            var plan = SteamPresence.Resolve(desired);
            var needed = plan.PrivateGame ? plan.AppId : null;
            var ready = needed is not { } appId || privateGames.IsReady(appId);
            presence.Apply(ready ? plan : plan with { AppId = null }, playingBlocked != false);
            // Only now, because this can make the previous game public again.
            privateGames.Request(needed);
            if (state.PrivateGame != privateGames.Status) state = updated = state with { PrivateGame = privateGames.Status };
        }
        if (updated is not null) Changed?.Invoke(updated);
    }

    private async Task DisconnectCoreAsync()
    {
        if (!transportStarted && !client.IsConnected) return;
        disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.Run(client.Disconnect);
        try { await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { }
    }

    private async Task ClosePresenceAsync()
    {
        bool open;
        lock (sync)
        {
            open = state.Phase == ConnectionPhase.Connected && !closing;
            closing = true;
            if (open)
            {
                if (playingBlocked == false) client.Send(SteamPresence.GamesPlayed(null));
                friends.SetPersonaState(EPersonaState.Offline);
            }
            presence.Reset();
        }
        if (open) await privateGames.ReleaseAsync(TimeSpan.FromSeconds(4));
    }

    public async Task DisconnectAsync()
    {
        lock (sync)
        {
            stopRequested = true;
            activeLogin?.Cancel();
        }
        guard.Cancel();
        await operation.WaitAsync();
        try
        {
            await ClosePresenceAsync();
            await DisconnectCoreAsync();
            Publish(new(ConnectionPhase.Disconnected, SteamStatus.Disconnected, State.Username));
        }
        finally { operation.Release(); }
    }

    public void RetryConnection()
    {
        if (State.Phase == ConnectionPhase.NeedsLogin)
            Publish(new(ConnectionPhase.Disconnected, SteamStatus.RetryRequested, State.Username));
    }

    private static bool IsPermanentFailure(EResult result) => result is EResult.InvalidPassword or EResult.AccessDenied
        or EResult.Expired or EResult.Revoked or EResult.AccountDisabled;

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        lifetime.Cancel();
        await callbackTask;
        foreach (var subscription in subscriptions) subscription.Dispose();
        lifetime.Dispose();
        operation.Dispose();
    }

    // Steam allows one session per LoginID for an account on the same public IP. Two phones on one network need their own.
    internal static uint CreateLoginId(string installationId) => BinaryPrimitives.ReadUInt32LittleEndian(
        SHA256.HashData(Encoding.UTF8.GetBytes($"Steamphone:{installationId}:login")));

    private sealed class InstallationMachineInfo(string identity) : IMachineInfoProvider
    {
        private byte[] Hash(string suffix) => SHA256.HashData(Encoding.UTF8.GetBytes($"Steamphone:{identity}:{suffix}"));
        public byte[] GetMachineGuid() => Hash("guid");
        public byte[] GetMacAddress() => Hash("mac");
        public byte[] GetDiskId() => Hash("disk");
    }
}

public sealed class SteamLogonException(EResult result) : Exception(result.ToString())
{
    public EResult Result { get; } = result;
}
