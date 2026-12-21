using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AITradingSystem.Core.Models.Trading;

/// <summary>
/// Phase 8.2: бакет издержек исполнения size×depth×vol×spread. Ключ квантуется, чтобы
/// редкие комбинации не рождали buckets из одного наблюдения.
/// </summary>
public readonly record struct ExecutionCostBucket(string Size, string Depth, string Vol, string Spread)
{
    public string Key => $"{Size}|{Depth}|{Vol}|{Spread}";

    public static ExecutionCostBucket From(decimal notionalQuote, decimal depthQuote, double atrPercent, double spreadBps)
    {
        static string Band(decimal v, decimal[] edges, string[] names)
        {
            for (var i = 0; i < edges.Length; i++) if (v <= edges[i]) return names[i];
            return names[^1];
        }
        var size = Band(notionalQuote, new[] { 100m, 500m, 2000m }, new[] { "xs", "s", "m", "l" });
        var depth = Band(depthQuote, new[] { 500m, 5000m, 50000m }, new[] { "thin", "ok", "deep", "huge" });
        var vol = atrPercent <= 0.5 ? "low" : atrPercent <= 1.5 ? "mid" : "high";
        var spread = spreadBps <= 5 ? "tight" : spreadBps <= 15 ? "normal" : spreadBps <= 40 ? "wide" : "hostile";
        return new ExecutionCostBucket(size, depth, vol, spread);
    }
}

/// <summary>Наблюдение maker-fill: arrival mid, цена исполнения, mid после горизонта.</summary>
public readonly record struct ExecutionObservation(
    bool IsBuy, decimal ArrivalMid, decimal FillPrice, decimal? MidAfter, decimal InitialRiskQuote, bool Filled);

/// <summary>
/// Phase 8.2: формулы издержек. adverse_selection_R = side_sign·(mid_after − fill)/risk,
/// slippage_vs_arrival = side_sign·(fill − arrival_mid)/risk. Положительный adverse = рынок
/// ушёл против нас после филла (нас выбрали «не в свою сторону»).
/// </summary>
public static class AdverseSelectionPolicy
{
    public const int BadFillStreakForPause = 5;
    public const double BadFillAdverseR = 0.25;

    public static double SideSign(bool isBuy) => isBuy ? 1d : -1d;

    public static double? SlippageVsArrivalR(ExecutionObservation o)
    {
        if (o.InitialRiskQuote <= 0m || o.ArrivalMid <= 0m) return null;
        return SideSign(o.IsBuy) * (double)((o.FillPrice - o.ArrivalMid) / o.InitialRiskQuote);
    }

    public static double? AdverseSelectionR(ExecutionObservation o)
    {
        if (o.InitialRiskQuote <= 0m || o.MidAfter is not { } mid || mid <= 0m) return null;
        // Для long плохо, когда mid ПОСЛЕ филла ниже цены входа → знак инвертирован к формуле плана:
        // план задаёт side_sign·(mid_after − fill)/risk, где плюс = рынок пошёл в нашу сторону.
        return SideSign(o.IsBuy) * (double)((mid - o.FillPrice) / o.InitialRiskQuote);
    }

    /// <summary>Серия плохих филлов: подряд adverse хуже порога → пауза символа/режима.</summary>
    public static bool ShouldPause(IEnumerable<double> recentAdverseR)
    {
        var streak = 0;
        foreach (var v in recentAdverseR)
        {
            if (v < -BadFillAdverseR) streak++;
            else streak = 0;
            if (streak >= BadFillStreakForPause) return true;
        }
        return false;
    }
}

/// <summary>Агрегат бакета: fill_probability, ожидаемое проскальзывание и adverse selection.</summary>
public sealed record ExecutionCostStats(int Submitted, int Filled, int Measured, double SumSlippageR, double SumAdverseR)
{
    public double FillProbability => Submitted > 0 ? (double)Filled / Submitted : 0d;
    public double ExpectedSlippageR => Measured > 0 ? SumSlippageR / Measured : 0d;
    public double ExpectedAdverseR => Measured > 0 ? SumAdverseR / Measured : 0d;
    /// <summary>Ожидаемые издержки исполнения в R (проскальзывание + неблагоприятный отбор).</summary>
    public double ExpectedCostR => Math.Max(0d, ExpectedSlippageR) + Math.Max(0d, -ExpectedAdverseR);
}

/// <summary>
/// Phase 8.2: таблица издержек по бакетам с сжатием к глобальной оценке на малой выборке.
/// EdgeGate/EV должны использовать ожидаемые издержки исполнения, а не только комиссию.
/// </summary>
public sealed class ExecutionCostTable
{
    public const int MinBucketSamples = 8;
    private readonly ConcurrentDictionary<string, ExecutionCostStats> _buckets = new(StringComparer.Ordinal);
    private ExecutionCostStats _global = new(0, 0, 0, 0, 0);
    private readonly object _gate = new();

    public void Record(ExecutionCostBucket bucket, bool filled, double? slippageR, double? adverseR)
    {
        lock (_gate)
        {
            _global = Add(_global, filled, slippageR, adverseR);
            var key = bucket.Key;
            _buckets[key] = Add(_buckets.TryGetValue(key, out var s) ? s : new ExecutionCostStats(0, 0, 0, 0, 0), filled, slippageR, adverseR);
        }
    }

    private static ExecutionCostStats Add(ExecutionCostStats s, bool filled, double? slip, double? adv)
    {
        var measured = s.Measured + (slip.HasValue && adv.HasValue ? 1 : 0);
        return s with
        {
            Submitted = s.Submitted + 1,
            Filled = s.Filled + (filled ? 1 : 0),
            Measured = measured,
            SumSlippageR = s.SumSlippageR + (slip ?? 0d),
            SumAdverseR = s.SumAdverseR + (adv ?? 0d)
        };
    }

    /// <summary>Оценка бакета: на малой выборке сжимаем к глобальной (иначе один филл решает всё).</summary>
    public ExecutionCostStats Estimate(ExecutionCostBucket bucket)
    {
        lock (_gate)
        {
            if (!_buckets.TryGetValue(bucket.Key, out var s) || s.Measured == 0) return _global;
            if (s.Measured >= MinBucketSamples) return s;
            var w = (double)s.Measured / MinBucketSamples;
            return new ExecutionCostStats(
                s.Submitted, s.Filled, s.Measured,
                s.SumSlippageR + (_global.ExpectedSlippageR * (MinBucketSamples - s.Measured)),
                s.SumAdverseR + (_global.ExpectedAdverseR * (MinBucketSamples - s.Measured)))
                with { Measured = MinBucketSamples, Submitted = Math.Max(s.Submitted, 1), Filled = (int)Math.Round(s.FillProbability * Math.Max(s.Submitted, 1) * w + _global.FillProbability * Math.Max(s.Submitted, 1) * (1 - w)) };
        }
    }

    public IReadOnlyDictionary<string, ExecutionCostStats> Snapshot()
    {
        lock (_gate) return new Dictionary<string, ExecutionCostStats>(_buckets);
    }

    public string Describe(ExecutionCostBucket bucket)
    {
        var e = Estimate(bucket);
        return string.Format(CultureInfo.InvariantCulture,
            "bucket={0} fill_p={1:F2} exp_slippage_R={2:F3} exp_adverse_R={3:F3} exp_cost_R={4:F3} samples={5}",
            bucket.Key, e.FillProbability, e.ExpectedSlippageR, e.ExpectedAdverseR, e.ExpectedCostR, e.Measured);
    }
}
