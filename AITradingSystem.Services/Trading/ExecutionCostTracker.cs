using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AITradingSystem.Common.Logging;
using AITradingSystem.Core.Models.Trading;

namespace AITradingSystem.Services.Trading;

/// <summary>
/// Phase 8.2: сбор фактических издержек исполнения. На maker-fill запоминаем arrival mid и
/// цену исполнения, затем на горизонтах 1/5/15 минут берём mid и считаем adverse selection
/// и проскальзывание в R. Результат копится в таблице бакетов size×depth×vol×spread.
/// Серия плохих филлов ставит символ на паузу — исполнение, а не сигнал, портит статистику.
/// </summary>
public sealed class ExecutionCostTracker : IDisposable
{
    private static readonly TimeSpan[] Horizons = { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15) };

    private sealed class PendingFill
    {
        public string Symbol = string.Empty;
        public ExecutionCostBucket Bucket;
        public bool IsBuy;
        public decimal ArrivalMid;
        public decimal FillPrice;
        public decimal RiskQuote;
        public DateTime FilledAtUtc;
        public int HorizonIndex;
    }

    private readonly ExecutionCostTable _table = new();
    private readonly ConcurrentDictionary<string, PendingFill> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Queue<double>> _recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _pausedUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, double> _volatility = new(StringComparer.OrdinalIgnoreCase);
    private Func<string, decimal?>? _midProbe;
    private Timer? _timer;

    /// <summary>Пауза символа после серии плохих филлов.</summary>
    public TimeSpan PauseDuration { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Источник mid для отложенных замеров (движок отдаёт последнюю цену символа).</summary>
    public void Configure(Func<string, decimal?> midProbe)
    {
        _midProbe = midProbe;
        _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public void NoteVolatility(string symbol, double atrPercent) => _volatility[symbol] = Math.Max(0d, atrPercent);

    public double VolatilityOf(string symbol) => _volatility.TryGetValue(symbol, out var v) ? v : 0d;

    public ExecutionCostBucket BucketFor(string symbol, decimal notionalQuote, decimal depthQuote, double spreadBps) =>
        ExecutionCostBucket.From(notionalQuote, depthQuote, VolatilityOf(symbol), spreadBps);

    public ExecutionCostStats Estimate(ExecutionCostBucket bucket) => _table.Estimate(bucket);
    public string Describe(ExecutionCostBucket bucket) => _table.Describe(bucket);

    /// <summary>Submitted intent: знаменатель fill_probability (считаем по заявкам, не по сигналам).</summary>
    public void NoteSubmitted(ExecutionCostBucket bucket) => _table.Record(bucket, false, null, null);

    public void NoteFill(string symbol, ExecutionCostBucket bucket, bool isBuy, decimal arrivalMid, decimal fillPrice, decimal riskQuote)
    {
        if (arrivalMid <= 0m || fillPrice <= 0m) return;
        var id = symbol + "|" + DateTime.UtcNow.Ticks;
        _pending[id] = new PendingFill
        {
            Symbol = symbol, Bucket = bucket, IsBuy = isBuy, ArrivalMid = arrivalMid,
            FillPrice = fillPrice, RiskQuote = riskQuote, FilledAtUtc = DateTime.UtcNow
        };
        _table.Record(bucket, true, null, null);
    }

    public bool IsPaused(string symbol) =>
        _pausedUntil.TryGetValue(symbol, out var until) && DateTime.UtcNow < until;

    /// <summary>
    /// Phase 8.3: внешняя пауза символа (quarantine при отказе биржевой защиты).
    /// Существующая пауза не сокращается; вход исполнитель уже проверяет через IsPaused.
    /// </summary>
    public void PauseSymbol(string symbol, TimeSpan duration)
    {
        if (string.IsNullOrEmpty(symbol) || duration <= TimeSpan.Zero) return;
        var until = DateTime.UtcNow + duration;
        _pausedUntil.AddOrUpdate(symbol, until, (_, existing) => existing > until ? existing : until);
    }

    private void Tick()
    {
        try
        {
            var probe = _midProbe;
            if (probe == null) return;
            var now = DateTime.UtcNow;
            foreach (var kv in _pending.ToArray())
            {
                var p = kv.Value;
                if (p.HorizonIndex >= Horizons.Length) { _pending.TryRemove(kv.Key, out _); continue; }
                if (now - p.FilledAtUtc < Horizons[p.HorizonIndex]) continue;

                decimal? mid = null;
                try { mid = probe(p.Symbol); } catch { /* цена недоступна — пропустим горизонт */ }
                p.HorizonIndex++;
                if (mid is not { } m || m <= 0m) continue;

                var obs = new ExecutionObservation(p.IsBuy, p.ArrivalMid, p.FillPrice, m, p.RiskQuote, true);
                var slip = AdverseSelectionPolicy.SlippageVsArrivalR(obs);
                var adv = AdverseSelectionPolicy.AdverseSelectionR(obs);
                _table.Record(p.Bucket, true, slip, adv);

                if (adv is { } a)
                {
                    var q = _recent.GetOrAdd(p.Symbol, _ => new Queue<double>());
                    lock (q)
                    {
                        q.Enqueue(a);
                        while (q.Count > 32) q.Dequeue();
                        if (AdverseSelectionPolicy.ShouldPause(q.ToArray()))
                        {
                            _pausedUntil[p.Symbol] = DateTime.UtcNow + PauseDuration;
                            TradeLog.Warn("EXEC-COST-PAUSE", p.Symbol,
                                $"серия плохих филлов (adverse_R хуже -{AdverseSelectionPolicy.BadFillAdverseR:F2} подряд {AdverseSelectionPolicy.BadFillStreakForPause}) " +
                                $"— входы приостановлены на {PauseDuration.TotalMinutes:F0} мин");
                        }
                    }
                    TradeLog.Info("EXEC-COST-SAMPLE", p.Symbol,
                        $"horizon={Horizons[p.HorizonIndex - 1].TotalMinutes:F0}m slippage_R={slip:F3} adverse_R={a:F3} {_table.Describe(p.Bucket)}");
                }

                if (p.HorizonIndex >= Horizons.Length) _pending.TryRemove(kv.Key, out _);
            }
        }
        catch (Exception ex)
        {
            TradeLog.Warn("EXEC-COST-TICK", null, "замер издержек пропущен: " + ex.Message);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
