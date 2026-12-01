namespace Steamphone.Core;

/// <summary>
/// Orders start and stop requests for a service whose cleanup takes time. Use it from one thread.
/// A start during cleanup is kept and runs afterwards, and old cleanup can never end a newer run.
/// </summary>
public sealed class ServiceRuns
{
    private bool active;
    private bool stopping;
    private bool startAgain;
    private int lastStartId;

    /// <summary>Returns true when the caller must begin a run now.</summary>
    /// <param name="ending">The active run failed and is cleaning up without a stop request.</param>
    public bool Start(int startId, bool ending = false)
    {
        lastStartId = startId;
        if (active)
        {
            startAgain |= stopping || ending;
            return false;
        }
        active = true;
        return true;
    }

    /// <summary>Returns true when the caller must cancel the active run. False means nothing is running.</summary>
    public bool Stop(int startId)
    {
        lastStartId = startId;
        startAgain = false;
        if (!active) return false;
        stopping = true;
        return true;
    }

    /// <summary>Call after a run's cleanup. Null means begin another run; otherwise stop the service with the returned ID.</summary>
    public int? Finished()
    {
        stopping = false;
        if (startAgain)
        {
            startAgain = false;
            return null;
        }
        active = false;
        return lastStartId;
    }
}
