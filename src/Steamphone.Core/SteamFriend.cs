using SteamKit2;

namespace Steamphone.Core;

/// <summary>Like Steam's friend list, each friend is in exactly one group. The values set the display order.</summary>
public enum FriendGroup { Playing, Online, Offline }
public enum FriendDevice { Unknown, Mobile, Web, Vr, BigPicture }

/// <param name="Name">Empty until Steam sends it.</param>
public sealed record SteamFriend(ulong SteamId, string Name, EPersonaState State, uint AppId, string? GameName)
{
    public const EClientPersonaStateFlag GameFields = EClientPersonaStateFlag.GameExtraInfo | EClientPersonaStateFlag.GameDataBlob;
    public string? AvatarHash { get; init; }
    public DateTime? LastLogOffUtc { get; init; }
    public EPersonaStateFlag StateFlags { get; init; }
    public string RichActivity { get; init; } = "";
    public bool IsOnline => State is not (EPersonaState.Offline or EPersonaState.Invisible);
    public bool IsPlaying => IsOnline && (AppId > 0 || !string.IsNullOrWhiteSpace(GameName));
    public FriendGroup Group => IsPlaying ? FriendGroup.Playing : IsOnline ? FriendGroup.Online : FriendGroup.Offline;
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : System.Globalization.StringInfo.GetNextTextElement(Name).ToUpperInvariant();
    public string ProfileUrl => $"https://steamcommunity.com/profiles/{SteamId}";
    public FriendDevice Device => !IsOnline ? FriendDevice.Unknown
        : StateFlags.HasFlag(EPersonaStateFlag.ClientTypeMobile) ? FriendDevice.Mobile
        : StateFlags.HasFlag(EPersonaStateFlag.ClientTypeWeb) ? FriendDevice.Web
        : StateFlags.HasFlag(EPersonaStateFlag.ClientTypeVR) ? FriendDevice.Vr
        : StateFlags.HasFlag(EPersonaStateFlag.ClientTypeTenfoot) ? FriendDevice.BigPicture : FriendDevice.Unknown;
    public bool IsJoinable => IsPlaying && StateFlags.HasFlag(EPersonaStateFlag.InJoinableGame);

    // Persona callbacks contain partial updates. A name-only packet must not erase last-seen/device data.
    public SteamFriend MergeDetails(EClientPersonaStateFlag fields, EPersonaStateFlag flags, DateTime lastLogOffUtc) => this with
    {
        StateFlags = fields.HasFlag(EClientPersonaStateFlag.Presence) ? flags : StateFlags,
        LastLogOffUtc = fields.HasFlag(EClientPersonaStateFlag.LastSeen)
            ? lastLogOffUtc > DateTime.UnixEpoch ? DateTime.SpecifyKind(lastLogOffUtc, DateTimeKind.Utc) : null
            : LastLogOffUtc
    };

    /// <summary>
    /// RequestFriendInfo replies omit persona state and game fields, even when Status is requested.
    /// Only live pushes carry Status, so replies must not turn online friends offline or clear games.
    /// </summary>
    public SteamFriend MergePersona(EClientPersonaStateFlag fields, EPersonaState state, EPersonaStateFlag flags,
        DateTime lastLogOffUtc, uint appId, string? gameName) => fields.HasFlag(EClientPersonaStateFlag.Status)
        ? (this with { State = state }).MergeDetails(fields, flags, lastLogOffUtc).MergeGameDetails(fields, appId, gameName)
        : MergeDetails(fields & ~EClientPersonaStateFlag.Presence, flags, lastLogOffUtc);

    // Steam normally sends only the AppID. Names supplied by Steam (such as non-Steam games) take priority.
    public bool NeedsGameTitle => IsPlaying && AppId > 0 && string.IsNullOrWhiteSpace(GameName);
    public SteamFriend WithGameTitle(IReadOnlyDictionary<uint, string> titles) =>
        NeedsGameTitle && titles.TryGetValue(AppId, out var title) ? this with { GameName = title } : this;

    public static string? NormalizeAvatarHash(byte[]? hash) => hash is { Length: 20 } && hash.Any(x => x != 0)
        ? Convert.ToHexStringLower(hash) : null;

    public SteamFriend MergeGameDetails(EClientPersonaStateFlag fields, uint appId, string? gameName) =>
        (fields & GameFields) == 0 ? this
            : this with { AppId = appId, GameName = gameName, RichActivity = AppId == appId ? RichActivity : "" };
}

public sealed record SteamFriendProfile(string RealName, string Location, DateTime? CreatedUtc, string Headline);
