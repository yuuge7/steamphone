using Steamphone.Core.Localization;
using SteamKit2;
using Xunit;

namespace Steamphone.Core.Tests;

public sealed class LiveSessionRegressionTests
{
    // Flags captured from a live Steam session: the reply has no Status; the push does.
    private const EClientPersonaStateFlag Reply = EClientPersonaStateFlag.PlayerName | EClientPersonaStateFlag.Presence |
        EClientPersonaStateFlag.LastSeen | EClientPersonaStateFlag.GameExtraInfo | EClientPersonaStateFlag.GameDataBlob;
    private const EClientPersonaStateFlag Push = Reply | EClientPersonaStateFlag.Status;
    private static readonly DateTime Seen = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void RefreshRepliesKeepLivePresenceAndGameButUpdateLastSeen()
    {
        var friend = new SteamFriend(1, "Player", EPersonaState.Away, 570, "Dota 2")
        { StateFlags = EPersonaStateFlag.ClientTypeMobile, RichActivity = "Ranked match" };
        var refreshed = friend.MergePersona(Reply, EPersonaState.Offline, 0, Seen, 0, "");
        Assert.Equal(friend with { LastLogOffUtc = Seen }, refreshed);
    }

    [Fact]
    public void LivePushesStillChangePresenceAndGamesIncludingGoingOffline()
    {
        var offline = new SteamFriend(1, "Player", EPersonaState.Offline, 0, null);
        var playing = offline.MergePersona(Push, EPersonaState.Online, EPersonaStateFlag.ClientTypeMobile, Seen, 570, "");
        Assert.True(playing.IsPlaying);
        Assert.Equal(FriendDevice.Mobile, playing.Device);
        Assert.Equal(570u, playing.AppId);
        var left = playing.MergePersona(Push, EPersonaState.Offline, 0, Seen, 0, "");
        Assert.False(left.IsOnline);
        Assert.Equal(0u, left.AppId);
    }

    [Fact]
    public void EachFriendIsInOneGroupAndGroupsFollowSteamsOrder()
    {
        SteamFriend Friend(EPersonaState state, uint appId, string? game = null) => new(1, "Player", state, appId, game);
        Assert.Equal(FriendGroup.Playing, Friend(EPersonaState.Online, 570).Group);
        Assert.Equal(FriendGroup.Playing, Friend(EPersonaState.Away, 0, "Custom game").Group);
        foreach (var state in new[] { EPersonaState.Online, EPersonaState.Away, EPersonaState.Busy, EPersonaState.Snooze })
            Assert.Equal(FriendGroup.Online, Friend(state, 0).Group);
        // A game left over from before the friend went offline does not count.
        Assert.Equal(FriendGroup.Offline, Friend(EPersonaState.Offline, 570).Group);
        Assert.Equal(FriendGroup.Offline, Friend(EPersonaState.Invisible, 570).Group);
        Assert.Equal([FriendGroup.Playing, FriendGroup.Online, FriendGroup.Offline], Enum.GetValues<FriendGroup>());
    }

    [Fact]
    public void CatalogTitlesFillOnlyMissingNamesOfActiveSteamGames()
    {
        var titles = new Dictionary<uint, string> { [570] = "Dota 2" };
        var friend = new SteamFriend(1, "Player", EPersonaState.Online, 570, "");
        Assert.True(friend.NeedsGameTitle);
        Assert.Equal("Dota 2", AppText.Romanian.Activity(friend.WithGameTitle(titles)));
        Assert.False(friend.WithGameTitle(titles).NeedsGameTitle);
        Assert.Equal("În joc · AppID 730", AppText.Romanian.Activity((friend with { AppId = 730 }).WithGameTitle(titles)));
        Assert.Equal("Custom game", AppText.Romanian.Activity((friend with { GameName = "Custom game" }).WithGameTitle(titles)));
        Assert.False((friend with { State = EPersonaState.Offline }).NeedsGameTitle);
        Assert.False((friend with { AppId = 0 }).NeedsGameTitle);
    }

    [Fact]
    public void SteamEchoesDoNotResendTheGameButRegainingTheSessionDoes()
    {
        var games = new List<uint?>();
        var writer = new SteamPresenceWriter(_ => { }, games.Add);
        var game = SteamPresence.Resolve(570, BaseStatus.Online, VisibilityMode.Public);
        writer.Apply(game, true);
        Assert.Empty(games);
        writer.PlayingSessionChanged(null, false);
        writer.Apply(game, false);
        writer.PlayingSessionChanged(false, false);
        writer.Apply(game, false);
        Assert.Equal([570u], games);

        writer.PlayingSessionChanged(false, true);
        writer.Apply(game, true);
        Assert.Single(games);
        writer.PlayingSessionChanged(true, false);
        writer.Apply(game, false);
        Assert.Equal([570u, 570u], games);
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void UnknownPlayingSessionIsPendingInsteadOfBlocked(bool? reported, bool blocked, bool pending)
    {
        var state = SteamState.ForSession("account", reported);
        Assert.Equal(ConnectionPhase.Connected, state.Phase);
        Assert.Equal(blocked, state.PlayingBlocked);
        Assert.Equal(pending, state.PlayingSessionPending);
        Assert.Equal(blocked, AppText.Romanian.Steam(state).Contains("alt dispozitiv"));
    }

    [Fact]
    public void UninstalledAppsCanBeEditedOrDisabledWithoutChangingIdentity()
    {
        var original = new AppMapping { PackageName = "com.removed", DisplayName = "Removed", SteamAppId = 570 };
        var edited = MappingDraft.Create(original, null, null, " 730 ", false, false, [original]);
        Assert.Equal("com.removed", edited.PackageName);
        Assert.Equal("Removed", edited.DisplayName);
        Assert.Equal(730, edited.SteamAppId);
        Assert.False(edited.Enabled);
    }

    [Fact]
    public void MappingValidationStillRejectsInvalidOrConflictingInput()
    {
        var first = new AppMapping { PackageName = "com.first", DisplayName = "First", SteamAppId = 570 };
        Assert.Throws<AppException>(() => MappingDraft.Create(null, null, null, "570", true, false, []));
        foreach (var id in new[] { "", "0", "-1", "abc", "4294967296" })
            Assert.Throws<AppException>(() => MappingDraft.Create(null, "com.second", "Second", id, true, false, []));
        Assert.Throws<AppException>(() => MappingDraft.Create(null, "com.first", "First", "570", true, false, [first]));
        Assert.Throws<AppException>(() => MappingDraft.Create(first, "com.second", "Second", "570", true, false, [first]));
    }
}
