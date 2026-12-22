using AITradingSystem.Core.Models.Enums;

namespace AITradingSystem.Core.Models.Trading;

/// <summary>
/// Phase 8.3: защита капитала при недоступной/ненадёжной биржевой защите.
/// Наблюдение 2026-11-27 (DASH): стоп фиксированной ширины снят шумом, частичный вход оставил
/// позицию без биржевого стопа, cancel/replace крутился без защиты. Здесь — чистые правила:
/// минимальная ширина стопа, шлюз трейлинга, эскалация отказов, буфер гэпа stop-limit.
/// Wiring — в OrderExecutor/PositionMonitor/TradingEngine; тесты — ProtectionSafetyPolicyTests.
/// </summary>
public static class ProtectionSafetyPolicy
{
    /// <summary>
    /// Минимальная дистанция стопа от опорной цены: max(k·ATR, k·tick, %·price).
    /// ATR=0 (прогрев) не обнуляет ширину — остаётся процентный/tick-коридор.
    /// percentOfPrice — в процентах (0.2 = 0.2%), как Trading:TrailingReplaceMinStepPercent.
    /// </summary>
    public static decimal MinStopDistance(
        decimal referencePrice, decimal atrAbsolute, decimal tickSize,
        double atrMultiplier, int tickMultiplier, decimal percentOfPrice)
    {
        if (referencePrice <= 0m) return 0m;
        var atrFloor = Math.Max(0m, atrAbsolute) * (decimal)Math.Max(0d, atrMultiplier);
        var tickFloor = Math.Max(0m, tickSize) * Math.Max(0, tickMultiplier);
        var percentFloor = referencePrice * Math.Max(0m, percentOfPrice) / 100m;
        return Math.Max(atrFloor, Math.Max(tickFloor, percentFloor));
    }

    /// <summary>
    /// Начальный стоп: кандидат ближе минимальной ширины к входу (или не на убыточной стороне)
    /// расширяется до минимальной дистанции. Направление всегда убыточной стороны входа.
    /// </summary>
    public static decimal WidenInitialStop(OrderSide side, decimal entryPrice, decimal candidateStop, decimal minDistance)
    {
        if (entryPrice <= 0m) return candidateStop;
        var floorStop = side == OrderSide.Buy ? entryPrice - minDistance : entryPrice + minDistance;
        if (side == OrderSide.Buy)
            return candidateStop <= 0m || candidateStop > floorStop ? floorStop : candidateStop;
        return candidateStop <= 0m || candidateStop < floorStop ? floorStop : candidateStop;
    }

    /// <summary>
    /// Трейлинг: кандидат обязан улучшать текущий стоп и оставаться не ближе minDistance
    /// от опорной цены. Слишком близкий кандидат отодвигается на минимальную дистанцию;
    /// если после отодвигания он уже не улучшает текущий стоп — обновления нет (null).
    /// </summary>
    public static decimal? ClampTrailingStop(
        OrderSide side, decimal currentStop, decimal candidateStop, decimal referencePrice, decimal minDistance)
    {
        if (candidateStop <= 0m || referencePrice <= 0m) return null;

        var isLong = side == OrderSide.Buy;
        if (isLong && candidateStop >= referencePrice) return null;
        if (!isLong && candidateStop <= referencePrice) return null;

        var distance = isLong ? referencePrice - candidateStop : candidateStop - referencePrice;
        var clamped = candidateStop;
        if (distance < minDistance)
            clamped = isLong ? referencePrice - minDistance : referencePrice + minDistance;

        if (isLong && clamped >= referencePrice) return null;
        if (!isLong && clamped <= referencePrice) return null;

        if (currentStop > 0m)
        {
            var improves = isLong ? clamped > currentStop : clamped < currentStop;
            if (!improves) return null;
        }
        return clamped;
    }

    public readonly record struct TrailGateDecision(bool Allowed, string Reason);

    /// <summary>
    /// Трейлинг активируется только после подтверждённой защиты (OCO на бирже / симуляция в paper)
    /// и полного входа: подтягивать стоп при частичном входе без OCO — «защита, которая выглядит работающей».
    /// Осознанный отказ ExchangeProtectionEnabled=false и выключенный флаг шлюза — явные исключения.
    /// </summary>
    public static TrailGateDecision EvaluateTrailGate(
        bool gateEnabled, bool exchangeProtectionEnabled, bool paperMode,
        bool protectionConfirmed, bool hasProtection, bool entryInFlight)
    {
        if (!gateEnabled) return new(true, "gate-disabled");
        if (!exchangeProtectionEnabled) return new(true, "exchange-protection-disabled");
        if (entryInFlight) return new(false, "entry-in-flight");
        if (paperMode)
            return protectionConfirmed && hasProtection
                ? new(true, "paper-simulated-oco")
                : new(false, "paper-protection-missing");
        return protectionConfirmed && hasProtection
            ? new(true, "oco-confirmed")
            : new(false, "oco-unconfirmed");
    }

    /// <summary>
    /// Эффективный режим реакции на отказ защиты: ClosePositionIfProtectionFails=false —
    /// осознанный local-only (legacy-совместимость), иначе — настроенный режим.
    /// </summary>
    public static ProtectionFailureMode ResolveFailureMode(bool closeIfProtectionFails, ProtectionFailureMode configured) =>
        closeIfProtectionFails ? configured : ProtectionFailureMode.LocalOnly;

    public readonly record struct FailureDecision(ProtectionFailureAction Action, bool Escalated, string Reason);

    /// <summary>
    /// Эскалация последовательных отказов постановки защиты. EmergencyClose действует с первого
    /// отказа («нет защиты → нет позиции»); Quarantine сразу ставит входы символа на паузу и
    /// эскалирует алерт после escalationAttempts; LocalOnly до порога молчит, после — зовёт оператора.
    /// External AlertNotSell никогда не продаёт чужой актив автоматически.
    /// </summary>
    public static FailureDecision EscalateProtectionFailure(
        int consecutiveFailures, int escalationAttempts, ProtectionFailureMode effectiveMode, bool externalAlertNotSell)
    {
        var failures = Math.Max(1, consecutiveFailures);
        var threshold = Math.Max(1, escalationAttempts);
        var escalated = failures >= threshold;

        if (externalAlertNotSell)
            return new(ProtectionFailureAction.AlertOperator, escalated, "external-alert-not-sell");

        return effectiveMode switch
        {
            ProtectionFailureMode.EmergencyClose => new(ProtectionFailureAction.EmergencyClose, escalated, "emergency-close-mode"),
            ProtectionFailureMode.Quarantine => new(ProtectionFailureAction.Quarantine, escalated,
                escalated ? $"quarantine-mode, failures {failures} >= {threshold}" : "quarantine-mode"),
            _ => escalated
                ? new(ProtectionFailureAction.AlertOperator, true, $"local-only, failures {failures} >= {threshold}")
                : new(ProtectionFailureAction.LocalOnly, false, "local-only-mode")
        };
    }

    /// <summary>
    /// Лимитный буфер стоп-ноги против гэпа через stop-limit: берём максимум из настроенного
    /// slippage и требуемого буфера (StopGapPolicy). Если требуемый буфер больше биржевого
    /// потолка (5%), stop-limit небезопасен — защиту ставить нельзя, вызывающий эскалирует.
    /// </summary>
    public static (decimal Slippage, bool Reachable, decimal RequiredSlippage) ResolveLimitSlippage(
        decimal configuredSlippage, decimal requiredBuffer, decimal stopTrigger, decimal cap = 0.05m)
    {
        var configured = Math.Clamp(configuredSlippage, 0m, cap);
        if (stopTrigger <= 0m || requiredBuffer <= 0m)
            return (configured, true, 0m);
        var required = requiredBuffer / stopTrigger;
        var effective = Math.Max(configured, required);
        return effective > cap ? (cap, false, required) : (effective, true, required);
    }
}

/// <summary>Phase 8.3: реакция на отказ постановки биржевой защиты (исполняется PositionMonitor/движком).</summary>
public enum ProtectionFailureAction
{
    /// <summary>Продолжать попытки с интервалом (отказы ниже порога).</summary>
    Retry,
    /// <summary>Закрыть позицию market'ом один раз («нет защиты → нет позиции»).</summary>
    EmergencyClose,
    /// <summary>Пауза входов по символу + алерт оператору; позиция живёт с локальным SL.</summary>
    Quarantine,
    /// <summary>Алерт оператору без автоматической продажи (external AlertNotSell / достигнут порог).</summary>
    AlertOperator,
    /// <summary>Осознанный local-only без эскалации (ниже порога).</summary>
    LocalOnly
}
