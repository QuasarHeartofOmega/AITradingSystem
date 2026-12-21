using System.Diagnostics;
using System.Globalization;
using AITradingSystem.Common.Configuration;
using AITradingSystem.Common.Diagnostics;
using AITradingSystem.Common.Logging;
using AITradingSystem.Services.AI;
using Microsoft.Extensions.Logging;

namespace AITradingSystem.Services.Monitoring;

/// <summary>
/// Phase 3.1 / 10: телеметрия ресурсов и живости цикла для soak.
///
/// В логах 28–29.11 не было ни метрик памяти, ни перцентилей инференса, ни heartbeat итераций:
/// «нет решений» нельзя было отличить от «процесс завис», а рост памяти — от разового пика.
/// Сервис пишет одну строку RESOURCE-HEARTBEAT в системный канал каждые
/// <see cref="TradingConfig.ResourceHeartbeatSeconds"/> секунд и поднимает три алерта:
///   • LOOP-HEARTBEAT-MISSING — движок Running, но итераций цикла нет дольше порога;
///   • MEMORY-GROWTH — устойчивый тренд working set выше порога МБ/час;
///   • INFERENCE-P90-HIGH — p90 latency инференса выше заданного порога.
///
/// Алерты дедуплицируются с эскалацией (<see cref="LogGate.PassAlert"/>) и уходят в Telegram
/// один раз на ступень, а не каждый heartbeat. Автоматического перезапуска здесь нет:
/// контролируемый restart — отдельная задача Phase 10, и он не должен срабатывать по метрике.
/// </summary>
public sealed class ResourceHeartbeatService : IDisposable
{
    private readonly TradingConfig _config;
    private readonly MetricsCollector _metrics;
    private readonly TelegramAlertService _telegram;
    private readonly ILogger<ResourceHeartbeatService> _logger;

    private readonly List<(DateTime AtUtc, double WorkingSetMb)> _memorySamples = new();
    private readonly object _sampleLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private double _baselineWorkingSetMb;
    /// <summary>Warmup-fix: момент завершения прогрева, для которого уже сброшен memory-baseline.</summary>
    private DateTime? _baselineResetForWarmupUtc;
    /// <summary>Blocker 11: момент первого завершённого инференса, для которого сброшен baseline.</summary>
    private DateTime? _baselineResetForFirstInferenceUtc;
    private double _lastWorkingSetMb;
    private double _lastHeapMb;
    private double _lastPrivateMb;

    /// <summary>Окно тренда памяти: не меньше 10 минут, иначе тренд — это шум GC.</summary>
    private static readonly TimeSpan TrendWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan TrendMinSpan = TimeSpan.FromMinutes(10);

    public ResourceHeartbeatService(
        TradingConfig config,
        MetricsCollector metrics,
        TelegramAlertService telegram,
        ILogger<ResourceHeartbeatService> logger)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _telegram = telegram ?? throw new ArgumentNullException(nameof(telegram));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Запустить heartbeat (идемпотентно). Вызывается на старте хоста, не кнопки торговли.</summary>
    public void Start()
    {
        if (_config.ResourceHeartbeatSeconds <= 0)
        {
            TradeLog.Info("RESOURCE-HEARTBEAT-OFF", null, "телеметрия ресурсов выключена конфигом");
            return;
        }

        if (_cts != null) return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(() => RunAsync(token), token);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, _config.ResourceHeartbeatSeconds));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, ct);
                Emit();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Телеметрия не имеет права уронить процесс или замолчать навсегда.
                _logger.LogWarning(ex, "RESOURCE-HEARTBEAT: сбой сбора метрик ресурсов");
            }
        }
    }

    /// <summary>Один снимок ресурсов + проверка порогов. Внутренняя видимость для юнит-тестов.</summary>
    internal void Emit()
    {
        var now = DateTime.UtcNow;
        using var process = Process.GetCurrentProcess();
        process.Refresh();

        var workingSetMb = process.WorkingSet64 / 1048576d;
        var privateMb = process.PrivateMemorySize64 / 1048576d;
        var heapMb = GC.GetTotalMemory(forceFullCollection: false) / 1048576d;
        var uptime = now - BuildInfo.ProcessStartUtc;

        // Warmup-fix: после завершения фоновой загрузки модели сбрасываем memory-baseline и окно
        // регрессии — скачок working set при загрузке GGUF (6+ ГБ) не является утечкой и не должен
        // ловиться трендом (лог 04.12: MEMORY-GROWTH 28692 МБ/ч на загрузке, стационарный тренд плоский).
        var warmupCompleted = _metrics.ModelWarmupCompletedUtc;
        if (warmupCompleted.HasValue && _baselineResetForWarmupUtc != warmupCompleted)
        {
            lock (_sampleLock)
            {
                _memorySamples.Clear();
                _baselineWorkingSetMb = workingSetMb;
            }
            _baselineResetForWarmupUtc = warmupCompleted;
            TradeLog.Info("MEMORY-BASELINE-RESET", null,
                $"ws_baseline_mb={LogOptions.N(workingSetMb, "F1")} reason=model-warmup-complete — окно тренда памяти начато заново после прогрева");
        }

        // Blocker 11: ступень working set на первом инференсе (KV/compute-буферы llama.cpp,
        // Vulkan staging) — разовая аллокация, а не утечка. Атрибутируем её и начинаем окно
        // тренда заново, иначе 988 MEMORY-GROWTH за 42.8 ч не отличают ступень от утечки.
        var ai = AiInferenceTelemetry.GetSnapshot();
        var firstInference = ai.FirstFinishedUtc;
        if (firstInference.HasValue && _baselineResetForFirstInferenceUtc != firstInference)
        {
            var before = _lastWorkingSetMb > 0 ? _lastWorkingSetMb : workingSetMb;
            lock (_sampleLock)
            {
                _memorySamples.Clear();
                _baselineWorkingSetMb = workingSetMb;
            }
            _baselineResetForFirstInferenceUtc = firstInference;
            TradeLog.Info("MEMORY-STEP-ATTRIBUTION", null,
                $"ws_before_mb={LogOptions.N(before, "F1")} ws_after_mb={LogOptions.N(workingSetMb, "F1")} " +
                $"step_mb={LogOptions.N(workingSetMb - before, "F1")} gc_heap_step_mb={LogOptions.N(heapMb - _lastHeapMb, "F1")} " +
                $"private_step_mb={LogOptions.N(privateMb - _lastPrivateMb, "F1")} inference_total={ai.Total} " +
                $"inference_cancelled={ai.Cancelled} reason=first-inference — ожидаемая ступень: веса + KV ctx + " +
                "compute/staging-буферы; плато после неё нормально, тренд считается от нового baseline");
            TradeLog.Info("MEMORY-BASELINE-RESET", null,
                $"ws_baseline_mb={LogOptions.N(workingSetMb, "F1")} reason=first-inference-complete — окно тренда памяти начато заново");

            // Blocker 11 (шаг 21): сверка наблюдаемой ступени с ожиданием из GGUF-метаданных.
            // Веса уже резидентны после прогрева, поэтому ожидаем KV + compute; всё сверх —
            // неатрибутированный остаток (нативные арены llama.cpp / Vulkan staging).
            var expectation = AiInferenceTelemetry.GetMemoryExpectation();
            if (expectation.HasValue)
            {
                var e = expectation.Value;
                var attribution = AiInferenceTelemetry.ComputeAttribution(e.ExpectedInferenceStepMb, workingSetMb - before);
                TradeLog.Info("MEMORY-ATTRIBUTION", null,
                    $"{attribution.Summary()} weights_mb={LogOptions.N(e.WeightsMb, "F1")} kv_mb={LogOptions.N(e.KvMb, "F1")} " +
                    $"compute_mb={LogOptions.N(e.ComputeMb, "F1")} expected_total_mb={LogOptions.N(e.ExpectedTotalMb, "F1")} " +
                    $"ctx={e.Ctx} batch={e.Batch} kv_type={e.KvType} fa={e.FlashAttention} — неатрибутированный остаток " +
                    "вне управляемой кучи: нативные арены llama.cpp / Vulkan staging (кандидат на прямую инструментацию)");
            }
            else
            {
                TradeLog.Warn("MEMORY-ATTRIBUTION", null,
                    "ожидание плато не опубликовано (GGUF-метаданные недоступны) — ступень не атрибутирована");
            }

            // Blocker 11: измеренные фазы загрузки + ступень первого инференса = полное плато.
            var measured = AiInferenceTelemetry.GetMeasuredLoadPhases();
            if (measured.HasValue)
            {
                var mp = measured.Value;
                var inferenceStepMb = Math.Max(0d, workingSetMb - before);
                TradeLog.Info("MEMORY-PLATEAU", null,
                    $"weights_ws_mb={LogOptions.N(mp.WeightsWorkingSetMb, "F1")} context_ws_mb={LogOptions.N(mp.ContextWorkingSetMb, "F1")} " +
                    $"inference_step_mb={LogOptions.N(inferenceStepMb, "F1")} plateau_total_mb={LogOptions.N(mp.LoadWorkingSetMb + inferenceStepMb, "F1")} " +
                    $"weights_private_mb={LogOptions.N(mp.WeightsPrivateMb, "F1")} context_private_mb={LogOptions.N(mp.ContextPrivateMb, "F1")} " +
                    $"ws_now_mb={LogOptions.N(workingSetMb, "F1")} ctx={mp.Ctx} gpu_layers={mp.GpuLayers} kv={mp.KvType} " +
                    "— плато разложено по измеренным фазам: веса + контекст(KV/compute) + первый инференс; " +
                    "дальнейший тренд считается от этого baseline (утечка ≠ разовая аллокация)");
            }
        }

        double trendMbPerHour;
        lock (_sampleLock)
        {
            if (_baselineWorkingSetMb <= 0) _baselineWorkingSetMb = workingSetMb;
            _memorySamples.Add((now, workingSetMb));
            _memorySamples.RemoveAll(s => now - s.AtUtc > TrendWindow);
            trendMbPerHour = ComputeTrendMbPerHour(_memorySamples);
        }

        // Warmup-grace: загрузка модели и окно после неё — не зависание цикла и не утечка памяти.
        var warmupActive = _metrics.ModelWarmupActive;
        var inWarmupGrace = warmupCompleted.HasValue
            && _config.ModelWarmupGraceSeconds > 0
            && (now - warmupCompleted.Value).TotalSeconds < _config.ModelWarmupGraceSeconds;
        var suppressWarmupAlerts = warmupActive || inWarmupGrace;

        var gpu = GpuProbe.Detect();
        var latency = _metrics.GetInferencePercentiles();
        var loopAge = _metrics.LastLoopIterationUtc is { } last
            ? (now - last).TotalSeconds
            : (double?)null;

        Serilog.Log.ForContext("Channel", LogChannel.System).Information(
            "RESOURCE-HEARTBEAT uptime_s={Uptime} working_set_mb={Ws} private_mb={Private} gc_heap_mb={Heap} " +
            "ws_baseline_mb={Baseline} ws_trend_mb_per_h={Trend} handles={Handles} threads={Threads} " +
            "gc_gen0={Gen0} gc_gen1={Gen1} gc_gen2={Gen2} vram_total_mb={VramTotal} vram_free_mb={VramFree} " +
            "engine_running={Running} loop_iterations={Iterations} loop_age_s={LoopAge} loop_last_ms={LoopLast} loop_max_ms={LoopMax} " +
            "inference_samples={Samples} inference_p50_ms={P50} inference_p90_ms={P90} inference_p99_ms={P99} inference_max_ms={InfMax} " +
            "execution_queue_depth={Queue} model_warmup_active={WarmupActive} model_warmup_grace={WarmupGrace} build={Build} inference_total={InfTotal} inference_cancelled={InfCancelled} inference_cancelled_p90_ms={InfCancelP90} inference_queue_max_ms={QueueMax} first_inference_age_s={FirstInfAge}",
            LogOptions.N(uptime.TotalSeconds), LogOptions.N(workingSetMb, "F1"), LogOptions.N(privateMb, "F1"),
            LogOptions.N(heapMb, "F1"), LogOptions.N(_baselineWorkingSetMb, "F1"), LogOptions.N(trendMbPerHour, "F1"),
            process.HandleCount, process.Threads.Count,
            GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            gpu.VramTotalMb, gpu.VramFreeMb,
            _metrics.EngineRunning, _metrics.LoopIterations,
            loopAge.HasValue ? LogOptions.N(loopAge.Value, "F1") : "-",
            LogOptions.N(_metrics.LastLoopDurationMs), LogOptions.N(_metrics.MaxLoopDurationMs),
            latency.Samples, LogOptions.N(latency.P50), LogOptions.N(latency.P90),
            LogOptions.N(latency.P99), LogOptions.N(latency.Max),
            _metrics.ExecutionQueueDepth, warmupActive, inWarmupGrace, BuildInfo.Hash,
            ai.Total, ai.Cancelled, LogOptions.N(ai.CancelledP90Ms), LogOptions.N(ai.QueueMaxMs),
            firstInference.HasValue ? LogOptions.N((now - firstInference.Value).TotalSeconds, "F0") : "-");

        CheckLoopLiveness(loopAge, suppressWarmupAlerts);
        CheckMemoryTrend(trendMbPerHour, workingSetMb, suppressWarmupAlerts);
        CheckInferenceLatency(latency);

        _lastWorkingSetMb = workingSetMb;
        _lastHeapMb = heapMb;
        _lastPrivateMb = privateMb;
    }

    private void CheckLoopLiveness(double? loopAgeSeconds, bool suppressWarmupAlerts)
    {
        if (!_metrics.EngineRunning) return;

        // Warmup-fix: фоновая загрузка модели больше не блокирует цикл, но на всякий случай
        // (медленный REST-прогрев на старте) grace подавляет ложный LOOP-HEARTBEAT-MISSING.
        if (suppressWarmupAlerts)
        {
            if (loopAgeSeconds.HasValue && loopAgeSeconds.Value >= _config.LoopHeartbeatStallSeconds)
                TradeLog.Info("LOOP-HEARTBEAT-WARMUP", null,
                    $"loop_age_s={LogOptions.N(loopAgeSeconds.Value, "F0")} — прогрев модели/стартовое окно, алерт зависания подавлен (warmup-grace)");
            return;
        }

        var threshold = _config.LoopHeartbeatStallSeconds;
        var stalled = loopAgeSeconds.HasValue
            ? loopAgeSeconds.Value >= threshold
            : (DateTime.UtcNow - BuildInfo.ProcessStartUtc).TotalSeconds >= threshold;
        if (!stalled) return;

        Alert("LOOP-HEARTBEAT-MISSING", "loop-heartbeat",
            $"итераций основного цикла нет {(loopAgeSeconds.HasValue ? LogOptions.N(loopAgeSeconds.Value, "F0") + " с" : "с момента старта")} " +
            $"при engine_running=true (порог {threshold} с) — торговый контур не работает, проверить REST/биржу/дедлоки",
            error: true);
    }

    private void CheckMemoryTrend(double trendMbPerHour, double workingSetMb, bool suppressWarmupAlerts)
    {
        var limit = _config.MemoryGrowthAlertMbPerHour;
        if (limit <= 0 || trendMbPerHour < limit) return;
        // Warmup-fix: скачок baseline при загрузке модели — не утечка; алерт только после grace.
        if (suppressWarmupAlerts) return;

        // Blocker 11: дедуп по СТРУКТУРНОМУ состоянию (фаза + ступень порога), а не по строке
        // с точными цифрами: иначе payload менялся каждый heartbeat и алерт не дедуплицировался.
        Alert("MEMORY-GROWTH", "memory-growth",
            $"working_set={LogOptions.N(workingSetMb, "F1")}MB тренд={LogOptions.N(trendMbPerHour, "F1")}MB/ч " +
            $"порог={limit}MB/ч — soak требует плоского тренда памяти",
            error: false,
            structuralPayload: MemoryAlertPayload(trendMbPerHour, limit, _baselineResetForFirstInferenceUtc.HasValue));
    }

    private void CheckInferenceLatency(MetricsCollector.LatencyPercentiles latency)
    {
        var limit = _config.InferenceP90AlertMs;
        if (limit <= 0 || latency.Samples < 5 || latency.P90 < limit) return;

        Alert("INFERENCE-P90-HIGH", "inference-p90",
            $"p90={LogOptions.N(latency.P90)}ms p99={LogOptions.N(latency.P99)}ms samples={latency.Samples} " +
            $"порог={limit}ms — бюджет LLM-роли под вопросом",
            error: false);
    }

    /// <summary>
    /// Blocker 11: структурный payload алерта памяти — фаза (до/после первого инференса) и
    /// ступень порога. Меняется только при реальном изменении состояния, поэтому LogGate
    /// дедуплицирует повторы с эскалацией вместо алерта каждый heartbeat.
    /// Публичный чистый хелпер: контракт дедупликации проверяется юнит-тестом
    /// (в сборке Services нет InternalsVisibleTo для тестового проекта).
    /// </summary>
    public static string MemoryAlertPayload(double trendMbPerHour, double limitMbPerHour, bool afterFirstInference)
    {
        var bucket = limitMbPerHour > 0 ? (int)Math.Floor(trendMbPerHour / limitMbPerHour) : 0;
        return "memory-growth|phase=" + (afterFirstInference ? "post-first-inference" : "pre-first-inference")
               + "|trend_bucket=" + bucket.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>Один алерт на ступень эскалации: лог + Telegram, без повторов каждый heartbeat.</summary>
    private void Alert(string code, string key, string detail, bool error, string? structuralPayload = null)
    {
        if (!LogGate.PassAlert(key, structuralPayload ?? (code + "|" + detail), out var repeats, out var escalation)) return;

        var payload = detail + (repeats > 0 ? $" repeats={repeats.ToString(CultureInfo.InvariantCulture)}" : string.Empty)
                      + (escalation > 0 ? $" escalation={escalation.ToString(CultureInfo.InvariantCulture)}" : string.Empty);

        if (error) TradeLog.Error(code, null, payload);
        else TradeLog.Warn(code, null, payload);

        _ = SafeSendAsync($"[{code}] {payload}");
    }

    private async Task SafeSendAsync(string message)
    {
        try { await _telegram.SendAlertAsync(message, "Warning"); }
        catch (Exception ex) { _logger.LogDebug(ex, "RESOURCE-HEARTBEAT: Telegram-алерт не отправлен"); }
    }

    /// <summary>
    /// Тренд working set по окну: наклон линейной регрессии, МБ/час.
    /// Публичный для юнит-тестов — плоский тренд является критерием приёмки soak.
    /// </summary>
    public static double ComputeTrendMbPerHour(IReadOnlyList<(DateTime AtUtc, double WorkingSetMb)> samples)
    {
        if (samples.Count < 3) return 0;

        var start = samples[0].AtUtc;
        var spanHours = (samples[^1].AtUtc - start).TotalHours;
        if (spanHours < TrendMinSpan.TotalHours) return 0;

        double sumX = 0, sumY = 0, sumXy = 0, sumXx = 0;
        foreach (var sample in samples)
        {
            var x = (sample.AtUtc - start).TotalHours;
            var y = sample.WorkingSetMb;
            sumX += x; sumY += y; sumXy += x * y; sumXx += x * x;
        }

        var n = samples.Count;
        var denominator = n * sumXx - sumX * sumX;
        if (Math.Abs(denominator) < 1e-9) return 0;

        return (n * sumXy - sumX * sumY) / denominator;
    }

    public void Dispose()
    {
        try
        {
            _cts?.Cancel();
            _loop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "RESOURCE-HEARTBEAT: остановка завершилась с исключением");
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            _loop = null;
        }
    }
}
