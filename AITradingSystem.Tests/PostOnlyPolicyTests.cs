using AITradingSystem.Core.Models.Trading;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>Phase 8.1: post-only lifecycle. Тесты добавлены, но НЕ запускались.</summary>
public sealed class PostOnlyPolicyTests
{
    [Fact]
    public void MakerPrice_StaysInsideSpread()
    {
        var buy = PostOnlyPolicy.ResolveMakerPrice(true, 100m, 99m, 100m, 0.01m);
        Assert.Equal(99.99m, buy);
        var sell = PostOnlyPolicy.ResolveMakerPrice(false, 99m, 99m, 100m, 0.01m);
        Assert.Equal(99.01m, sell);
        Assert.Null(PostOnlyPolicy.ResolveMakerPrice(true, 100m, null, 100m, 0.01m));
    }

    [Fact]
    public void SpreadAndDrift_AreInBps()
    {
        Assert.Equal(100d, PostOnlyPolicy.SpreadBps(99.5m, 100.5m), 1);
        Assert.True(PostOnlyPolicy.SpreadBps(100m, 103.28m) > 300);
        Assert.Equal(0d, PostOnlyPolicy.DriftBps(100m, 99m, 101m), 3);
    }

    [Fact]
    public void Submission_BlocksWideSpreadAndCrossing()
    {
        Assert.Equal(MakerSubmission.WideSpread, PostOnlyPolicy.EvaluateSubmission(true, 100m, 100m, 103.28m, 25, 35));
        Assert.Equal(MakerSubmission.CrossesSpread, PostOnlyPolicy.EvaluateSubmission(true, 101m, 99.9m, 100.1m, 500, 500));
        Assert.Equal(MakerSubmission.NoBook, PostOnlyPolicy.EvaluateSubmission(true, 100m, null, 100m, 25, 35));
        Assert.Equal(MakerSubmission.Ok, PostOnlyPolicy.EvaluateSubmission(true, 99.95m, 99.9m, 100.1m, 25, 200));
    }

    [Fact]
    public void Resting_CancelsOnCorridorBreach()
    {
        Assert.Equal(MakerResting.Cancel, PostOnlyPolicy.EvaluateResting(true, 99.9m, 99.8m, 100.9m, 25, 35));
        Assert.Equal(MakerResting.Reprice, PostOnlyPolicy.EvaluateResting(true, 100.2m, 99.9m, 100.1m, 500, 500));
        Assert.Equal(MakerResting.Keep, PostOnlyPolicy.EvaluateResting(true, 99.95m, 99.9m, 100.1m, 25, 200));
    }

    [Fact]
    public void PaperQueue_FillsWhenMarketCrosses_AndDecaysWithDistance()
    {
        Assert.Equal(1m, PostOnlyPolicy.PaperFillFraction(true, 100m, 99m, 100m, 0.01m, 10, 60));
        var near = PostOnlyPolicy.PaperFillFraction(true, 99.98m, 99.9m, 100m, 0.01m, 30, 60);
        var far = PostOnlyPolicy.PaperFillFraction(true, 99.50m, 99.9m, 100m, 0.01m, 30, 60);
        Assert.True(near > far);
        Assert.True(far >= 0m && near <= 1m);
        var early = PostOnlyPolicy.PaperFillFraction(true, 99.98m, 99.9m, 100m, 0.01m, 5, 60);
        Assert.True(near > early);
        Assert.Equal(0m, PostOnlyPolicy.PaperFillFraction(true, 99.98m, 0m, 0m, 0.01m, 30, 60));
    }
}
