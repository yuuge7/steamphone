using SQLite;
using SteamKit2;

namespace Steamphone.Core;

/// <summary>A chosen friend. It belongs to one Steam account, is never backed up and is deleted on logout.</summary>
[Table("FriendGameAlerts")]
public sealed class FriendAlert
{
    [PrimaryKey] public string Id { get; set; } = "";
    public long AccountId { get; set; }
    public long FriendId { get; set; }

    // Two accounts on this phone can share a friend.
    public static string CreateId(ulong account, ulong friend) => $"{account}:{friend}";
}

/// <summary>
/// Finds friends who start a game. Only live updates count, and the first one for each friend on a connection
/// is the baseline. Friends who were already playing therefore never count as starting.
/// </summary>
public sealed class GameStartDetector
{
    private readonly Dictionary<ulong, string?> games = [];

    /// <summary>Call after a disconnect, or when Steam may have stopped sending live updates.</summary>
    public void Reset() => games.Clear();

    public bool Observe(SteamFriend friend, EClientPersonaStateFlag fields)
    {
        if (!fields.HasFlag(EClientPersonaStateFlag.Status)) return false;
        var game = !friend.IsPlaying ? null : friend.AppId > 0 ? $"app:{friend.AppId}" : $"name:{friend.GameName}";
        // Without game fields, the game may be left over from before the friend went offline.
        if (game is not null && (fields & SteamFriend.GameFields) == 0) return false;
        var known = games.TryGetValue(friend.SteamId, out var previous);
        games[friend.SteamId] = game;
        return known && game is not null && game != previous;
    }
}

/// <summary>Limits each friend to one alert per interval, including across reconnects.</summary>
public sealed class AlertCooldown(TimeProvider? clock = null)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Dictionary<ulong, long> sent = [];

    public bool TryUse(ulong friend)
    {
        lock (sent)
        {
            var now = time.GetTimestamp();
            if (sent.TryGetValue(friend, out var at) && time.GetElapsedTime(at, now) < Interval) return false;
            sent[friend] = now;
            return true;
        }
    }
    public void Clear() { lock (sent) sent.Clear(); }
}

/// <summary>
/// Holds live updates that arrive before the friend list, so those friends do not start as offline.
/// The owner clears it when the list arrives and on disconnect. SteamKit's cache is never used.
/// </summary>
public sealed class EarlyPersonas
{
    public const int Maximum = 2000;
    private readonly Dictionary<ulong, SteamFriend> waiting = [];

    public void Receive(ulong id, Func<SteamFriend, SteamFriend> merge)
    {
        if (!waiting.TryGetValue(id, out var friend))
        {
            if (waiting.Count >= Maximum) return;
            friend = new(id, "", EPersonaState.Offline, 0, null);
        }
        waiting[id] = merge(friend);
    }
    public SteamFriend? Take(ulong id) => waiting.Remove(id, out var friend) ? friend : null;
    public void Clear() => waiting.Clear();
}
