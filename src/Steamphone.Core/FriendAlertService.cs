namespace Steamphone.Core;

/// <param name="Game">Null when the title is unknown.</param>
public sealed record FriendAlertMessage(ulong FriendId, string FriendName, string? Game, bool ShowNamesOnLockScreen);

/// <summary>Decides whether a game start becomes a notification. Local mode never sends one.</summary>
public sealed class FriendAlertService(AppDatabase database, SteamGameCatalog catalog, Func<ulong> accountId,
    Action<FriendAlertMessage> notify, TimeProvider? clock = null)
{
    private readonly AlertCooldown cooldown = new(clock);

    public async Task HandleAsync(SteamFriend friend)
    {
        var account = accountId();
        if (await GetSettingsIfAllowedAsync(friend, account) is null || !cooldown.TryUse(friend.SteamId)) return;
        var game = string.IsNullOrWhiteSpace(friend.GameName) ? await catalog.GetNameAsync(friend.AppId) : friend.GameName;
        // The title lookup takes time. The user may have signed out or changed these choices meanwhile.
        if (await GetSettingsIfAllowedAsync(friend, account) is { } settings)
            notify(new(friend.SteamId, friend.Name, game, settings.ShowAlertNamesOnLockScreen));
    }

    private async Task<AppSettings?> GetSettingsIfAllowedAsync(SteamFriend friend, ulong account)
    {
        if (account == 0 || accountId() != account) return null;
        var settings = await database.GetSettingsAsync();
        return settings.Visibility != VisibilityMode.LocalOnly &&
            (await database.GetFriendAlertsAsync(account)).Contains(friend.SteamId) ? settings : null;
    }

    public async Task ClearAsync()
    {
        await database.ClearFriendAlertsAsync();
        cooldown.Clear();
    }
}
