namespace Steamphone.Core;

public enum MonitorActivity { Starting, NeedsUsageAccess, Locked, Waiting, Playing, Leaving }

/// <summary>Connection retries and app tracking update separate fields, so neither can hide the other.</summary>
/// <param name="CurrentApp">The Android name of the mapped game in front.</param>
/// <param name="GameAppId">The Steam AppID of CurrentApp or LeavingApp.</param>
/// <param name="LeavingApp">A closed game that is still shown on Steam because of the exit delay.</param>
/// <param name="Fault">Why monitoring stopped unexpectedly. Kept until the next start.</param>
/// <param name="RetrySeconds">The delay before the next Steam connection attempt, if one is waiting.</param>
public sealed record MonitorSnapshot(bool Running = false, MonitorActivity Activity = MonitorActivity.Starting,
    string? CurrentApp = null, uint GameAppId = 0, bool CurrentHidden = false, string? LeavingApp = null,
    bool UsageAccess = false, VisibilityMode Visibility = VisibilityMode.Public, bool AnnounceGameWhileInvisible = false,
    bool KeepConnectionWhenLocked = false, Exception? Fault = null, int? RetrySeconds = null)
{
    public MonitorSnapshot Started(AppSettings settings) => new(Running: true, Visibility: settings.Visibility,
        AnnounceGameWhileInvisible: settings.AnnounceGameWhileInvisible,
        KeepConnectionWhenLocked: settings.KeepConnectionWhenLocked);
    public MonitorSnapshot Stopped() => this with
    {
        Running = false, Activity = MonitorActivity.Starting, CurrentApp = null, GameAppId = 0, CurrentHidden = false,
        LeavingApp = null, RetrySeconds = null
    };
}

public sealed class MonitorState
{
    private readonly object sync = new();
    private MonitorSnapshot snapshot = new();
    public MonitorSnapshot Snapshot { get { lock (sync) return snapshot; } }
    public event Action<MonitorSnapshot>? Changed;
    public void Update(Func<MonitorSnapshot, MonitorSnapshot> update)
    {
        MonitorSnapshot value;
        lock (sync)
        {
            value = update(snapshot);
            if (value == snapshot) return;
            snapshot = value;
        }
        Changed?.Invoke(value);
    }
}
