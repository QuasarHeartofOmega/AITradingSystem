using AITradingSystem.Common.Configuration;
using AITradingSystem.Common.Diagnostics;
using AITradingSystem.Common.Logging;
using AITradingSystem.Core.Models.Enums;
using AITradingSystem.Core.Models.Trading;
using AITradingSystem.Services.AI;
using AITradingSystem.Services.Monitoring;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace AITradingSystem.Services.Trading;

/// <summary>
/// P0.5: результат асинхронного мнения LLM по закрытой свече.
/// Veto=true запрещает вход; в VetoOnly отсутствие готового вердикта тоже не разрешает вход
/// (fail-closed), но детерминированный цикл НИКОГДА не ждёт инференс.
/// </summary>
public sealed record LlmVetoVerdict(
    string Symbol,
    DateTime CandleCloseUtc,
    string ConfigHash,
    bool Veto,
    string Reason,
    double LatencyMs,
    DateTime CompletedAtUtc,
    bool WithinBudget,
    string Role);

/// <summary>
/// P0.5: LLM вне последовательного критического пути.
/// - вызов асинхронный (fire-and-forget), один in-flight на символ;
/// - кэш вердиктов по (symbol, candle_close_utc, config_hash);
/// - жёсткий бюджет AI:VetoBudgetSeconds; опоздавший вердикт логируется, но не применяется;
/// - timeout/parse fail/degenerate → Veto=true (не разрешают вход), защиту не блокируют;
/// - thinking отключается для veto/shadow-запросов (AiRequestContext.DisableThinking).
/// Сервис не создаёт ордеров и не закрывает позиции.
/// </summary>
public sealed class LlmVetoService : IAsyncDisposable
{
    private readonly IAIModel _aiModel;
    private readonly AIConfig _config;
    private readonly MetricsCollector _metrics;
    private readonly ILogger<LlmVetoService> _logger;

    private readonly ConcurrentDictionary<string, LlmVetoVerdict> _verdicts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdownCts = new();

    // Phase 7/7.1 (шаг 23): цена/польза роли, автобюджет по фактической latency,
    // периодический shadow-прогон вне entry-пути и отчёт «цена/польза».
    private readonly ShadowUtilityLedger _ledger = new();
    private readonly ConcurrentDictionary<string, (DateTime Candle, string Hash, Dictionary<string, decimal> Indicators, string? News, AiRequestContext Context)> _lastRequest =
        new(StringComparer.OrdinalIgnoreCase);
    private Timer? _probeTimer;
    private Timer? _reportTimer;

    private const int MaxCachedVerdicts = 512;

    public LlmVetoService(IAIModel aiModel, AppConfig config, MetricsCollector metrics, ILogger<LlmVetoService> logger)
    {
        _aiModel = aiModel ?? throw new ArgumentNullException(nameof(aiModel));
        _config = (config ?? throw new ArgumentNullException(nameof(config))).AI;
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Phase 7: run-шапка AI — роль, бюджет, ctx/thinking, backend/offload, модель.
        TradeLog.Info("AI-RUN-HEADER", null,
            $"role={EffectiveRole} budget_s={_config.VetoBudgetSeconds} auto_budget={_config.BudgetAutoTune} " +
            $"ctx={_config.ContextSize} thinking_budget={_config.ThinkingBudgetTokens} backend={_config.Backend} " +
            $"gpu_layers={_config.GpuLayers} model={_config.ModelPath} build={BuildInfo.Hash} " +
            $"shadow_probe_min={_config.ShadowProbeMinutes} utility_report_min={_config.UtilityReportMinutes}");

        if (_config.ShadowProbeMinutes > 0)
        {
            var probe = TimeSpan.FromMinutes(_config.ShadowProbeMinutes);
            _probeTimer = new Timer(_ => ProbeShadow(), null, probe, probe);
        }
        if (_config.UtilityReportMinutes > 0)
        {
            var report = TimeSpan.FromMinutes(_config.UtilityReportMinutes);
            _reportTimer = new Timer(_ => EmitUtilityReport(), null, report, report);
        }
    }

    /// <summary>
    /// Phase 7/7.1: эффективная роль по факту. Слабое железо без измеренной пользы → Off
    /// (модель не грузится зря), систематические отмены → пересмотр, avoided_R ≤ false_veto_cost
    /// на достаточной выборке → Explainer.
    /// </summary>
    public AiRole EffectiveRole
    {
        get
        {
            var configured = _config.ResolvedRole;
            if (configured == AiRole.Off) return AiRole.Off;
            var gpu = AI.GpuProbe.Detect();
            var snap = AiInferenceTelemetry.GetSnapshot();
            var (role, reason) = LlmRolePolicy.RecommendRole(configured.ToString(), gpu.IsLegacyAmd,
                _config.WeakHardwareRole, _ledger.Paired, (int)snap.Cancelled, (int)snap.Total,
                _ledger.AvoidedR, _ledger.FalseVetoCostR);
            if (!string.Equals(role, configured.ToString(), StringComparison.OrdinalIgnoreCase))
                TradeLog.Info("AI-ROLE-POLICY", null, $"role={role} was={configured} — {reason}");
            return Enum.TryParse<AiRole>(role, true, out var parsed) ? parsed : configured;
        }
    }

    /// <summary>Phase 7.1: кандидат движка для парного учёта (Hold и liquidity/data-отказы исключаются).</summary>
    public bool NoteCandidate(string symbol, string engineAction, string? gateRejectReason) =>
        _ledger.NoteCandidate(symbol, engineAction, gateRejectReason);

    /// <summary>Phase 7.1: исход veto в R (тень отклонённых), в т.ч. опоздавшего.</summary>
    public void NoteOutcomeR(double realizedR, bool vetoWouldBlock) => _ledger.NoteOutcomeR(realizedR, vetoWouldBlock);

    /// <summary>Phase 7.1: отчёт «цена/польза Shadow» — latency (с отменёнными) + плато памяти.</summary>
    public void EmitUtilityReport()
    {
        var snap = AiInferenceTelemetry.GetSnapshot();
        var measured = AiInferenceTelemetry.GetMeasuredLoadPhases();
        var plateau = measured?.LoadWorkingSetMb ?? 0d;
        _ledger.EmitReport(plateau, snap.CancelledP50Ms, snap.CancelledP90Ms, snap.CancelledMaxMs,
            (int)snap.Cancelled, (int)snap.Total);
    }

    /// <summary>
    /// Phase 7.1: периодический shadow-прогон на последней закрытой свече ВНЕ entry-пути.
    /// Нужен, когда кандидатов нет сутками и пользу пассивно не измерить. Ордеров не создаёт.
    /// </summary>
    private void ProbeShadow()
    {
        try
        {
            if (EffectiveRole == AiRole.Off) return;
            foreach (var kv in _lastRequest)
            {
                var v = kv.Value;
                RequestOpinion(kv.Key, v.Candle, v.Hash, v.Indicators, v.News, v.Context);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Периодический shadow-прогон пропущен");
        }
    }

    private static string Key(string symbol, DateTime candleCloseUtc, string configHash) =>
        $"{symbol.ToUpperInvariant()}|{candleCloseUtc:O}|{configHash}";

    /// <summary>Готовый вердикт по ключу (symbol, закрытая свеча, config hash), если есть.</summary>
    public bool TryGetVerdict(string symbol, DateTime candleCloseUtc, string configHash, out LlmVetoVerdict? verdict) =>
        _verdicts.TryGetValue(Key(symbol, candleCloseUtc, configHash), out verdict);

    /// <summary>
    /// Запросить асинхронное мнение по закрытой свече. Не блокирует вызывающий цикл.
    /// Повторный запрос по тому же ключу или при занятом символе игнорируется.
    /// </summary>
    public void RequestOpinion(
        string symbol,
        DateTime candleCloseUtc,
        string configHash,
        Dictionary<string, decimal> indicators,
        string? newsContext,
        AiRequestContext context)
    {
        if (EffectiveRole == AiRole.Off || !_aiModel.IsLoaded || !PromptBuilder.CanBuild(context))
            return;

        var key = Key(symbol, candleCloseUtc, configHash);
        if (_verdicts.ContainsKey(key) || !_inFlight.TryAdd(symbol, 0))
            return;

        // Кэш не должен расти бесконечно: старые вердикты бесполезны (свеча устарела).
        if (_verdicts.Count > MaxCachedVerdicts)
        {
            foreach (var old in _verdicts.OrderBy(kv => kv.Value.CompletedAtUtc).Take(_verdicts.Count - MaxCachedVerdicts / 2))
                _verdicts.TryRemove(old.Key, out _);
        }

        // Phase 7.1: последний контекст символа — для периодического shadow-прогона.
        _lastRequest[symbol] = (candleCloseUtc, configHash, indicators, newsContext, context);

        _metrics.RecordLlmOpinionRequest();
        var task = Task.Run(() => RunOpinionAsync(key, symbol, candleCloseUtc, configHash,
            indicators, newsContext, context));
        _tasks[symbol] = task;
    }

    private async Task RunOpinionAsync(
        string key, string symbol, DateTime candleCloseUtc, string configHash,
        Dictionary<string, decimal> indicators, string? newsContext, AiRequestContext context)
    {
        var role = EffectiveRole;
        // Phase 7: бюджет по ФАКТУ — p90/max наблюдаемых инференсов, включая отменённые.
        var snap = AiInferenceTelemetry.GetSnapshot();
        var samples = snap.CancelledSamples + (int)snap.Succeeded;
        var p90 = Math.Max(snap.CancelledP90Ms, _metrics.GetInferencePercentiles().P90);
        var max = Math.Max(snap.CancelledMaxMs, _metrics.GetInferencePercentiles().Max);
        var budgetSeconds = _config.BudgetAutoTune
            ? LlmRolePolicy.RecommendBudgetSeconds(_config.VetoBudgetSeconds, p90, max, samples,
                _config.BudgetSafetyFactor, _config.BudgetMaxSeconds)
            : _config.VetoBudgetSeconds;
        if (budgetSeconds != _config.VetoBudgetSeconds)
            TradeLog.Info("AI-BUDGET-AUTOTUNE", symbol,
                $"budget_s={budgetSeconds} configured_s={_config.VetoBudgetSeconds} p90_ms={p90:F0} max_ms={max:F0} samples={samples} " +
                "— бюджет приведён к фактической генерации, иначе verdict не получить никогда");
        var budget = TimeSpan.FromSeconds(budgetSeconds);
        var started = DateTime.UtcNow;
        LlmVetoVerdict verdict;

        try
        {
            using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            budgetCts.CancelAfter(budget);

            // P0.5: veto/shadow без thinking — короткий ответ, жёсткий бюджет.
            var request = context with { Role = role, DisableThinking = true };

            var signal = await _aiModel.GetTradingSignalAsync(symbol, indicators, newsContext, request, budgetCts.Token);
            var latency = (DateTime.UtcNow - started).TotalMilliseconds;
            _metrics.RecordInferenceTime(latency);

            var withinBudget = latency <= budget.TotalMilliseconds && !_shutdownCts.IsCancellationRequested;
            var veto = EvaluateVeto(signal, context, out var reason);

            verdict = new LlmVetoVerdict(symbol, candleCloseUtc, configHash, veto, reason,
                latency, DateTime.UtcNow, withinBudget, role.ToString());
            _metrics.RecordLlmOpinionResult(withinBudget, veto);
        }
        catch (OperationCanceledException)
        {
            var latency = (DateTime.UtcNow - started).TotalMilliseconds;
            verdict = new LlmVetoVerdict(symbol, candleCloseUtc, configHash, true,
                $"таймаут LLM (> {budget.TotalSeconds:F0}s) — fail-closed veto", latency,
                DateTime.UtcNow, false, role.ToString());
            _metrics.RecordLlmOpinionTimeout();
        }
        catch (Exception ex)
        {
            var latency = (DateTime.UtcNow - started).TotalMilliseconds;
            verdict = new LlmVetoVerdict(symbol, candleCloseUtc, configHash, true,
                $"ошибка LLM: {ex.Message} — fail-closed veto", latency,
                DateTime.UtcNow, false, role.ToString());
            _metrics.RecordLlmOpinionFailure();
            _logger.LogWarning(ex, "Асинхронное мнение LLM по {Symbol} завершилось ошибкой", symbol);
        }
        finally
        {
            _inFlight.TryRemove(symbol, out _);
        }

        _verdicts[key] = verdict;

        // Phase 7.1: опоздавший veto не теряется молча — отдельный аудит + учёт в тени отклонённых.
        _ledger.NoteVerdict(symbol, verdict.Veto, verdict.WithinBudget, verdict.LatencyMs, verdict.Reason);

        if (!verdict.WithinBudget)
        {
            // Опоздавший вердикт не применяется к уже принятому решению — только аудит.
            TradeLog.LlmVetoLate(symbol, verdict.Reason, verdict.LatencyMs);
            _metrics.RecordLlmOpinionLate();
        }

        TradeLog.LlmVetoResult(symbol, role.ToString(), verdict.Veto, verdict.Reason,
            verdict.LatencyMs, verdict.WithinBudget, candleCloseUtc);
    }

    /// <summary>
    /// Чистая политика veto: модель может только запретить. HOLD/CLOSE/противоположное действие,
    /// отказ инференса и дегенерат — veto. BUY/SELL в сторону сетапа — не veto.
    /// </summary>
    public static bool EvaluateVeto(TradingSignal signal, AiRequestContext context, out string reason)
    {
        if (signal.IsInferenceFailure)
        {
            reason = $"отказ инференса: {signal.Reasoning}";
            return true;
        }

        if (signal.IsDegenerateConfidence)
        {
            reason = "дегенеративная уверенность модели";
            return true;
        }

        if (context.Role is AiRole.Shadow or AiRole.Explainer)
        {
            reason = $"observation only: {signal.Reasoning}";
            return false;
        }
        if (signal.Veto is not { } veto)
        {
            reason = "missing veto contract — fail-closed";
            return true;
        }
        if (signal.RiskFlags.Any(x => x.Equals("direction_mismatch", StringComparison.OrdinalIgnoreCase)))
        {
            reason = "opposite engine direction / no separate reversal setup";
            return true;
        }
        if (veto)
        {
            reason = $"{signal.EventType}: {signal.Reasoning}; invalidation={signal.Invalidation}";
            return true;
        }
        reason = "valid veto=false; no execution authority";
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        try { _probeTimer?.Dispose(); _reportTimer?.Dispose(); } catch { /* таймеры уже освобождены */ }
        try { _shutdownCts.Cancel(); }
        catch (ObjectDisposedException) { return; }
        try
        {
            await Task.WhenAll(_tasks.Values).ConfigureAwait(false);
        }
        catch
        {
            // Завершение процесса: ошибки фоновых мнений уже залогированы.
        }
        _shutdownCts.Dispose();
    }
}
