namespace Steamphone.Core;

/// <summary>Processes ordered UsageEvents. A late pause from A must not erase a resumed B.</summary>
public sealed class ForegroundState
{
    private string? activity;
    public string? PackageName { get; private set; }
    public void Resume(string packageName, string? className)
    {
        PackageName = packageName;
        activity = className;
    }
    public void Pause(string packageName, string? className)
    {
        if (PackageName == packageName && (activity is null || className is null || activity == className)) Clear();
    }
    public void Clear() { PackageName = null; activity = null; }

    public void Apply(UsageEvent value)
    {
        if (value.Kind == UsageEventKind.Cleared) Clear();
        else if (value.PackageName is not { } package) return;
        else if (value.Kind == UsageEventKind.Resumed) Resume(package, value.ClassName);
        else Pause(package, value.ClassName);
    }
    public ForegroundState Copy() => (ForegroundState)MemberwiseClone();
}

public enum UsageEventKind { Resumed, Paused, Cleared }
public readonly record struct UsageEvent(long Timestamp, UsageEventKind Kind, string? PackageName = null, string? ClassName = null);

/// <summary>
/// Android can publish an event after its timestamp has passed, so each query overlaps the previous one. Recent events
/// are replayed in time order on top of a checkpoint. Late events take their real place, and repeated ones change
/// nothing. Events older than the checkpoint are never applied again.
/// </summary>
public sealed class ForegroundTimeline
{
    public const long OverlapMilliseconds = 10_000;
    public const long HistoryMilliseconds = 24 * 60 * 60 * 1000;
    private ForegroundState checkpoint = new();
    private long checkpointAt;
    private long queriedAt;

    public void Reset()
    {
        checkpoint = new();
        checkpointAt = queriedAt = 0;
    }

    /// <summary>The first timestamp to query. A clock set backwards rebuilds the state from history.</summary>
    public long QueryStart(long now)
    {
        if (now < queriedAt) Reset();
        return checkpointAt == 0 ? now - HistoryMilliseconds : checkpointAt;
    }

    /// <summary>Takes every event from QueryStart up to now and returns the app in front.</summary>
    public string? Process(long now, IEnumerable<UsageEvent> events)
    {
        var settled = Math.Max(checkpointAt, now - OverlapMilliseconds);
        var current = checkpoint.Copy();
        // OrderBy is stable, so events with the same timestamp keep Android's order.
        foreach (var item in events.Where(x => x.Timestamp >= checkpointAt).OrderBy(x => x.Timestamp))
        {
            if (item.Timestamp < settled) checkpoint.Apply(item);
            current.Apply(item);
        }
        checkpointAt = settled;
        queriedAt = now;
        return current.PackageName;
    }
}
