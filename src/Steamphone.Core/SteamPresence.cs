using SteamKit2;
using SteamKit2.Internal;

namespace Steamphone.Core;

public static class SteamPresence
{
    // Private modes suppress game IDs by default, including during login or reconnect.
    // Invisible can explicitly opt into game announcements; Steam-side hours are never promised.
    // A hidden game behaves as if no game were open, so friends see the normal idle status. Hiding can only remove
    // information, so it never overrides a more private mode.
    public static PresencePlan Resolve(PresenceRequest request) => Resolve(request.HideGame ? null : request.AppId,
        request.IdleStatus, request.Visibility, request.AnnounceGameWhileInvisible);

    public static PresencePlan Resolve(uint? appId, BaseStatus idleStatus, VisibilityMode visibility,
        bool announceGameWhileInvisible = false) => visibility switch
    {
        VisibilityMode.Public => new(appId is > 0 ? appId : null, Persona(appId, idleStatus), true),
        VisibilityMode.Invisible => new(announceGameWhileInvisible && appId is > 0 ? appId : null, EPersonaState.Invisible, true),
        VisibilityMode.OnlineOnly => new(null, EPersonaState.Online, true),
        VisibilityMode.OnlinePrivate => new(appId is > 0 ? appId : null, EPersonaState.Online, true, appId is > 0),
        _ => new(null, EPersonaState.Offline, false)
    };

    public static EPersonaState Persona(uint? appId, BaseStatus idleStatus) => appId is > 0
        ? EPersonaState.Online
        : idleStatus switch
        {
            BaseStatus.Away => EPersonaState.Away, BaseStatus.Busy => EPersonaState.Busy,
            BaseStatus.Snooze => EPersonaState.Snooze, BaseStatus.Offline => EPersonaState.Offline,
            _ => EPersonaState.Online
        };

    public static ClientMsgProtobuf<CMsgClientGamesPlayed> GamesPlayed(uint? appId)
    {
        var message = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayed);
        if (appId is > 0)
            message.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed { game_id = appId.Value });
        return message;
    }
}

/// <param name="PrivateGame">Send the game only after Steam confirms that it is private on the account.</param>
public sealed record PresencePlan(uint? AppId, EPersonaState Persona, bool Connect, bool PrivateGame = false);

public sealed record PresenceRequest(uint? AppId = null, BaseStatus IdleStatus = BaseStatus.Online,
    VisibilityMode Visibility = VisibilityMode.Public, bool AnnounceGameWhileInvisible = false, bool HideGame = false)
{
    public static PresenceRequest For(AppMapping? game, AppSettings settings) => new(game is null ? null : (uint)game.SteamAppId,
        settings.DefaultStatus, settings.Visibility, settings.AnnounceGameWhileInvisible, game?.HideOnSteam == true);
}

/// <summary>Serialized by SteamConnection. Caches only packets actually sent on this transport.</summary>
public sealed class SteamPresenceWriter(Action<EPersonaState> setPersona, Action<uint?> setGame)
{
    private bool personaSent, gameSent;
    private EPersonaState persona;
    private uint? appId;

    public void Reset() { personaSent = gameSent = false; appId = null; }
    public void ResetPlayingSession() => gameSent = false;
    // Steam echoes every GamesPlayed packet. Resend only when ownership of the playing session changes.
    public void PlayingSessionChanged(bool? wasBlocked, bool isBlocked)
    {
        if (wasBlocked != isBlocked) ResetPlayingSession();
    }

    public void Apply(PresencePlan plan, bool playingBlocked)
    {
        if (!playingBlocked && appId.HasValue && plan.AppId is null)
        {
            setGame(null);
            appId = null;
            gameSent = true;
        }
        if (!personaSent || persona != plan.Persona)
        {
            setPersona(plan.Persona);
            persona = plan.Persona;
            personaSent = true;
        }
        // Even clearing GamesPlayed can disconnect a client while another device owns the session.
        if (playingBlocked) return;
        if (!gameSent || appId != plan.AppId)
        {
            setGame(plan.AppId);
            appId = plan.AppId;
            gameSent = true;
        }
    }
}
