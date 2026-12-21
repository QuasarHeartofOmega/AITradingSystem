using AITradingSystem.Core.Models.Enums;
using AITradingSystem.Core.Models.Trading;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>Phase 8.3: гэп через stop-limit. Тесты добавлены, но НЕ запускались.</summary>
public sealed class StopGapPolicyTests
{
    [Fact]
    public void Long_GapBelowLimit_IsDetected()
    {
        // DASH-like: long, стоп ниже рынка, лимит ещё ниже, гэп ушёл под лимит.
        var d = StopGapPolicy.Evaluate(stopPrice: 36.56m, limitPrice: 36.40m, marketPrice: 36.20m,
            side: OrderSide.Buy, tickSize: 0.01m, atrAbsolute: 0.10m);
        Assert.True(d.IsGapped);
        Assert.Contains("already past limit", d.Reason);
    }

    [Fact]
    public void Long_BufferTooSmall_IsDetected()
    {
        // Лимит слишком близко к стопу: на сильном гэпе стоп сработает, лимит — нет.
        var d = StopGapPolicy.Evaluate(stopPrice: 100m, limitPrice: 99.99m, marketPrice: 105m,
            side: OrderSide.Buy, tickSize: 0.01m, atrAbsolute: 1.0m);
        Assert.True(d.IsGapped);
        Assert.Contains("buffer", d.Reason);
        Assert.True(d.RequiredBuffer > d.ActualBuffer);
    }

    [Fact]
    public void Long_SufficientGap_IsSafe()
    {
        var d = StopGapPolicy.Evaluate(stopPrice: 100m, limitPrice: 98m, marketPrice: 105m,
            side: OrderSide.Buy, tickSize: 0.01m, atrAbsolute: 1.0m);
        Assert.False(d.IsGapped);
        Assert.Equal("ok", d.Reason);
    }

    [Fact]
    public void Short_SymmetricBehavior()
    {
        var bad = StopGapPolicy.Evaluate(stopPrice: 100m, limitPrice: 100.01m, marketPrice: 95m,
            side: OrderSide.Sell, tickSize: 0.01m, atrAbsolute: 1.0m);
        Assert.True(bad.IsGapped);
        var good = StopGapPolicy.Evaluate(stopPrice: 100m, limitPrice: 102m, marketPrice: 95m,
            side: OrderSide.Sell, tickSize: 0.01m, atrAbsolute: 1.0m);
        Assert.False(good.IsGapped);
    }

    [Fact]
    public void MinDistance_DominatesFixedBufferOnLowAtr()
    {
        // На малых тикерах с крошечной волатильностью должен доминировать процентный буфер.
        var d = StopGapPolicy.MinDistanceFromMarket(100m, atrAbsolute: 0.01m, tickSize: 0.0001m);
        Assert.True(d > 0.3m, $"expected >0.3, got {d}"); // 0.3 % от 100
    }

    [Fact]
    public void MinDistance_DominatesAtrOnHighVolatility()
    {
        var d = StopGapPolicy.MinDistanceFromMarket(100m, atrAbsolute: 5m, tickSize: 0.01m);
        Assert.True(d >= 2.5m, $"expected >=2.5 (0.5·ATR), got {d}");
    }

    [Fact]
    public void InvalidArguments_AreNotGapped()
    {
        Assert.False(StopGapPolicy.Evaluate(0m, 1m, 1m, OrderSide.Buy, 0.01m, 0.1m).IsGapped);
        Assert.False(StopGapPolicy.Evaluate(1m, 0m, 1m, OrderSide.Buy, 0.01m, 0.1m).IsGapped);
        Assert.False(StopGapPolicy.Evaluate(1m, 1m, 0m, OrderSide.Buy, 0.01m, 0.1m).IsGapped);
    }
}
