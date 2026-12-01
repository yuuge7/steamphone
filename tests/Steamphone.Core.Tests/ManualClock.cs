namespace Steamphone.Core.Tests;

internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset utc = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    private long elapsed;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => elapsed;
    public override DateTimeOffset GetUtcNow() => utc;
    public void Advance(TimeSpan by) { elapsed += by.Ticks; utc += by; }
    public void AdjustWallClock(TimeSpan by) => utc += by;
}
