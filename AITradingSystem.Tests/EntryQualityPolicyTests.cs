using AITradingSystem.Core.Models.Trading;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>Phase 8.4: anti-chase, маржинальная зона, расхождение объёма. Тесты НЕ запускались.</summary>
public sealed class EntryQualityPolicyTests
{
    [Fact]
    public void Overextended_LongFarAboveEma20_IsSkip()
    {
        // DASH 27.11: вход после импульса, цена далеко от EMA20.
        var q = EntryQualityPolicy.Evaluate(36.82m, 35.00m, 34.20m, 0.5m, 0.9m, 1m, +1, 0.56, 0.55);
        Assert.True(q.Overextended);
        Assert.Equal(3.64, q.DistanceToEma20Atr, 2);
        Assert.Equal("skip", EntryQualityPolicy.DecideEntryMode(q, true));
        Assert.Contains(q.Facts, f => f == "overextended");
    }

    [Fact]
    public void Overextended_ShortFarBelowEma20_IsSkip()
    {
        var q = EntryQualityPolicy.Evaluate(30m, 32m, 33m, 0.5m, -0.9m, -1m, -1, 0.60, 0.55);
        Assert.True(q.Overextended);
        Assert.Equal("skip", EntryQualityPolicy.DecideEntryMode(q, true));
    }

    [Fact]
    public void NotOverextended_WhenPullbackToEma()
    {
        var q = EntryQualityPolicy.Evaluate(35.2m, 35.0m, 34.5m, 0.5m, 0.1m, 1m, +1, 0.60, 0.55);
        Assert.False(q.Overextended);
        Assert.Equal("normal", EntryQualityPolicy.DecideEntryMode(q, true));
    }

    [Fact]
    public void VolumeDivergence_ObvAgainstTrend_ForcesMakerOnly()
    {
        var q = EntryQualityPolicy.Evaluate(35.1m, 35.0m, 34.8m, 0.5m, 0.2m, -1m, +1, 0.60, 0.55);
        Assert.True(q.VolumeDivergence);
        Assert.Equal("maker-only", EntryQualityPolicy.DecideEntryMode(q, true));
        Assert.Contains(q.Facts, f => f == "volume_divergence");
    }

    [Fact]
    public void MarginalZone_PriorJustAboveThreshold()
    {
        var q = EntryQualityPolicy.Evaluate(35.1m, 35.0m, 34.8m, 0.5m, 0.2m, 1m, +1, 0.56, 0.55);
        Assert.True(q.MarginalZone);
        Assert.Contains(q.Facts, f => f == "marginal_prior");
        var wide = EntryQualityPolicy.Evaluate(35.1m, 35.0m, 34.8m, 0.5m, 0.2m, 1m, +1, 0.62, 0.55);
        Assert.False(wide.MarginalZone);
    }

    [Fact]
    public void ZeroAtr_DoesNotBlockEntry()
    {
        var q = EntryQualityPolicy.Evaluate(100m, 50m, 40m, 0m, 0m, 1m, +1, 0.60, 0.55);
        Assert.False(q.Overextended);
        Assert.Equal(0, q.DistanceToEma20Atr);
    }

    [Fact]
    public void BlockDisabled_OverextensionBecomesMakerOnly()
    {
        var q = EntryQualityPolicy.Evaluate(36.82m, 35.00m, 34.20m, 0.5m, 0.9m, 1m, +1, 0.56, 0.55);
        Assert.Equal("maker-only", EntryQualityPolicy.DecideEntryMode(q, false));
    }
}
