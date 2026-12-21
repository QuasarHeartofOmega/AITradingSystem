using System;
using System.Collections.Generic;
using System.Globalization;

namespace AITradingSystem.Core.Models.Trading;

/// <summary>Факты качества входа: перерастяжение, расхождение объёма, маржинальная зона.</summary>
public readonly record struct EntryQuality(
    double DistanceToEma20Atr,
    double DistanceToEma50Atr,
    double RangePosition,
    bool Overextended,
    bool VolumeDivergence,
    bool MarginalZone,
    string Reason)
{
    /// <summary>Факты для EngineScore/бакета — не только текст в логе.</summary>
    public IReadOnlyList<string> Facts
    {
        get
        {
            var list = new List<string>
            {
                "dist_ema20_atr=" + DistanceToEma20Atr.ToString("F2", CultureInfo.InvariantCulture),
                "dist_ema50_atr=" + DistanceToEma50Atr.ToString("F2", CultureInfo.InvariantCulture),
                "range_pos=" + RangePosition.ToString("F2", CultureInfo.InvariantCulture)
            };
            if (Overextended) list.Add("overextended");
            if (VolumeDivergence) list.Add("volume_divergence");
            if (MarginalZone) list.Add("marginal_prior");
            return list;
        }
    }
}

/// <summary>
/// Phase 8.4: качество входа. Наблюдение 27.11 (DASH): score 0.51 при prior 0.56 и пороге 0.55
/// (запас 0.01), OBV против тренда, вход по закрытой свече после импульса — локальный максимум.
/// Политика считает перерастяжение в ATR, расхождение объёма и маржинальную зону prior−threshold.
/// Чистая и тестируемая; изменения фильтров валидируются через Phase 4/5, а не числом сделок.
/// </summary>
public static class EntryQualityPolicy
{
    public const double DefaultMaxEma20Atr = 2.5;
    public const double DefaultMarginalDelta = 0.02;

    /// <summary>
    /// sideSign: +1 long, −1 short. rangePosition из BollingerPosition [-1;1] → [0;1].
    /// ATR ≤ 0 (прогрев/нулевая волатильность) → расстояния не считаются, вход не блокируется.
    /// </summary>
    public static EntryQuality Evaluate(
        decimal price, decimal ema20, decimal ema50, decimal atrAbsolute,
        decimal bollingerPosition, decimal obvTrend, int sideSign,
        double prior, double threshold,
        double maxEma20Atr = DefaultMaxEma20Atr, double marginalDelta = DefaultMarginalDelta)
    {
        var atr = (double)atrAbsolute;
        var d20 = atr > 0 ? (double)(price - ema20) / atr : 0d;
        var d50 = atr > 0 ? (double)(price - ema50) / atr : 0d;
        var range = Math.Clamp(((double)bollingerPosition + 1d) / 2d, 0d, 1d);

        // Перерастяжение считаем В СТОРОНУ сделки: long высоко над EMA20, short низко под ней.
        var directional = sideSign >= 0 ? d20 : -d20;
        var overextended = atr > 0 && directional > Math.Max(0.1, maxEma20Atr);

        // Расхождение объёма: OBV против направления сделки.
        var divergence = sideSign >= 0 ? obvTrend < 0m : obvTrend > 0m;

        var margin = prior - threshold;
        var marginal = margin >= 0 && margin < Math.Max(0d, marginalDelta);

        var reason = overextended
            ? $"цена в {directional:F2} ATR от EMA20 в сторону сделки (> {maxEma20Atr:F2}) — вход на излёте импульса"
            : divergence ? "OBV против направления сделки"
            : marginal ? $"prior превышает порог лишь на {margin:F3} — маржинальная зона"
            : "качество входа в норме";

        return new EntryQuality(d20, d50, range, overextended, divergence, marginal, reason);
    }

    /// <summary>
    /// Режим входа: skip при перерастяжении (если блокировка включена), maker-only на откате
    /// при расхождении объёма, иначе обычный. Догоняющий market после перерастяжения запрещён.
    /// </summary>
    public static string DecideEntryMode(EntryQuality quality, bool blockEnabled)
    {
        if (quality.Overextended) return blockEnabled ? "skip" : "maker-only";
        if (quality.VolumeDivergence) return "maker-only";
        return "normal";
    }
}
