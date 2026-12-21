using System;

namespace AITradingSystem.Core.Models.Trading;

/// <summary>
/// Phase 7 + 7.1 (шаг 23): бюджет и роль LLM по ФАКТУ, а не по ожиданию.
/// Наблюдение 06–07.12: бюджет ~10 с, генерация 14B Q4 на RX590 ≫ 10 с → 6/6 cancelled,
/// verdict не получен ни разу, польза нулевая при полной ресурсной цене (~9 ГБ WS).
/// Политика чистая и тестируемая: рекомендует бюджет, роль и решает, что считать пользой.
/// </summary>
public static class LlmRolePolicy
{
    /// <summary>Минимум парных наблюдений, прежде чем судить о пользе роли.</summary>
    public const int MinSamplesForUtility = 30;

    /// <summary>
    /// Бюджет ≥ наблюдаемой генерации. На малой выборке опираемся на max, дальше — на p90.
    /// Никогда не уменьшаем операторский бюджет ниже настроенного.
    /// </summary>
    public static int RecommendBudgetSeconds(int configuredSeconds, double p90Ms, double maxMs, int samples,
        double safetyFactor = 1.3, int capSeconds = 120)
    {
        if (samples <= 0) return Math.Max(1, configuredSeconds);
        var basis = samples < 8 ? Math.Max(p90Ms, maxMs) : p90Ms;
        if (basis <= 0) return Math.Max(1, configuredSeconds);
        var factor = safetyFactor <= 0 ? 1.3 : safetyFactor;
        var recommended = (int)Math.Ceiling(basis * factor / 1000.0);
        return Math.Clamp(Math.Max(configuredSeconds, recommended), 1, Math.Max(1, capSeconds));
    }

    /// <summary>
    /// Роль по факту: слабое железо без измеренной пользы → WeakHardwareRole (Off по умолчанию);
    /// систематические отмены → бюджет/роль пересматриваются; avoidedR ≤ falseVetoCost на
    /// достаточной выборке → Explainer (роль сжимается, вход не блокируется model-мнением).
    /// </summary>
    public static (string Role, string Reason) RecommendRole(
        string configuredRole, bool weakHardware, string weakHardwareRole,
        int pairedSamples, int cancelled, int total, double avoidedR, double falseVetoCostR)
    {
        if (total > 0 && cancelled * 2 > total)
            return (weakHardware ? weakHardwareRole : configuredRole,
                $"больше половины вызовов отменено ({cancelled}/{total}) — бюджет не покрывает генерацию");

        if (weakHardware && pairedSamples < MinSamplesForUtility)
            return (weakHardwareRole,
                $"слабое железо, польза не измерена (парных наблюдений {pairedSamples} < {MinSamplesForUtility}) — цена не платится за нулевую пользу");

        if (pairedSamples >= MinSamplesForUtility && avoidedR <= falseVetoCostR)
            return ("Explainer",
                $"avoided_R={avoidedR:F2} ≤ false_veto_cost_R={falseVetoCostR:F2} на {pairedSamples} наблюдениях — роль сжимается до объяснения");

        return (configuredRole, "роль оставлена по конфигурации");
    }

    /// <summary>
    /// Что считать пользой veto: только реальные кандидаты на вход. Hold и отказы
    /// liquidity/data-гейтов НЕ являются veto-blocked trades (наблюдение 29.11 и 06–07.12).
    /// </summary>
    public static bool CountsForUtility(string? engineAction, string? gateRejectReason)
    {
        if (string.IsNullOrWhiteSpace(engineAction)) return false;
        if (engineAction.Equals("Hold", StringComparison.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrWhiteSpace(gateRejectReason)) return true;
        var r = gateRejectReason.ToLowerInvariant();
        return !(r.Contains("liquidity") || r.Contains("data") || r.Contains("freshness") || r.Contains("stale"));
    }
}
