using Xunit;

namespace Steamphone.Core.Tests;

public sealed class ForegroundTimelineTests
{
    private const long Start = 1_800_000_000_000;
    private static UsageEvent Resume(long at, string app, string activity = "Main") => new(Start + at, UsageEventKind.Resumed, app, activity);
    private static UsageEvent Pause(long at, string app, string activity = "Main") => new(Start + at, UsageEventKind.Paused, app, activity);
    private static UsageEvent Clear(long at) => new(Start + at, UsageEventKind.Cleared);

    /// <summary>Behaves like Android: returns published events from the start time up to, but not including, now.</summary>
    private static string? Poll(ForegroundTimeline timeline, long at, params UsageEvent[] published)
    {
        var now = Start + at;
        var from = timeline.QueryStart(now);
        return timeline.Process(now, published.Where(x => x.Timestamp >= from && x.Timestamp < now));
    }

    [Fact]
    public void LateResumeIsFoundByTheNextQuery()
    {
        var timeline = new ForegroundTimeline();
        Assert.Null(Poll(timeline, 10_000));
        // This resume happened at 9 s, but Android published it only after the query at 10 s.
        Assert.Equal("game", Poll(timeline, 12_000, Resume(9_000, "game")));
    }

    [Fact]
    public void LateOldPauseOrScreenOffDoesNotClearTheCurrentApp()
    {
        var timeline = new ForegroundTimeline();
        Assert.Equal("game", Poll(timeline, 10_000, Resume(1_000, "game"), Resume(8_000, "game")));
        var late = new[] { Resume(1_000, "game"), Clear(5_000), Pause(6_000, "game"), Resume(8_000, "game") };
        Assert.Equal("game", Poll(timeline, 12_000, late));
    }

    [Fact]
    public void RepeatedEventsChangeNothingAcrossManyOverlappingQueries()
    {
        var timeline = new ForegroundTimeline();
        UsageEvent[] events = [Resume(1_000, "game"), Pause(2_000, "game"), Resume(2_500, "chat"), Pause(4_000, "chat"), Resume(4_100, "game")];
        for (var at = 5_000; at < 60_000; at += 2_000)
            Assert.Equal("game", Poll(timeline, at, [.. events, .. events]));
    }

    [Fact]
    public void EventsOlderThanTheCheckpointAreNeverAppliedAgain()
    {
        var timeline = new ForegroundTimeline();
        var resume = Resume(30_000, "game");
        Assert.Equal("game", Poll(timeline, 60_000, resume));
        // Steady state: the resume has left the query window.
        Assert.Equal("game", Poll(timeline, 90_000, resume));
        Assert.Equal("game", timeline.Process(Start + 92_000, [Pause(31_000, "game"), Clear(40_000)]));
    }

    [Fact]
    public void EventsWithTheSameTimestampKeepAndroidsOrder()
    {
        var timeline = new ForegroundTimeline();
        Assert.Equal("second", Poll(timeline, 10_000, Resume(1_000, "first"), Resume(5_000, "second"), Pause(5_000, "first")));
        Assert.Null(Poll(new ForegroundTimeline(), 10_000, Resume(5_000, "game"), Pause(5_000, "game")));
        Assert.Equal("game", Poll(new ForegroundTimeline(), 10_000, Pause(5_000, "game"), Resume(5_000, "game")));
        // A late event that shares a timestamp with one already seen is still applied.
        Assert.Equal("third", Poll(timeline, 12_000, Resume(5_000, "second"), Pause(5_000, "second"), Resume(5_000, "third")));
    }

    [Fact]
    public void EventExactlyAtTheEndOfAQueryBelongsToTheNextOne()
    {
        var timeline = new ForegroundTimeline();
        var resume = Resume(10_000, "game");
        Assert.Null(Poll(timeline, 10_000, resume));
        Assert.Equal("game", Poll(timeline, 10_001, resume));
    }

    [Fact]
    public void FastSwitchingAndLockingFollowTheLatestState()
    {
        var timeline = new ForegroundTimeline();
        List<UsageEvent> events = [Resume(1_000, "game")];
        Assert.Equal("game", Poll(timeline, 2_000, [.. events]));
        events.AddRange([Pause(2_100, "game"), Resume(2_200, "chat"), Pause(2_300, "chat"), Resume(2_400, "other")]);
        Assert.Equal("other", Poll(timeline, 3_000, [.. events]));
        events.AddRange([Clear(3_100), Pause(3_200, "other")]);
        Assert.Null(Poll(timeline, 4_000, [.. events]));
        events.Add(Resume(3_600_000, "game"));
        Assert.Equal("game", Poll(timeline, 3_601_000, [.. events]));
    }

    [Fact]
    public void ClockSetBackwardsRebuildsFromHistoryAndForwardKeepsWorking()
    {
        var timeline = new ForegroundTimeline();
        Assert.Equal("game", Poll(timeline, 7_200_000, Resume(7_190_000, "game")));
        // Android moves its stored timestamps along with the clock.
        Assert.Equal(Start + 3_600_000 - ForegroundTimeline.HistoryMilliseconds, timeline.QueryStart(Start + 3_600_000));
        Assert.Equal("other", Poll(timeline, 3_600_000, Resume(3_590_000, "game"), Pause(3_594_000, "game"), Resume(3_595_000, "other")));
        Assert.Equal("other", Poll(timeline, 90_000_000, Resume(89_990_000, "game"), Pause(89_994_000, "game"), Resume(89_995_000, "other")));
    }

    [Fact]
    public void ResetForgetsTheCurrentApp()
    {
        var timeline = new ForegroundTimeline();
        Poll(timeline, 60_000, Resume(1_000, "game"));
        timeline.Reset();
        Assert.Null(Poll(timeline, 62_000));
    }
}
