namespace AITradingSystem.Common.Logging;

/// <summary>
/// Blocker 11 / Phase 2.6: телеметрия исходов инференса, включая ОТМЕНЁННЫЕ.
/// В логах 06–07.12 Shadow дал 6/6 cancelled, но inference_samples=0: отменённые запросы
/// не попадали ни в счётчики, ни в перцентили, и «цена/польза» роли была неизмерима.
/// Источник — единственная точка AiLog.Inference (пишется всегда, независимо от LogPrompts).
/// </summary>
public static class AiInferenceTelemetry
{
    public const int Window = 512;
    private static readonly object Gate = new();
    private static readonly Queue<double> CancelledMs = new();
    private static double _queueMaxMs;

    public static long Total { get; private set; }
    public static long Succeeded { get; private set; }
    public static long Cancelled { get; private set; }
    public static long Failed { get; private set; }

    /// <summary>Момент первого завершённого инференса (любой исход, в т.ч. cancelled).</summary>
    public static DateTime? FirstFinishedUtc { get; private set; }

    public readonly record struct Snapshot(
        long Total, long Succeeded, long Cancelled, long Failed,
        int CancelledSamples, double CancelledP50Ms, double CancelledP90Ms, double CancelledMaxMs,
        double QueueMaxMs, DateTime? FirstFinishedUtc);

    public static void Record(string? outcome, double elapsedMs, double queueWaitMs, int attempts)
    {
        var o = outcome ?? string.Empty;
        lock (Gate)
        {
            Total++;
            if (o.StartsWith("signal:", StringComparison.OrdinalIgnoreCase)) Succeeded++;
            else if (o.Contains("cancel", StringComparison.OrdinalIgnoreCase))
            {
                Cancelled++;
                CancelledMs.Enqueue(Math.Max(0d, elapsedMs));
                while (CancelledMs.Count > Window) CancelledMs.Dequeue();
            }
            else Failed++;
            if (queueWaitMs > _queueMaxMs) _queueMaxMs = queueWaitMs;
            FirstFinishedUtc ??= DateTime.UtcNow;
        }
    }

    public static Snapshot GetSnapshot()
    {
        lock (Gate)
        {
            var arr = CancelledMs.ToArray();
            Array.Sort(arr);
            return new Snapshot(Total, Succeeded, Cancelled, Failed, arr.Length,
                Percentile(arr, 0.50), Percentile(arr, 0.90), arr.Length > 0 ? arr[^1] : 0d,
                _queueMaxMs, FirstFinishedUtc);
        }
    }

    /// <summary>Сброс окна (юнит-тесты/новый прогон).</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            CancelledMs.Clear();
            Total = Succeeded = Cancelled = Failed = 0;
            _queueMaxMs = 0;
            FirstFinishedUtc = null;
        }
    }

    internal static double Percentile(double[] sorted, double q)
    {
        if (sorted.Length == 0) return 0;
        if (sorted.Length == 1) return sorted[0];
        var pos = Math.Clamp(q, 0, 1) * (sorted.Length - 1);
        var lo = (int)Math.Floor(pos);
        var hi = Math.Min(lo + 1, sorted.Length - 1);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }
}
