using System;
using System.Globalization;
using System.Threading;
using AITradingSystem.Common.Logging;
using AITradingSystem.Core.Models.Trading;

namespace AITradingSystem.Services.AI;

/// <summary>
/// Phase 7.1 (шаг 23): счётчик «цена/польза Shadow». Парные исходы engine vs engine+model,
/// опоздавшие veto (отдельный аудит, не теряются молча), отмены, и явно исключённые
/// liquidity/data-отказы — они не являются пользой veto.
/// Ресурсная цена берётся из измеренного плато памяти (Blocker 11), latency — из телеметрии
/// инференса, включая отменённые вызовы (Phase 2.6).
/// </summary>
public sealed class ShadowUtilityLedger
{
    private int _paired;
    private int _vetoWithinBudget;
    private int _vetoLate;
    private int _excludedRejects;
    private double _avoidedR;
    private double _falseVetoCostR;

    public int Paired => Volatile.Read(ref _paired);
    public int VetoWithinBudget => Volatile.Read(ref _vetoWithinBudget);
    public int VetoLate => Volatile.Read(ref _vetoLate);
    public int ExcludedRejects => Volatile.Read(ref _excludedRejects);
    public double AvoidedR => _avoidedR;
    public double FalseVetoCostR => _falseVetoCostR;

    /// <summary>Кандидат движка: считаем только то, что могло стать входом.</summary>
    public bool NoteCandidate(string symbol, string engineAction, string? gateRejectReason)
    {
        if (!LlmRolePolicy.CountsForUtility(engineAction, gateRejectReason))
        {
            Interlocked.Increment(ref _excludedRejects);
            return false;
        }
        Interlocked.Increment(ref _paired);
        return true;
    }

    /// <summary>Вердикт модели по кандидату: в бюджете — применяется, опоздавший — только аудит.</summary>
    public void NoteVerdict(string symbol, bool veto, bool withinBudget, double latencyMs, string reason)
    {
        if (withinBudget)
        {
            if (veto) Interlocked.Increment(ref _vetoWithinBudget);
            return;
        }

        Interlocked.Increment(ref _vetoLate);
        TradeLog.Warn("AI-VETO-LATE-AUDIT", symbol,
            $"veto={veto} latency_ms={N(latencyMs)} reason={reason} " +
            "— опоздавший вердикт не применён к решению, но учтён в тени отклонённых (avoided_R/false_veto_cost)");
    }

    /// <summary>Исход опоздавшего/применённого veto в R (тень отклонённых).</summary>
    public void NoteOutcomeR(double realizedR, bool vetoWouldBlock)
    {
        if (vetoWouldBlock)
        {
            if (realizedR < 0) _avoidedR += -realizedR;      // veto спас от убытка
            else _falseVetoCostR += realizedR;               // veto лишил прибыли
        }
    }

    /// <summary>Отчёт «цена/польза»: латентность (включая отменённые), память, парные исходы.</summary>
    public string BuildReport(double plateauMb, double p50Ms, double p90Ms, double maxMs, int cancelled, int total)
    {
        var benefit = _avoidedR - _falseVetoCostR;
        return string.Format(CultureInfo.InvariantCulture,
            "paired={0} veto_in_budget={1} veto_late={2} excluded_rejects={3} avoided_R={4:F2} false_veto_cost_R={5:F2} net_R={6:F2} " +
            "inference_total={7} inference_cancelled={8} p50_ms={9:F0} p90_ms={10:F0} max_ms={11:F0} plateau_mb={12:F0}",
            Paired, VetoWithinBudget, VetoLate, ExcludedRejects, _avoidedR, _falseVetoCostR, benefit,
            total, cancelled, p50Ms, p90Ms, maxMs, plateauMb);
    }

    public void EmitReport(double plateauMb, double p50Ms, double p90Ms, double maxMs, int cancelled, int total)
    {
        var report = BuildReport(plateauMb, p50Ms, p90Ms, maxMs, cancelled, total);
        var verdict = Paired < LlmRolePolicy.MinSamplesForUtility
            ? "польза ещё не измерена (мало парных наблюдений)"
            : _avoidedR > _falseVetoCostR ? "польза положительная" : "польза не подтверждена — роль сжимается до explainer/off";
        TradeLog.Info("AI-UTILITY-REPORT", null, report + " — " + verdict);
    }

    private static string N(double v) => v.ToString("F0", CultureInfo.InvariantCulture);
}
