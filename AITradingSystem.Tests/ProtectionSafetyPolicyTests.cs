using AITradingSystem.Common.Configuration;
using AITradingSystem.Core.Models.Enums;
using AITradingSystem.Core.Models.Trading;
using AITradingSystem.Core.RiskManagement;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>Phase 8.3: политика защиты капитала. Тесты добавлены, но НЕ запускались.</summary>
public sealed class ProtectionSafetyPolicyTests
{
    // === Минимальная ширина стопа ===

    [Fact]
    public void MinStopDistance_AtrDominates()
    {
        // ATR 2.0 × k1.0 = 2.0 > tick 0.01×5 = 0.05 > 100×0.2% = 0.2
        var d = ProtectionSafetyPolicy.MinStopDistance(100m, 2.0m, 0.01m, 1.0, 5, 0.2m);
        Assert.Equal(2.0m, d);
    }

    [Fact]
    public void MinStopDistance_TickDominates()
    {
        var d = ProtectionSafetyPolicy.MinStopDistance(100m, 0.001m, 0.1m, 1.0, 5, 0.2m);
        Assert.Equal(0.5m, d); // 5 тиков по 0.1
    }

    [Fact]
    public void MinStopDistance_PercentDominatesOnZeroAtr()
    {
        // Прогрев: ATR=0, тик крошечный — ширина не ноль, держит процентный коридор.
        var d = ProtectionSafetyPolicy.MinStopDistance(100m, 0m, 0.0001m, 1.0, 5, 0.2m);
        Assert.Equal(0.2m, d);
    }

    [Fact]
    public void MinStopDistance_ZeroPrice_ReturnsZero()
    {
        Assert.Equal(0m, ProtectionSafetyPolicy.MinStopDistance(0m, 1m, 0.01m, 1.0, 5, 0.2m));
    }

    [Fact]
    public void RiskManager_StopLoss_ZeroAtr_HasPercentFloor()
    {
        var rm = new RiskManager(new TradingConfig(), 1000m);
        var stop = rm.CalculateStopLoss(OrderSide.Buy, 100m, 0m);
        // Дефолт StopMinDistancePercent=0.2 → стоп не ближе 0.2 к входу даже при ATR=0.
        Assert.True(stop <= 99.8m, $"stop={stop}");
        Assert.True(stop > 0m);
    }

    [Fact]
    public void RiskManager_Trailing_ZeroAtr_HasPercentFloor()
    {
        var rm = new RiskManager(new TradingConfig(), 1000m);
        var stop = rm.CalculateTrailingStop(OrderSide.Buy, 100m, 0m);
        Assert.True(stop <= 99.8m, $"stop={stop}");
    }

    [Fact]
    public void RiskManager_StopLoss_LargeAtr_UsesAtrMultiplier()
    {
        var rm = new RiskManager(new TradingConfig(), 1000m);
        // ATR 5 × StopLossAtrMultiplier 2.0 = 10 — больше процентного пола 0.2.
        var stop = rm.CalculateStopLoss(OrderSide.Buy, 100m, 5m);
        Assert.Equal(90m, stop);
    }

    // === Начальный стоп: расширение до минимальной ширины ===

    [Fact]
    public void WidenInitialStop_LongTooClose_Widened()
    {
        var stop = ProtectionSafetyPolicy.WidenInitialStop(OrderSide.Buy, 100m, 99.95m, 0.5m);
        Assert.Equal(99.5m, stop);
    }

    [Fact]
    public void WidenInitialStop_ShortSymmetric()
    {
        var stop = ProtectionSafetyPolicy.WidenInitialStop(OrderSide.Sell, 100m, 100.05m, 0.5m);
        Assert.Equal(100.5m, stop);
    }

    [Fact]
    public void WidenInitialStop_AlreadyWide_Unchanged()
    {
        var stop = ProtectionSafetyPolicy.WidenInitialStop(OrderSide.Buy, 100m, 98m, 0.5m);
        Assert.Equal(98m, stop);
    }

    [Fact]
    public void WidenInitialStop_WrongSide_Widened()
    {
        // Кандидат выше входа для long — не стоп; расширяется на убыточную сторону.
        var stop = ProtectionSafetyPolicy.WidenInitialStop(OrderSide.Buy, 100m, 101m, 0.5m);
        Assert.Equal(99.5m, stop);
    }

    // === Трейлинг: clamp ===

    [Fact]
    public void ClampTrailing_LongImprovesAndFarEnough_ReturnsCandidate()
    {
        var c = ProtectionSafetyPolicy.ClampTrailingStop(OrderSide.Buy, 95m, 97m, 100m, 1m);
        Assert.Equal(97m, c);
    }

    [Fact]
    public void ClampTrailing_LongTooClose_ClampedToMinDistance()
    {
        // Кандидат 99.5 ближе 1.0 к цене 100 → отодвигается до 99.0.
        var c = ProtectionSafetyPolicy.ClampTrailingStop(OrderSide.Buy, 95m, 99.5m, 100m, 1m);
        Assert.Equal(99m, c);
    }

    [Fact]
    public void ClampTrailing_ClampedNoImprovement_ReturnsNull()
    {
        // Текущий стоп 99.2; отодвинутый кандидат 99.0 его не улучшает → обновления нет.
        var c = ProtectionSafetyPolicy.ClampTrailingStop(OrderSide.Buy, 99.2m, 99.9m, 100m, 1m);
        Assert.Null(c);
    }

    [Fact]
    public void ClampTrailing_WorseThanCurrent_ReturnsNull()
    {
        var c = ProtectionSafetyPolicy.ClampTrailingStop(OrderSide.Buy, 97m, 96m, 100m, 1m);
        Assert.Null(c);
    }

    [Fact]
    public void ClampTrailing_ShortSymmetric()
    {
        var c = ProtectionSafetyPolicy.ClampTrailingStop(OrderSide.Sell, 105m, 100.5m, 100m, 1m);
        Assert.Equal(101m, c);
        Assert.Null(ProtectionSafetyPolicy.ClampTrailingStop(OrderSide.Sell, 100.8m, 100.1m, 100m, 1m));
    }

    [Fact]
    public void ClampTrailing_NoCurrentStop_AcceptsValidCandidate()
    {
        var c = ProtectionSafetyPolicy.ClampTrailingStop(OrderSide.Buy, 0m, 97m, 100m, 1m);
        Assert.Equal(97m, c);
    }

    [Fact]
    public void ClampTrailing_WrongSide_ReturnsNull()
    {
        Assert.Null(ProtectionSafetyPolicy.ClampTrailingStop(OrderSide.Buy, 95m, 101m, 100m, 1m));
        Assert.Null(ProtectionSafetyPolicy.ClampTrailingStop(OrderSide.Sell, 105m, 99m, 100m, 1m));
    }

    // === Шлюз трейлинга ===

    [Fact]
    public void TrailGate_LiveUnconfirmed_Denied()
    {
        var g = ProtectionSafetyPolicy.EvaluateTrailGate(true, true, false, false, false, false);
        Assert.False(g.Allowed);
        Assert.Equal("oco-unconfirmed", g.Reason);
    }

    [Fact]
    public void TrailGate_Confirmed_Allowed()
    {
        var g = ProtectionSafetyPolicy.EvaluateTrailGate(true, true, false, true, true, false);
        Assert.True(g.Allowed);
    }

    [Fact]
    public void TrailGate_EntryInFlight_Denied()
    {
        var g = ProtectionSafetyPolicy.EvaluateTrailGate(true, true, false, true, true, true);
        Assert.False(g.Allowed);
        Assert.Equal("entry-in-flight", g.Reason);
    }

    [Fact]
    public void TrailGate_PaperConfirmed_Allowed()
    {
        var g = ProtectionSafetyPolicy.EvaluateTrailGate(true, true, true, true, true, false);
        Assert.True(g.Allowed);
        Assert.Equal("paper-simulated-oco", g.Reason);
    }

    [Fact]
    public void TrailGate_ExchangeDisabled_Allowed()
    {
        var g = ProtectionSafetyPolicy.EvaluateTrailGate(true, false, false, false, false, false);
        Assert.True(g.Allowed);
    }

    [Fact]
    public void TrailGate_GateDisabled_Allowed()
    {
        var g = ProtectionSafetyPolicy.EvaluateTrailGate(false, true, false, false, false, false);
        Assert.True(g.Allowed);
    }

    // === Эскалация отказов защиты ===

    [Fact]
    public void ResolveFailureMode_LegacyFalse_LocalOnly()
    {
        Assert.Equal(ProtectionFailureMode.LocalOnly,
            ProtectionSafetyPolicy.ResolveFailureMode(false, ProtectionFailureMode.EmergencyClose));
        Assert.Equal(ProtectionFailureMode.Quarantine,
            ProtectionSafetyPolicy.ResolveFailureMode(true, ProtectionFailureMode.Quarantine));
    }

    [Fact]
    public void Escalate_EmergencyClose_FirstFailure()
    {
        var d = ProtectionSafetyPolicy.EscalateProtectionFailure(1, 3, ProtectionFailureMode.EmergencyClose, false);
        Assert.Equal(ProtectionFailureAction.EmergencyClose, d.Action);
    }

    [Fact]
    public void Escalate_Quarantine_BelowThreshold_NotEscalated()
    {
        var d = ProtectionSafetyPolicy.EscalateProtectionFailure(1, 3, ProtectionFailureMode.Quarantine, false);
        Assert.Equal(ProtectionFailureAction.Quarantine, d.Action);
        Assert.False(d.Escalated);
    }

    [Fact]
    public void Escalate_Quarantine_AtThreshold_Escalated()
    {
        var d = ProtectionSafetyPolicy.EscalateProtectionFailure(3, 3, ProtectionFailureMode.Quarantine, false);
        Assert.Equal(ProtectionFailureAction.Quarantine, d.Action);
        Assert.True(d.Escalated);
    }

    [Fact]
    public void Escalate_LocalOnly_BelowThreshold_Silent()
    {
        var d = ProtectionSafetyPolicy.EscalateProtectionFailure(1, 3, ProtectionFailureMode.LocalOnly, false);
        Assert.Equal(ProtectionFailureAction.LocalOnly, d.Action);
        Assert.False(d.Escalated);
    }

    [Fact]
    public void Escalate_LocalOnly_AtThreshold_AlertOperator()
    {
        var d = ProtectionSafetyPolicy.EscalateProtectionFailure(3, 3, ProtectionFailureMode.LocalOnly, false);
        Assert.Equal(ProtectionFailureAction.AlertOperator, d.Action);
        Assert.True(d.Escalated);
    }

    [Fact]
    public void Escalate_External_AlertNotSell()
    {
        var d = ProtectionSafetyPolicy.EscalateProtectionFailure(1, 3, ProtectionFailureMode.EmergencyClose, true);
        Assert.Equal(ProtectionFailureAction.AlertOperator, d.Action);
    }

    // === Буфер гэпа stop-limit ===

    [Fact]
    public void ResolveLimitSlippage_ConfiguredSufficient()
    {
        var (s, ok, req) = ProtectionSafetyPolicy.ResolveLimitSlippage(0.003m, 0.1m, 100m);
        Assert.True(ok);
        Assert.Equal(0.003m, s);
        Assert.Equal(0.001m, req);
    }

    [Fact]
    public void ResolveLimitSlippage_RequiredLarger_Widened()
    {
        var (s, ok, _) = ProtectionSafetyPolicy.ResolveLimitSlippage(0.003m, 1.0m, 100m);
        Assert.True(ok);
        Assert.Equal(0.01m, s);
    }

    [Fact]
    public void ResolveLimitSlippage_RequiredAboveCap_Unreachable()
    {
        var (_, ok, req) = ProtectionSafetyPolicy.ResolveLimitSlippage(0.003m, 10m, 100m);
        Assert.False(ok);
        Assert.Equal(0.10m, req);
    }
}
