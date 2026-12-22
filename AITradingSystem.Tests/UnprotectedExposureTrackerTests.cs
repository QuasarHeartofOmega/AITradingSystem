using System;
using AITradingSystem.Core.Models.Trading;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>Phase 8.3: учёт unprotected_seconds. Тесты добавлены, но НЕ запускались.</summary>
public sealed class UnprotectedExposureTrackerTests
{
    private static readonly DateTime T0 = new(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Streak_AccumulatesAndResets()
    {
        var t = new UnprotectedExposureTracker();
        t.MarkUnprotected("p1", T0);
        Assert.Equal(30d, t.CurrentStreakSeconds("p1", T0.AddSeconds(30)), 3);
        t.MarkProtected("p1", T0.AddSeconds(30));
        Assert.Equal(0d, t.CurrentStreakSeconds("p1", T0.AddSeconds(40)), 3);
        var s = t.SnapshotAt(T0.AddSeconds(40));
        Assert.Equal(0, s.MissingPositions);
        Assert.Equal(30d, s.TotalUnprotectedSeconds, 3);
    }

    [Fact]
    public void Total_AcrossEpisodes()
    {
        var t = new UnprotectedExposureTracker();
        t.MarkUnprotected("p1", T0);
        t.MarkProtected("p1", T0.AddSeconds(10));
        t.MarkUnprotected("p1", T0.AddSeconds(20));
        t.MarkProtected("p1", T0.AddSeconds(25));
        var s = t.SnapshotAt(T0.AddSeconds(30));
        Assert.Equal(15d, s.TotalUnprotectedSeconds, 3);
        Assert.Equal(10d, s.LongestStreakSeconds, 3);
    }

    [Fact]
    public void MultiplePositions_Snapshot()
    {
        var t = new UnprotectedExposureTracker();
        t.MarkUnprotected("p1", T0);
        t.MarkUnprotected("p2", T0.AddSeconds(5));
        var s = t.SnapshotAt(T0.AddSeconds(20));
        Assert.Equal(2, s.MissingPositions);
        Assert.Equal(20d, s.MaxCurrentStreakSeconds, 3);
        Assert.Equal(35d, s.TotalUnprotectedSeconds, 3); // 20 + 15 (ongoing)
    }

    [Fact]
    public void RetainOnly_EndsStaleStreaks()
    {
        var t = new UnprotectedExposureTracker();
        t.MarkUnprotected("p1", T0);
        t.MarkUnprotected("p2", T0);
        t.RetainOnly(new[] { "p2" }, T0.AddSeconds(12));
        var s = t.SnapshotAt(T0.AddSeconds(12));
        Assert.Equal(1, s.MissingPositions);
        Assert.Equal(24d, s.TotalUnprotectedSeconds, 3); // 12 накоплено p1 + 12 ongoing p2
    }

    [Fact]
    public void LongestStreak_TrackedAcrossCurrent()
    {
        var t = new UnprotectedExposureTracker();
        t.MarkUnprotected("p1", T0);
        var s = t.SnapshotAt(T0.AddSeconds(50));
        Assert.Equal(50d, s.LongestStreakSeconds, 3);
        t.MarkProtected("p1", T0.AddSeconds(50));
        Assert.Equal(50d, t.SnapshotAt(T0.AddSeconds(60)).LongestStreakSeconds, 3);
    }

    [Fact]
    public void MarkUnprotected_Idempotent_KeepsStreakStart()
    {
        var t = new UnprotectedExposureTracker();
        t.MarkUnprotected("p1", T0);
        t.MarkUnprotected("p1", T0.AddSeconds(10));
        Assert.Equal(20d, t.CurrentStreakSeconds("p1", T0.AddSeconds(20)), 3);
    }
}
