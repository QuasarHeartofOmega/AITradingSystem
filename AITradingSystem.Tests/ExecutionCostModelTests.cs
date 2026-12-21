using System.Linq;
using AITradingSystem.Core.Models.Trading;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>Phase 8.2: издержки исполнения по бакетам. Тесты добавлены, но НЕ запускались.</summary>
public sealed class ExecutionCostModelTests
{
    private static ExecutionObservation Obs(decimal arrival, decimal fill, decimal? after, bool buy = true, decimal risk = 1m) =>
        new(buy, arrival, fill, after, risk, true);

    [Fact]
    public void SlippageAndAdverse_FollowPlanFormulas()
    {
        var o = Obs(100m, 100.2m, 99.5m);
        Assert.Equal(0.2, AdverseSelectionPolicy.SlippageVsArrivalR(o)!.Value, 3);
        Assert.Equal(-0.7, AdverseSelectionPolicy.AdverseSelectionR(o)!.Value, 3);
        var shortObs = Obs(100m, 99.8m, 100.5m, buy: false);
        Assert.Equal(0.2, AdverseSelectionPolicy.SlippageVsArrivalR(shortObs)!.Value, 3);
        Assert.Equal(-0.7, AdverseSelectionPolicy.AdverseSelectionR(shortObs)!.Value, 3);
    }

    [Fact]
    public void NoRiskOrNoMid_ReturnsNull()
    {
        Assert.Null(AdverseSelectionPolicy.AdverseSelectionR(Obs(100m, 100m, null)));
        Assert.Null(AdverseSelectionPolicy.SlippageVsArrivalR(Obs(100m, 100m, 99m, risk: 0m)));
    }

    [Fact]
    public void BadFillStreak_TriggersPause()
    {
        Assert.True(AdverseSelectionPolicy.ShouldPause(Enumerable.Repeat(-0.4, 5)));
        Assert.False(AdverseSelectionPolicy.ShouldPause(new[] { -0.4, -0.4, 0.1, -0.4, -0.4 }));
        Assert.False(AdverseSelectionPolicy.ShouldPause(Enumerable.Repeat(-0.1, 10)));
    }

    [Fact]
    public void Bucket_QuantizesDimensions()
    {
        var b = ExecutionCostBucket.From(250m, 1000m, 1.0, 8);
        Assert.Equal("s|ok|mid|normal", b.Key);
        var hostile = ExecutionCostBucket.From(5000m, 100m, 3.0, 300);
        Assert.Equal("l|thin|high|hostile", hostile.Key);
    }

    [Fact]
    public void Table_AggregatesAndShrinksSmallBuckets()
    {
        var t = new ExecutionCostTable();
        var b = ExecutionCostBucket.From(250m, 1000m, 1.0, 8);
        for (var i = 0; i < 10; i++) t.Record(b, true, 0.1, -0.2);
        var e = t.Estimate(b);
        Assert.Equal(1d, e.FillProbability, 3);
        Assert.Equal(0.1, e.ExpectedSlippageR, 3);
        Assert.Equal(-0.2, e.ExpectedAdverseR, 3);
        Assert.Equal(0.3, e.ExpectedCostR, 3);

        var rare = ExecutionCostBucket.From(5000m, 100m, 3.0, 300);
        t.Record(rare, false, null, null);
        var shrunk = t.Estimate(rare);
        Assert.True(shrunk.ExpectedCostR > 0);   // сжатие к глобальной оценке, а не ноль
    }
}
