using FrogPlug.Server.Services;

namespace FrogPlug.Tests;

public sealed class ExitHealthTrackerTests
{
    [Fact]
    public void Quarantine_requires_two_failures_and_another_healthy_exit()
    {
        var tracker = new ExitHealthTracker();
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

        Assert.False(tracker.RecordFailure(3, t0, canQuarantine: true));
        Assert.False(tracker.IsQuarantined(3));

        // Без запасного Exit карантин не включается.
        Assert.False(tracker.RecordFailure(3, t0.AddMinutes(1), canQuarantine: false));
        Assert.False(tracker.IsQuarantined(3));

        // При наличии другого Exit-узла нода уходит в карантин.
        Assert.True(tracker.RecordFailure(3, t0.AddMinutes(2), canQuarantine: true));
        Assert.True(tracker.IsQuarantined(3));
    }

    [Fact]
    public void Recovery_requires_cooldown_and_five_consecutive_successes()
    {
        var tracker = new ExitHealthTracker();
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

        tracker.RecordFailure(3, t0, canQuarantine: true);
        Assert.True(tracker.RecordFailure(3, t0.AddMinutes(1), canQuarantine: true));

        // До истечения 15 минут карантин не снимается даже при успехах.
        for (var i = 2; i <= 10; i++)
        {
            Assert.False(tracker.RecordSuccess(3, t0.AddMinutes(i)));
            Assert.True(tracker.IsQuarantined(3));
        }

        // После 15 минут нужно ровно 5 подряд успешных проверок.
        var afterCooldown = t0.AddMinutes(17);
        for (var i = 0; i < 4; i++)
        {
            Assert.False(tracker.RecordSuccess(3, afterCooldown.AddMinutes(i)));
            Assert.True(tracker.IsQuarantined(3));
        }

        Assert.True(tracker.RecordSuccess(3, afterCooldown.AddMinutes(4)));
        Assert.False(tracker.IsQuarantined(3));
    }
}
