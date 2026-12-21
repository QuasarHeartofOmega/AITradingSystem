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

    /// <summary>
    /// Blocker 11: ожидание нативного плато, опубликованное при планировании загрузки модели.
    /// Веса резидентны уже после прогрева, поэтому ступень НА ПЕРВОМ ИНФЕРЕНСЕ — это KV +
    /// compute/staging, а не веса. Всё, что сверх ожидания, — неатрибутированный остаток
    /// (нативные арены llama.cpp / Vulkan staging), кандидат на отдельную инструментацию.
    /// </summary>
    public readonly record struct MemoryExpectation(
        double WeightsMb, double KvMb, double ComputeMb, int Ctx, int Batch, string KvType, bool FlashAttention)
    {
        public double ExpectedInferenceStepMb => KvMb + ComputeMb;
        public double ExpectedTotalMb => WeightsMb + KvMb + ComputeMb;
    }

    private static MemoryExpectation? _memoryExpectation;

    public static void SetMemoryExpectation(double weightsMb, double kvMb, double computeMb,
        int ctx, int batch, string kvType, bool flashAttention)
    {
        lock (Gate)
        {
            _memoryExpectation = new MemoryExpectation(weightsMb, kvMb, computeMb, ctx, batch, kvType ?? "F16", flashAttention);
        }
    }

    public static MemoryExpectation? GetMemoryExpectation()
    {
        lock (Gate) { return _memoryExpectation; }
    }

    /// <summary>Результат сверки ожидания с наблюдаемой ступенью working set.</summary>
    public readonly record struct MemoryAttribution(
        double ExpectedStepMb, double ObservedStepMb, double UnattributedMb, double CoveragePercent)
    {
        public string Summary() =>
            string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "expected_step_mb={0:F1} observed_step_mb={1:F1} unattributed_mb={2:F1} coverage_pct={3:F0}",
                ExpectedStepMb, ObservedStepMb, UnattributedMb, CoveragePercent);
    }

    /// <summary>Чистая сверка: сколько ступени объясняется KV/compute, сколько — нет.</summary>
    public static MemoryAttribution ComputeAttribution(double expectedStepMb, double observedStepMb)
    {
        var expected = Math.Max(0d, expectedStepMb);
        var observed = Math.Max(0d, observedStepMb);
        var unattributed = Math.Max(0d, observed - expected);
        var coverage = observed > 0d ? Math.Min(100d, expected / observed * 100d) : 0d;
        return new MemoryAttribution(expected, observed, unattributed, coverage);
    }

    /// <summary>
    /// Blocker 11: ИЗМЕРЕННЫЕ фазы нативных аллокаций при загрузке (до/после весов и
    /// до/после создания контекста). Дополняют ожидание из GGUF фактом: сколько реально
    /// заняли веса и сколько — контекст (KV + compute-буферы) ещё до первого инференса.
    /// </summary>
    public readonly record struct MeasuredLoadPhases(
        double WeightsWorkingSetMb, double WeightsPrivateMb,
        double ContextWorkingSetMb, double ContextPrivateMb,
        int Ctx, int GpuLayers, string KvType)
    {
        public double LoadWorkingSetMb => WeightsWorkingSetMb + ContextWorkingSetMb;
        public double LoadPrivateMb => WeightsPrivateMb + ContextPrivateMb;
    }

    private static MeasuredLoadPhases? _measuredPhases;

    public static void SetMeasuredLoadPhases(double weightsWsMb, double weightsPrivateMb,
        double contextWsMb, double contextPrivateMb, int ctx, int gpuLayers, string kvType)
    {
        lock (Gate)
        {
            _measuredPhases = new MeasuredLoadPhases(weightsWsMb, weightsPrivateMb, contextWsMb, contextPrivateMb,
                ctx, gpuLayers, kvType ?? "F16");
        }
    }

    public static MeasuredLoadPhases? GetMeasuredLoadPhases()
    {
        lock (Gate) { return _measuredPhases; }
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
            _memoryExpectation = null;
            _measuredPhases = null;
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
