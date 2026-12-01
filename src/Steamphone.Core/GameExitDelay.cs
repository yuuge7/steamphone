namespace Steamphone.Core;

public sealed record ExitDelayResult(AppMapping? Game, TimeSpan? Remaining);

/// <summary>
/// Optionally keeps a game on Steam for a short time after the user leaves it. This only affects Steam presence:
/// local playtime always follows the app that is really in front.
/// </summary>
public sealed class GameExitDelay(TimeProvider? clock = null)
{
    public static readonly int[] AllowedSeconds = [0, 15, 30, 60, 120];
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private AppMapping? held;
    private (VisibilityMode Visibility, bool Announce) heldMode;
    private long? leftAt;

    /// <param name="current">The mapped game in front.</param>
    /// <param name="canWait">False when the phone is locked or app detection is unavailable.</param>
    /// <param name="enabled">The enabled mappings by package name.</param>
    public ExitDelayResult Observe(AppMapping? current, bool canWait, AppSettings settings,
        IReadOnlyDictionary<string, AppMapping> enabled)
    {
        var mode = (settings.Visibility, settings.AnnounceGameWhileInvisible);
        if (current is not null)
        {
            held = IsAnnounced(current, settings) ? current : null;
            heldMode = mode;
            leftAt = null;
            return new(current, null);
        }
        // Any visibility change ends the wait, so a game that is already closed is never announced again.
        if (held is null || !canWait || settings.ExitDelaySeconds <= 0 || mode != heldMode ||
            !enabled.TryGetValue(held.PackageName, out var mapping) || mapping.SteamAppId != held.SteamAppId ||
            !IsAnnounced(mapping, settings))
            return End();
        leftAt ??= time.GetTimestamp();
        var remaining = TimeSpan.FromSeconds(settings.ExitDelaySeconds) - time.GetElapsedTime(leftAt.Value, time.GetTimestamp());
        return remaining > TimeSpan.Zero ? new(held, remaining) : End();
    }

    private static bool IsAnnounced(AppMapping game, AppSettings settings) =>
        SteamPresence.Resolve(PresenceRequest.For(game, settings)).AppId is not null;

    private ExitDelayResult End()
    {
        held = null;
        leftAt = null;
        return new(null, null);
    }
}
