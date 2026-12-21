using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AITradingSystem.Common.Configuration;
using AITradingSystem.Common.Diagnostics;
using AITradingSystem.Common.Logging;
using AITradingSystem.Core.Models.Enums;
using AITradingSystem.Core.Models.MarketData;
using AITradingSystem.Core.Models.Trading;
using AITradingSystem.Data.Binance;
using AITradingSystem.Data.Storage;
using AITradingSystem.Services.Analysis;
using Microsoft.Extensions.Logging;

namespace AITradingSystem.Services.Trading;

/// <summary>
/// E1 runtime producer: decision -> durable entry intent -> exchange/simulated fill deltas
/// -> protection identity/resolution -> one lifecycle outcome. Fail-closed on ledger errors.
/// This is evidence storage, not the P0.3 execution queue and not a human log.
/// </summary>
public sealed class E1Runtime
{
    private readonly AppConfig _config;
    private readonly IBinanceRestClient _rest;
    private readonly IE1Ledger _ledger;
    private readonly IExecutionJournal _journal;
    private readonly PositionManager _positions;
    private readonly ILogger<E1Runtime> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _configHash = "unknown";

    /// <summary>Phase 2.6: отпечаток бинарников прогона вместо литерала "unknown" в каждой записи E1.</summary>
    private static string BuildHashValue => BuildInfo.Hash;

    /// <summary>
    /// Phase 2.6: версии контрактов/гейтов, которые определяют сравнимость бакетов решений.
    /// Пишутся и в каждую запись ledger, и в стартовую шапку прогона.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ContractVersions => GateVersions();

    /// <summary>
    /// Phase 1.5: evidence-запись, которая не смогла лечь в ledger. Биржевой факт уже применён
    /// к позиции, поэтому сбой журнала не откатывает закрытие, а откладывается на replay.
    /// Дедуп по FillId/lifecycle делает повтор идемпотентным.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<PendingEvidence> _pendingEvidence = new();
    private const int MaxPendingEvidence = 512;
    private int _evidenceFailures;
    private int _evidenceAbandoned;

    private sealed record PendingEvidence(string Stage, string? Symbol, Func<CancellationToken, Task> Write, int Attempts = 0);

    /// <summary>Blocker 8: столько попыток догона, после чего запись уходит в dead-letter с алертом.
    /// Бесконечный повтор одной невалидной записи держал входы замороженными навсегда.</summary>
    private const int MaxEvidenceAttempts = 8;

    /// <summary>Phase 1.5: сколько evidence-записей ждут повторной записи (0 = журнал догнал факты).</summary>
    public int EvidencePendingCount => _pendingEvidence.Count;

    /// <summary>Phase 1.5: накопленное число сбоев evidence-журнала за прогон.</summary>
    public int EvidenceFailureCount => Volatile.Read(ref _evidenceFailures);

    /// <summary>Blocker 8: записи, снятые с догона после исчерпания попыток (нужен ручной разбор).</summary>
    public int EvidenceAbandonedCount => Volatile.Read(ref _evidenceAbandoned);

    /// <summary>Blocker 8: dead-letter отложенной evidence. Не теряется молча: пока она непуста,
    /// входы заморожены, а восстановление идёт через биржевую историю в ReconcileAsync.</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<PendingEvidence> _deadLetterEvidence = new();
    private const int MaxDeadLetterEvidence = 128;

    /// <summary>Сколько записей ждут ручного разбора (0 = вся evidence дописана или ещё в очереди догона).</summary>
    public int EvidenceDeadLetterCount => _deadLetterEvidence.Count;

    /// <summary>
    /// Phase 1.5: применить биржевой факт к lifecycle важнее, чем записать evidence.
    /// Любой сбой журнала (конфликт идентичности, недоступный файл, torn payload) фиксируется
    /// как отложенная запись и НЕ выбрасывается в торговый контур: иначе закрытие отменялось
    /// и reconcile продавал уже проданный объём снова (Blocker 5, 17 продаж одной позиции).
    /// </summary>
    private async Task TryEvidenceAsync(string stage, string? symbol, Func<CancellationToken, Task> write, CancellationToken ct)
    {
        try
        {
            await write(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _evidenceFailures);
            EnqueuePending(new PendingEvidence(stage, symbol, write));
            TradeLog.Error("E1-EVIDENCE-DEFERRED", symbol,
                $"stage={stage} pending={_pendingEvidence.Count} — биржевой факт применён, запись в ledger отложена; входы блокируются до догона evidence", ex);
            _logger.LogError(ex, "E1 evidence {Stage} deferred for {Symbol}", stage, symbol);
        }
    }

    private void EnqueuePending(PendingEvidence item)
    {
        while (_pendingEvidence.Count >= MaxPendingEvidence && _pendingEvidence.TryDequeue(out var dropped))
        {
            TradeLog.Error("E1-EVIDENCE-DROPPED", dropped.Symbol,
                $"stage={dropped.Stage} — очередь отложенной evidence переполнена ({MaxPendingEvidence}); требуется разбор оператором");
        }
        _pendingEvidence.Enqueue(item);
    }

    /// <summary>Phase 1.5: догон отложенной evidence. Повтор безопасен: fill дедупится по FillId, outcome — по lifecycle.</summary>
    private async Task ReplayPendingEvidenceAsync(CancellationToken ct)
    {
        var batch = Math.Min(_pendingEvidence.Count, 64);
        for (var i = 0; i < batch; i++)
        {
            if (ct.IsCancellationRequested) break;
            if (!_pendingEvidence.TryDequeue(out var item)) break;
            try
            {
                await item.Write(ct);
                TradeLog.Info("E1-EVIDENCE-REPLAYED", item.Symbol,
                    $"stage={item.Stage} pending={_pendingEvidence.Count}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                EnqueuePending(item);
                throw;
            }
            catch (Exception ex)
            {
                var next = item with { Attempts = item.Attempts + 1 };
                if (next.Attempts >= MaxEvidenceAttempts)
                {
                    // Явный dead-letter вместо вечного цикла: оператор видит, какая evidence потеряна,
                    // а очередь не блокирует догон остальных записей.
                    TradeLog.Error("E1-EVIDENCE-ABANDONED", item.Symbol,
                        $"stage={item.Stage} attempts={next.Attempts} pending={_pendingEvidence.Count} dead_letter={_deadLetterEvidence.Count + 1} " +
                        $"— запись не принята журналом после {MaxEvidenceAttempts} попыток; входы остаются замороженными, требуется ручной разбор evidence", ex);
                    Interlocked.Increment(ref _evidenceAbandoned);
                    _deadLetterEvidence.Enqueue(next);
                    while (_deadLetterEvidence.Count > MaxDeadLetterEvidence && _deadLetterEvidence.TryDequeue(out _)) { }
                    continue;
                }
                EnqueuePending(next);
                _logger.LogWarning(ex, "E1 evidence {Stage} still unresolved for {Symbol} (attempt {Attempt})",
                    item.Stage, item.Symbol, next.Attempts);
            }
        }
    }

    /// <summary>
    /// Phase 1.5: сиротская/внешняя позиция без E1-идентичности не должна ломать reconcile
    /// исключением «E1 identity is required». Восстанавливаем identity из opening order либо
    /// явно помечаем запись как external — lifecycle остаётся наблюдаемым.
    /// </summary>
    private void EnsureLifecycleIdentity(Position p)
    {
        var wasMissing = string.IsNullOrWhiteSpace(p.E1EntryIntentId);
        var legacyDecision = p.E1DecisionId;
        // Blocker 8: один префикс на сущность. Прежняя склейка давала external:external:<lifecycle>,
        // которой не существовало среди decisions → unknown/mismatched decision на каждом reconcile.
        ExternalIdentity.Normalize(p);
        if (wasMissing)
            TradeLog.Warn("E1-EXTERNAL-IDENTITY", p.Symbol,
                $"lifecycle={p.Id} entry_intent={p.E1EntryIntentId} decision={p.E1DecisionId} — позиция без E1-идентичности помечена external, reconcile продолжается");
        else if (!string.Equals(legacyDecision, p.E1DecisionId, StringComparison.Ordinal))
            TradeLog.Warn("E1-IDENTITY-NORMALIZED", p.Symbol,
                $"lifecycle={p.Id} decision={legacyDecision} -> {p.E1DecisionId} — legacy double prefix сведён к каноническому");
    }

    /// <summary>
    /// Blocker 8: external/manual lifecycle обязан иметь собственную decision-запись, иначе
    /// outcome ссылается на несуществующий decision и каждый проход создаёт recovery-связку.
    /// Запись идемпотентна по DecisionId: decisions immutable, повтор не перезаписывает строку.
    /// </summary>
    private async Task EnsureExternalDecisionAsync(Position p, CancellationToken ct)
    {
        if (!ExternalIdentity.IsExternal(p.E1DecisionId)) return;
        var decisions = await _ledger.LoadDecisionsAsync(ct);
        if (decisions.Any(d => string.Equals(d.DecisionId, p.E1DecisionId, StringComparison.Ordinal)
                               && string.Equals(d.Symbol, p.Symbol, StringComparison.Ordinal)))
            return;

        var record = NewDecision(p.Symbol) with
        {
            DecisionId = p.E1DecisionId,
            GateStage = "external-adoption",
            ReasonCode = "external_manual_position",
            Outcome = DecisionOutcome.Allow,
            ReasonText = "External/manual spot balance adopted under operator policy; entry evidence comes from exchange history, not from an engine gate.",
            AiDisposition = AiDisposition.NotInvoked,
            LlmRole = string.Empty,
            BucketKey = "external",
            BucketLevel = "decision",
            EstimatorVersion = "external-adoption-1"
        };
        record.Features["external_quantity"] = p.ExternalQuantity;
        record.Features["entry_price"] = p.EntryPrice;
        record.EventFlags["entry_basis"] = p.EntryBasis;
        record.EventFlags["lifecycle_id"] = p.Id;
        await RecordDecisionAsync(record, ct);
        TradeLog.Info("E1-EXTERNAL-DECISION", p.Symbol,
            $"lifecycle={p.Id} decision={p.E1DecisionId} basis={p.EntryBasis} — каноническая decision-запись external lifecycle");
    }

    /// <summary>
    /// Blocker 8: вход external-доли — это реальные биржевые покупки оператора. Пишем их как
    /// exchange-trade evidence (идемпотентно по FillId), иначе у lifecycle нет entry-филлов и
    /// любой exit выглядит как oversell: «Outcome quantity/risk/fee is invalid» после MARKET close.
    /// myTrades не отдаёт clientOrderId — используется стабильный external:{orderId}.
    /// </summary>
    public Task RecordExternalEntryAsync(Position position, IReadOnlyList<ExternalEntryFill> fills, CancellationToken ct = default)
    {
        if (fills.Count == 0) return Task.CompletedTask;
        EnsureLifecycleIdentity(position);
        return TryEvidenceAsync("external-entry", position.Symbol,
            token => RecordExternalEntryCoreAsync(position, fills, token), ct);
    }

    private async Task RecordExternalEntryCoreAsync(Position position, IReadOnlyList<ExternalEntryFill> fills, CancellationToken ct)
    {
        await EnsureExternalDecisionAsync(position, ct);
        await _gate.WaitAsync(ct);
        try
        {
            var recorded = new HashSet<string>(
                (await _ledger.LoadFillsAsync(ct)).Select(f => f.FillId), StringComparer.Ordinal);
            var quote = QuoteOf(position.Symbol);
            SymbolNaming.TrySplit(position.Symbol, _config.Trading.QuoteAssets, out var baseAsset, out _);
            decimal cumulative = 0m;
            foreach (var t in fills.OrderBy(f => f.TimeUtc).ThenBy(f => f.TradeId))
            {
                if (t.Quantity <= 0m || t.Price <= 0m || t.TradeId <= 0) continue;
                cumulative += t.Quantity;
                var fillId = $"exchange:{t.OrderId}:{t.TradeId}";
                if (!recorded.Add(fillId)) continue;

                var valuation = FeeValuation.Unvalued;
                decimal? feeQuote = null;
                decimal? rate = null;
                DateTime? rateTime = null;
                if (t.Fee == 0m)
                {
                    valuation = FeeValuation.NotApplicable;
                    feeQuote = 0m;
                }
                else if (string.Equals(t.FeeAsset, quote, StringComparison.OrdinalIgnoreCase))
                {
                    valuation = FeeValuation.ReportedQuote;
                    feeQuote = t.Fee;
                }
                else if (!string.IsNullOrWhiteSpace(baseAsset)
                         && string.Equals(t.FeeAsset, baseAsset, StringComparison.OrdinalIgnoreCase))
                {
                    // Комиссия в базовом активе оценивается по цене того же филла — это и есть conversion evidence.
                    valuation = FeeValuation.ConvertedQuote;
                    rate = t.Price;
                    feeQuote = t.Fee * t.Price;
                    rateTime = t.TimeUtc;
                }

                await _ledger.RecordFillAsync(new FillLedgerRecord
                {
                    RunId = RunId, ConfigHash = _configHash, BuildHash = BuildHashValue,
                    Environment = Environment, AccountFingerprint = AccountFingerprint,
                    QuoteAsset = quote, Source = Source, Symbol = position.Symbol,
                    FillId = fillId,
                    DecisionId = position.E1DecisionId, EntryIntentId = position.E1EntryIntentId,
                    PositionId = position.Id,
                    ClientOrderId = $"external:{t.OrderId}",
                    ExchangeOrderId = t.OrderId.ToString(CultureInfo.InvariantCulture),
                    ExchangeTradeId = t.TradeId.ToString(CultureInfo.InvariantCulture),
                    Role = FillRole.Entry, Evidence = FillEvidence.ExchangeTrade, Side = OrderSide.Buy,
                    OrderType = "EXTERNAL", IsPostOnly = false,
                    RequestedQuantity = t.Quantity, RoundedQuantity = t.Quantity,
                    Quantity = t.Quantity, CumulativeFilledQuantity = cumulative, AverageFillPrice = t.Price,
                    Fee = t.Fee, FeeAsset = t.FeeAsset, FeeQuote = feeQuote,
                    FeeConversionRate = rate, FeeConversionTimeUtc = rateTime, FeeValuation = valuation,
                    ExchangeTimeUtc = DateTime.SpecifyKind(t.TimeUtc, DateTimeKind.Utc)
                }, ct);
            }
        }
        finally { _gate.Release(); }
        await UpsertPositionOutcomeAsync(position, "external-entry-evidence", ct);
    }

    /// <summary>
    /// Phase 1.5: восстановить E1-идентичность подхваченной позиции из журнала намерений.
    /// Не найден источник — помечаем external вместо исключения, которое раньше роняло
    /// RECON-ADOPT и оставляло позицию без защиты.
    /// </summary>
    public async Task RestoreIdentityAsync(Position position, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(position.E1EntryIntentId)
            && !string.IsNullOrWhiteSpace(position.E1DecisionId)) return;
        try
        {
            var intents = await _journal.LoadAsync(ct);
            var intent = intents.FirstOrDefault(i =>
                (!string.IsNullOrWhiteSpace(position.OpeningOrderId)
                 && string.Equals(i.ClientOrderId, position.OpeningOrderId, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(i.PositionId) && i.PositionId == position.Id));
            if (intent != null)
            {
                if (string.IsNullOrWhiteSpace(position.E1DecisionId) && !string.IsNullOrWhiteSpace(intent.DecisionId))
                    position.E1DecisionId = intent.DecisionId!;
                if (string.IsNullOrWhiteSpace(position.E1EntryIntentId))
                    position.E1EntryIntentId = !string.IsNullOrWhiteSpace(intent.EntryIntentId)
                        ? intent.EntryIntentId! : intent.ClientOrderId;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "E1 identity lookup failed for {Symbol}", position.Symbol);
        }
        EnsureLifecycleIdentity(position);
        // Blocker 8: recovery не должен оставлять outcome без decision-записи.
        await TryEvidenceAsync("external-decision", position.Symbol,
            token => EnsureExternalDecisionAsync(position, token), ct);
    }

    public string RunId { get; } = Guid.NewGuid().ToString("N");
    public LedgerSource Source { get; }
    public string Environment { get; }
    public string AccountFingerprint { get; }

    public static string Fingerprint(string environment, string accountId) => Hash(environment + "|" + accountId);

    public E1Runtime(
        AppConfig config,
        IBinanceRestClient rest,
        IE1Ledger ledger,
        IExecutionJournal journal,
        PositionManager positions,
        ILogger<E1Runtime> logger)
    {
        _config = config;
        _rest = rest;
        _ledger = ledger;
        _journal = journal;
        _positions = positions;
        _logger = logger;
        Environment = rest.EnvironmentName;
        Source = config.Trading.PaperTradingMode
            ? LedgerSource.Paper
            : string.Equals(Environment, "Live", StringComparison.OrdinalIgnoreCase)
                ? LedgerSource.Live
                : LedgerSource.Demo;
        AccountFingerprint = Fingerprint(Environment, rest.AccountId);
    }

    public async Task InitializeAsync(string configHash, CancellationToken ct = default)
    {
        _configHash = string.IsNullOrWhiteSpace(configHash) ? "unknown" : configHash;
        // Touch all partitions first: corrupt/torn ledger must fail closed before new entries.
        await _ledger.LoadDecisionsAsync(ct);
        await _ledger.LoadFillsAsync(ct);
        await _ledger.LoadOutcomesAsync(ct);
        await ReconcileAsync(ct);
    }

    public DecisionLedgerRecord NewDecision(string symbol) => new()
    {
        RunId = RunId,
        ConfigHash = _configHash,
        BuildHash = BuildHashValue,
        Environment = Environment,
        AccountFingerprint = AccountFingerprint,
        QuoteAsset = QuoteOf(symbol),
        Source = Source,
        Symbol = symbol,
        DecisionId = Guid.NewGuid().ToString("N"),
        GateStage = "pending",
        ReasonCode = "pending",
        Outcome = DecisionOutcome.Error,
        GateVersions = GateVersions()
    };

    public async Task RecordDecisionAsync(DecisionLedgerRecord record, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { await _ledger.RecordDecisionAsync(record, ct); }
        finally { _gate.Release(); }
    }

    /// <summary>Write-ahead entry identity before any network submit. The clientOrderId is the intent id.</summary>
    public async Task<ExecutionIntent> PrepareEntryAsync(
        string decisionId, TradingSignal signal, decimal quantity, OrderSide side, CancellationToken ct = default)
    {
        var intentId = Guid.NewGuid().ToString("N");
        var intent = new ExecutionIntent
        {
            ClientOrderId = StableId("e1", decisionId, intentId),
            Symbol = signal.Symbol,
            Operation = nameof(ExecutionPriority.Entry),
            Status = ExecutionIntentStatus.Pending,
            DecisionId = decisionId,
            EntryIntentId = intentId,
            Side = side,
            CreatedAtUtc = DateTime.UtcNow
        };
        await _journal.RecordAsync(intent, ct);
        await RecordOutcomeAsync(new OutcomeLedgerRecord
        {
            RunId = RunId, ConfigHash = _configHash, BuildHash = BuildHashValue,
            Environment = Environment, AccountFingerprint = AccountFingerprint,
            QuoteAsset = QuoteOf(signal.Symbol), Source = Source, Symbol = signal.Symbol,
            LifecycleId = intentId, EntryIntentId = intentId, DecisionId = decisionId,
            Status = OutcomeStatus.Unresolved, Side = side,
            RequestedQuantity = quantity,
            InitialStopLoss = signal.StopLoss,
            UnresolvedReason = "entry-submission-pending",
            EntryBasis = signal.ConfidenceSource ?? "engine"
        }, ct);
        return intent;
    }

    public async Task RecordEntryResultAsync(ExecutionIntent intent, Order? order, OrderBook? book, CancellationToken ct = default)
    {
        if (order != null && order.ExecutedQuantity > 0)
        {
            await RecordOrderAsync(order, FillRole.Entry, intent.DecisionId, intent.EntryIntentId,
                intent.EntryIntentId, null, book, ct);
            return;
        }

        var stored = (await _journal.LoadAsync(ct)).FirstOrDefault(i =>
            i.ClientOrderId == intent.ClientOrderId);
        if (order == null && stored?.Status != ExecutionIntentStatus.Confirmed)
        {
            await RecordOutcomeAsync(new OutcomeLedgerRecord
            {
                RunId = RunId, ConfigHash = _configHash, BuildHash = BuildHashValue,
                Environment = Environment, AccountFingerprint = AccountFingerprint,
                QuoteAsset = QuoteOf(intent.Symbol), Source = Source, Symbol = intent.Symbol,
                LifecycleId = intent.EntryIntentId!, EntryIntentId = intent.EntryIntentId!,
                DecisionId = intent.DecisionId, Status = OutcomeStatus.NoFill,
                Side = intent.Side ?? OrderSide.Buy, UnresolvedReason = string.Empty,
                ExitReason = stored?.Error ?? "entry-not-filled"
            }, ct);
        }
    }

    public Task AttachPositionAsync(Position position, CancellationToken ct = default)
    {
        EnsureLifecycleIdentity(position);
        return TryEvidenceAsync("attach-position", position.Symbol, token => AttachPositionCoreAsync(position, token), ct);
    }

    private async Task AttachPositionCoreAsync(Position position, CancellationToken ct)
    {
        // Blocker 8: |entry − stop| скрывал стоп ВЫШЕ входа (external estimate + trailing).
        // Риск считается только когда стоп на убыточной стороне входа; иначе он невалиден
        // и net R не публикуется, а не выглядит огромным плечом.
        var risk = InitialRiskQuote(position.Side, position.EntryPrice, position.InitialStopLoss, position.Quantity);
        if (risk <= 0m && position.InitialStopLoss > 0m && position.EntryPrice > 0m)
            TradeLog.Warn("E1-RISK-INVALID", position.Symbol,
                $"lifecycle={position.Id} entry={LogOptions.N(position.EntryPrice)} stop={LogOptions.N(position.InitialStopLoss)} basis={position.EntryBasis} " +
                "— стоп не на убыточной стороне входа, initial risk не подтверждён");
        position.E1InitialRiskQuote = risk;
        await UpsertPositionOutcomeAsync(position, "position-open", ct);
    }

    /// <summary>Blocker 8: initial risk валиден только при стопе на убыточной стороне входа.</summary>
    private static decimal InitialRiskQuote(OrderSide side, decimal entry, decimal stop, decimal quantity)
    {
        if (entry <= 0m || stop <= 0m || quantity <= 0m) return 0m;
        var riskPerUnit = side == OrderSide.Buy ? entry - stop : stop - entry;
        return riskPerUnit > 0m ? riskPerUnit * quantity : 0m;
    }

    public Task RecordProtectionAsync(Position position, string resolution, bool confirmed, CancellationToken ct = default)
    {
        position.E1ProtectionConfirmed |= confirmed;
        position.E1ProtectionResolution = resolution;
        EnsureLifecycleIdentity(position);
        return TryEvidenceAsync("protection:" + resolution, position.Symbol,
            token => UpsertPositionOutcomeAsync(position, resolution, token), ct);
    }

    public Task RecordOrderAsync(
        Order order, FillRole role, string? decisionId, string? entryIntentId, string? positionId,
        string? protectionIdentity, OrderBook? arrivalBook, CancellationToken ct = default,
        bool cumulativeFee = true)
        => TryEvidenceAsync("order:" + role, order.Symbol,
            token => RecordOrderCoreAsync(order, role, decisionId, entryIntentId, positionId,
                protectionIdentity, arrivalBook, token, cumulativeFee), ct);

    private async Task RecordOrderCoreAsync(
        Order order, FillRole role, string? decisionId, string? entryIntentId, string? positionId,
        string? protectionIdentity, OrderBook? arrivalBook, CancellationToken ct,
        bool cumulativeFee)
    {
        if (order.ExecutedQuantity <= 0) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (Source == LedgerSource.Paper)
            {
                await RecordAggregateFillAsync(order, role, decisionId, entryIntentId, positionId,
                    protectionIdentity, arrivalBook, FillEvidence.PaperSimulation, ct, cumulativeFee);
                return;
            }

            List<BinanceMyTrade> trades;
            try
            {
                trades = await _rest.GetMyTradesAsync(order.Symbol, order.BinanceOrderId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "E1 myTrades unavailable for {ClientOrderId}; recording cumulative delta only", order.ClientOrderId);
                await RecordAggregateFillAsync(order, role, decisionId, entryIntentId, positionId,
                    protectionIdentity, arrivalBook, FillEvidence.OrderCumulativeDelta, ct, cumulativeFee);
                return;
            }

            var ordered = trades.Where(t => t.Id > 0).OrderBy(t => t.Time).ThenBy(t => t.Id).ToList();
            if (ordered.Count == 0)
            {
                await RecordAggregateFillAsync(order, role, decisionId, entryIntentId, positionId,
                    protectionIdentity, arrivalBook, FillEvidence.OrderCumulativeDelta, ct, cumulativeFee);
                return;
            }

            // An exchange trade is an immutable fact: replaying it (polling reconcile, restart, duplicate
            // report) must be a no-op, not a second append under the same FillId.
            var recorded = new HashSet<string>(
                (await _ledger.LoadFillsAsync(ct)).Select(f => f.FillId), StringComparer.Ordinal);
            decimal cumulative = 0m;
            foreach (var t in ordered)
            {
                var qty = Dec(t.Quantity);
                var price = Dec(t.Price);
                if (qty <= 0 || price <= 0) continue;
                cumulative += qty;
                if (!recorded.Add($"exchange:{order.BinanceOrderId}:{t.Id}")) continue;
                var fee = Dec(t.Commission);
                var feeAsset = t.CommissionAsset ?? string.Empty;
                var quote = QuoteOf(order.Symbol);
                var valuation = FeeValuation.Unvalued;
                decimal? feeQuote = null;
                decimal? rate = null;
                DateTime? rateTime = null;
                if (fee == 0)
                {
                    valuation = FeeValuation.NotApplicable;
                    feeQuote = 0m;
                }
                else if (string.Equals(feeAsset, quote, StringComparison.OrdinalIgnoreCase))
                {
                    valuation = FeeValuation.ReportedQuote;
                    feeQuote = fee;
                }
                else if (SymbolNaming.TrySplit(order.Symbol, _config.Trading.QuoteAssets, out var baseAsset, out _)
                         && string.Equals(feeAsset, baseAsset, StringComparison.OrdinalIgnoreCase))
                {
                    // The exchange trade itself is the conversion evidence: base fee valued at its own fill price.
                    valuation = FeeValuation.ConvertedQuote;
                    rate = price;
                    feeQuote = fee * price;
                    rateTime = DateTimeOffset.FromUnixTimeMilliseconds(t.Time).UtcDateTime;
                }

                await _ledger.RecordFillAsync(new FillLedgerRecord
                {
                    RunId = RunId, ConfigHash = _configHash, BuildHash = BuildHashValue,
                    Environment = Environment, AccountFingerprint = AccountFingerprint,
                    QuoteAsset = quote, Source = Source, Symbol = order.Symbol,
                    FillId = $"exchange:{order.BinanceOrderId}:{t.Id}",
                    DecisionId = decisionId, EntryIntentId = entryIntentId, PositionId = positionId,
                    ProtectionIdentity = protectionIdentity,
                    ClientOrderId = order.ClientOrderId,
                    ExchangeOrderId = order.BinanceOrderId.ToString(CultureInfo.InvariantCulture),
                    ExchangeTradeId = t.Id.ToString(CultureInfo.InvariantCulture),
                    Role = role, Evidence = FillEvidence.ExchangeTrade, Side = order.Side,
                    OrderType = order.Type.ToString(), TimeInForce = order.IsPostOnly ? "GTX" : string.Empty,
                    IsPostOnly = order.IsPostOnly,
                    RequestedQuantity = order.OriginalQuantity, RoundedQuantity = order.OriginalQuantity,
                    Quantity = qty, CumulativeFilledQuantity = cumulative, AverageFillPrice = price,
                    Fee = fee, FeeAsset = feeAsset, FeeQuote = feeQuote,
                    FeeConversionRate = rate, FeeConversionTimeUtc = rateTime, FeeValuation = valuation,
                    ExchangeTimeUtc = DateTimeOffset.FromUnixTimeMilliseconds(t.Time).UtcDateTime,
                    LimitPrice = order.Price > 0 ? order.Price : null,
                    ArrivalMid = arrivalBook?.MidPrice, BestBid = arrivalBook?.BestBid, BestAsk = arrivalBook?.BestAsk
                }, ct);
            }
        }
        finally { _gate.Release(); }
    }

    public Task RecordReportAsync(Position? position, ExecutionReport report, FillRole role,
        string? protectionIdentity, CancellationToken ct = default)
        => TryEvidenceAsync("report:" + role, report.Symbol,
            token => RecordReportCoreAsync(position, report, role, protectionIdentity, token), ct);

    private async Task RecordReportCoreAsync(Position? position, ExecutionReport report, FillRole role,
        string? protectionIdentity, CancellationToken ct)
    {
        if (!report.IsFill) return;
        var decisionId = position?.E1DecisionId;
        var entryIntentId = position?.E1EntryIntentId;
        var positionId = position?.Id;
        if (string.IsNullOrWhiteSpace(entryIntentId))
        {
            var intent = (await _journal.LoadAsync(ct)).FirstOrDefault(i =>
                i.ClientOrderId == report.ClientOrderId || i.PositionId == position?.Id);
            decisionId ??= intent?.DecisionId;
            entryIntentId ??= intent?.EntryIntentId;
            positionId ??= intent?.PositionId;
        }

        if (report.TradeId > 0 && Source is LedgerSource.Demo or LedgerSource.Live)
        {
            var fee = report.Commission;
            var quote = QuoteOf(report.Symbol);
            var valuation = fee == 0 ? FeeValuation.NotApplicable
                : string.Equals(report.CommissionAsset, quote, StringComparison.OrdinalIgnoreCase)
                    ? FeeValuation.ReportedQuote : FeeValuation.Unvalued;
            decimal? feeQuote = valuation == FeeValuation.NotApplicable ? 0m
                : valuation == FeeValuation.ReportedQuote ? fee : null;
            decimal? rate = null;
            DateTime? rateTime = null;
            if (valuation == FeeValuation.Unvalued && report.LastPrice > 0
                && SymbolNaming.TrySplit(report.Symbol, _config.Trading.QuoteAssets, out var baseAsset, out _)
                && string.Equals(report.CommissionAsset, baseAsset, StringComparison.OrdinalIgnoreCase))
            {
                valuation = FeeValuation.ConvertedQuote;
                rate = report.LastPrice;
                feeQuote = fee * report.LastPrice;
                rateTime = report.TransactionTimeUtc;
            }
            await _gate.WaitAsync(ct);
            try
            {
                var fillId = $"exchange:{report.OrderId}:{report.TradeId}";
                if ((await _ledger.LoadFillsAsync(ct)).Any(f => f.FillId == fillId)) return;
                await _ledger.RecordFillAsync(new FillLedgerRecord
                {
                    RunId = RunId, ConfigHash = _configHash, BuildHash = BuildHashValue,
                    Environment = Environment, AccountFingerprint = AccountFingerprint,
                    QuoteAsset = quote, Source = Source, Symbol = report.Symbol,
                    FillId = fillId,
                    DecisionId = decisionId, EntryIntentId = entryIntentId, PositionId = positionId,
                    ProtectionIdentity = protectionIdentity, ClientOrderId = report.ClientOrderId,
                    ExchangeOrderId = report.OrderId.ToString(CultureInfo.InvariantCulture),
                    ExchangeTradeId = report.TradeId.ToString(CultureInfo.InvariantCulture),
                    Role = role, Evidence = FillEvidence.ExchangeTrade, Side = report.Side,
                    Quantity = report.LastQuantity, CumulativeFilledQuantity = report.CumulativeQuantity,
                    AverageFillPrice = report.LastPrice, Fee = fee, FeeAsset = report.CommissionAsset,
                    FeeQuote = feeQuote, FeeConversionRate = rate, FeeConversionTimeUtc = rateTime,
                    FeeValuation = valuation, ExchangeTimeUtc = report.TransactionTimeUtc
                }, ct);
            }
            finally { _gate.Release(); }
            return;
        }

        var order = new Order
        {
            Id = report.OrderId.ToString(CultureInfo.InvariantCulture),
            ClientOrderId = report.ClientOrderId,
            Symbol = report.Symbol, Side = report.Side,
            Status = OrderStatus.PartiallyFilled,
            BinanceOrderId = report.OrderId,
            OriginalQuantity = report.CumulativeQuantity,
            ExecutedQuantity = report.CumulativeQuantity,
            FilledQuoteQuantity = report.CumulativeQuoteQuantity,
            Commission = report.Commission,
            CommissionAsset = report.CommissionAsset,
            UpdatedAt = report.TransactionTimeUtc
        };
        if (feeAssetKnown(report.CommissionAsset))
            order.CommissionByAsset[report.CommissionAsset] = report.Commission;
        await RecordOrderAsync(order, role, decisionId, entryIntentId, positionId, protectionIdentity, null, ct, cumulativeFee: false);
    }

    public Task RefreshOutcomeAsync(string positionId, string exitReason, decimal dustQuantity = 0m, CancellationToken ct = default)
        => TryEvidenceAsync("outcome:" + exitReason, _positions.GetPositionById(positionId)?.Symbol,
            token => RefreshOutcomeCoreAsync(positionId, exitReason, dustQuantity, token), ct);

    private async Task RefreshOutcomeCoreAsync(string positionId, string exitReason, decimal dustQuantity, CancellationToken ct)
    {
        var position = _positions.GetPositionById(positionId);
        if (position != null) EnsureLifecycleIdentity(position);
        if (position != null)
        {
            await UpsertPositionOutcomeAsync(position, exitReason, ct);
            return;
        }
        await FinalizeFromFillsAsync(positionId, exitReason, dustQuantity, ct);
    }

    /// <summary>Restart/polling recovery: replay exchange trades for known intents/positions; never invent fills.</summary>
    public async Task ReconcileAsync(CancellationToken ct = default)
    {
        // Phase 1.5: сначала догоняем отложенную evidence, чтобы не копить расхождение журнала и фактов.
        await ReplayPendingEvidenceAsync(ct);
        var intents = await _journal.LoadAsync(ct);
        var positions = _positions.GetOpenPositions();
        var outcomes = await _ledger.LoadOutcomesAsync(ct);

        foreach (var intent in intents)
        {
            if (string.IsNullOrWhiteSpace(intent.EntryIntentId) && string.IsNullOrWhiteSpace(intent.PositionId))
                continue;
            if (Source == LedgerSource.Paper) continue;
            try
            {
                var order = await _rest.GetOrderAsync(intent.Symbol, intent.ClientOrderId, ct);
                var role = intent.Operation == nameof(ExecutionPriority.Entry) ? FillRole.Entry : FillRole.Exit;
                await RecordOrderAsync(order, role, intent.DecisionId, intent.EntryIntentId,
                    intent.PositionId ?? intent.EntryIntentId, intent.ProtectionIdentity, null, ct);
            }
            catch (BinanceApiException ex) when (ex.IsUnknownOrderOrList)
            {
                if (intent.Operation == nameof(ExecutionPriority.Entry) && intent.Status == ExecutionIntentStatus.Failed
                    && !string.IsNullOrWhiteSpace(intent.EntryIntentId))
                {
                    await RecordOutcomeAsync(new OutcomeLedgerRecord
                    {
                        RunId = RunId, ConfigHash = _configHash, BuildHash = BuildHashValue,
                        Environment = Environment, AccountFingerprint = AccountFingerprint,
                        QuoteAsset = QuoteOf(intent.Symbol), Source = Source, Symbol = intent.Symbol,
                        LifecycleId = intent.EntryIntentId, EntryIntentId = intent.EntryIntentId,
                        DecisionId = intent.DecisionId, Status = OutcomeStatus.NoFill,
                        Side = intent.Side ?? OrderSide.Buy, ExitReason = "entry-unknown-or-rejected"
                    }, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "E1 reconcile could not resolve intent {ClientOrderId}", intent.ClientOrderId);
            }
        }

        foreach (var p in positions)
        {
            if (string.IsNullOrWhiteSpace(p.E1EntryIntentId)) continue;
            // Blocker 8: снимок под lock позиции. Прямой foreach по живому списку давал
            // «Collection was modified» в ReconcileAsync, когда trailing менял связку.
            var protection = p.SnapshotProtection();
            var protectionLists = protection.History
                .Concat(protection.Current != null ? new[] { protection.Current } : Array.Empty<ProtectiveOrderList>())
                .ToArray();
            if (Source != LedgerSource.Paper)
            foreach (var prot in protectionLists)
            {
                foreach (var orderId in new[] { prot.StopOrderId, prot.TakeProfitOrderId }.Where(x => x > 0))
                {
                    try
                    {
                        var order = await _rest.GetOrderAsync(p.Symbol, orderId, ct);
                        if (order.ExecutedQuantity > 0)
                            await RecordOrderAsync(order, FillRole.ProtectiveExit, p.E1DecisionId, p.E1EntryIntentId,
                                p.Id, ProtectionIdentity(prot), null, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "E1 could not recover protection order {OrderId}", orderId);
                    }
                }
            }
            await UpsertPositionOutcomeAsync(p, "reconcile-open", ct);
        }

        foreach (var o in outcomes.Where(x => x.Status == OutcomeStatus.Unresolved && !x.IsOperatorResolved))
        {
            if (_positions.GetPositionById(o.LifecycleId) == null)
                await FinalizeFromFillsAsync(o.LifecycleId, o.ExitReason.Length > 0 ? o.ExitReason : "reconcile", o.DustQuantity, ct);
        }

        // Blocker 9: счётчик активных unresolved для RECON-SUMMARY (критерий soak проверяет и его).
        var refreshed = await _ledger.LoadOutcomesAsync(ct);
        E1UnresolvedCount = refreshed.Count(o => o.IsActiveUnresolved);
    }

    private async Task RecordAggregateFillAsync(Order order, FillRole role, string? decisionId,
        string? entryIntentId, string? positionId, string? protectionIdentity, OrderBook? book,
        FillEvidence evidence, CancellationToken ct, bool cumulativeFee = true)
    {
        var fills = await _ledger.LoadFillsAsync(ct);
        var previous = fills.Where(f => f.ClientOrderId == order.ClientOrderId && f.Evidence == evidence).ToList();
        var prevQty = previous.Count == 0 ? 0m : previous.Max(f => f.CumulativeFilledQuantity);
        var delta = order.ExecutedQuantity - prevQty;
        if (delta <= 0) return;

        var quote = QuoteOf(order.Symbol);
        var feeAsset = order.CommissionAsset ?? string.Empty;
        var totalFee = order.CommissionByAsset.Count > 0 ? order.CommissionByAsset.Values.Sum() : order.Commission;
        var prevFee = previous.Where(f => string.Equals(f.FeeAsset, feeAsset, StringComparison.OrdinalIgnoreCase)).Sum(f => f.Fee);
        var fee = cumulativeFee ? Math.Max(0m, totalFee - prevFee) : totalFee;
        var valuation = fee == 0 ? FeeValuation.NotApplicable
            : string.Equals(feeAsset, quote, StringComparison.OrdinalIgnoreCase) ? FeeValuation.ReportedQuote
            : FeeValuation.Unvalued;
        var price = order.AverageFillPrice ?? order.Price;
        if (price <= 0) return;

        await _ledger.RecordFillAsync(new FillLedgerRecord
        {
            RunId = RunId, ConfigHash = _configHash, BuildHash = BuildHashValue,
            Environment = Environment, AccountFingerprint = AccountFingerprint,
            QuoteAsset = quote, Source = Source, Symbol = order.Symbol,
            FillId = $"{evidence}:{order.ClientOrderId}:{order.ExecutedQuantity.ToString(CultureInfo.InvariantCulture)}",
            DecisionId = decisionId, EntryIntentId = entryIntentId, PositionId = positionId,
            ProtectionIdentity = protectionIdentity, ClientOrderId = order.ClientOrderId,
            ExchangeOrderId = order.BinanceOrderId > 0 ? order.BinanceOrderId.ToString(CultureInfo.InvariantCulture) : null,
            Role = role, Evidence = evidence, Side = order.Side,
            OrderType = order.Type.ToString(), IsPostOnly = order.IsPostOnly,
            RequestedQuantity = order.OriginalQuantity, RoundedQuantity = order.OriginalQuantity,
            Quantity = delta, CumulativeFilledQuantity = order.ExecutedQuantity, AverageFillPrice = price,
            Fee = fee, FeeAsset = feeAsset,
            FeeQuote = valuation == FeeValuation.NotApplicable ? 0m : valuation == FeeValuation.ReportedQuote ? fee : null,
            FeeValuation = valuation,
            ExchangeTimeUtc = order.UpdatedAt ?? order.CreatedAt,
            LimitPrice = order.Price > 0 ? order.Price : null,
            ArrivalMid = book?.MidPrice, BestBid = book?.BestBid, BestAsk = book?.BestAsk
        }, ct);
    }

    private async Task UpsertPositionOutcomeAsync(Position p, string reason, CancellationToken ct)
    {
        await EnsureExternalDecisionAsync(p, ct);
        var fills = await _ledger.LoadFillsAsync(ct);
        var protectionSnapshot = p.SnapshotProtection();
        var linked = SelectFills(fills, p.E1EntryIntentId, p.Id);
        var entry = linked.Where(f => f.Role == FillRole.Entry).ToList();
        var exit = linked.Where(f => f.Role != FillRole.Entry).ToList();
        var entryQty = entry.Sum(f => f.Quantity);
        var exitQty = exit.Sum(f => f.Quantity);
        var avgEntry = WeightedPrice(entry);
        var avgExit = WeightedPrice(exit);
        var feesKnown = linked.All(f => f.FeeValuation != FeeValuation.Unvalued);
        var fees = feesKnown ? linked.Sum(f => f.FeeQuote ?? 0m) : (decimal?)null;
        // Blocker 8: вход без биржевой evidence (external estimate / оборванный журнал) не даёт
        // права объявлять lifecycle закрытым: exit больше подтверждённого entry — это дефект
        // evidence, а не oversell. Запись остаётся Unresolved c явной причиной.
        // Пока ничего не вышло, отсутствие entry-филлов — это нормальное открытое состояние,
        // а не дефект evidence. Флаг ставится только когда наблюдаемый выход не обеспечен входом.
        // Blocker 10: dust — остаток подтверждённого входа, а не весь объём позиции.
        // Инвариант 0 ≤ dust ≤ entry − exit снимает «dust ≈ exit» (07.12: 1399.4873 vs 0.099).
        var dust = DustPolicy.ResolveDustQuantity(entryQty, exitQty, p.DustExchangeQuantity);
        if (dust != p.DustExchangeQuantity)
            TradeLog.Warn("E1-DUST-CLAMPED", p.Symbol,
                $"lifecycle={p.Id} reported_dust={LogOptions.N(p.DustExchangeQuantity)} entry_qty={LogOptions.N(entryQty)} " +
                $"exit_qty={LogOptions.N(exitQty)} dust={LogOptions.N(dust)} — dust приведён к непроданному остатку входа");
        var exitObserved = exitQty > 0m || dust > 0m;
        var entryIncomplete = exitObserved && (entryQty <= 0m || exitQty + dust > entryQty);
        var closed = !entryIncomplete && entryQty > 0 && exitQty + dust == entryQty;
        var gross = !entryIncomplete && avgEntry.HasValue && avgExit.HasValue && exitQty > 0
            ? (p.Side == OrderSide.Buy ? avgExit.Value - avgEntry.Value : avgEntry.Value - avgExit.Value) * exitQty
            : (decimal?)null;
        var net = gross.HasValue && fees.HasValue ? gross.Value - fees.Value : (decimal?)null;
        var risk = p.E1InitialRiskQuote > 0 ? p.E1InitialRiskQuote
            : avgEntry.HasValue ? InitialRiskQuote(p.Side, avgEntry.Value, p.InitialStopLoss, entryQty) : 0m;
        var unresolved = OutcomeUnresolvedReason(closed, entryIncomplete, feesKnown, risk,
            p.E1ProtectionConfirmed, p.E1ProtectionResolution);
        TrackEntryEvidence(p.Id, entryIncomplete);
        if (entryIncomplete && exitQty > 0m)
            AlertEntryEvidenceOnce(p.Id, p.Symbol,
                $"{entryQty}|{exitQty}|{dust}|{reason}|{p.EntryBasis}",
                $"lifecycle={p.Id} entry_qty={LogOptions.N(entryQty)} exit_qty={LogOptions.N(exitQty)} dust={LogOptions.N(dust)} basis={p.EntryBasis} " +
                "— вход не подтверждён биржевой историей; outcome остаётся unresolved, net R не публикуется");

        await RecordOutcomeAsync(new OutcomeLedgerRecord
        {
            RunId = RunId, ConfigHash = _configHash, BuildHash = BuildHashValue,
            Environment = Environment, AccountFingerprint = AccountFingerprint,
            QuoteAsset = QuoteOf(p.Symbol), Source = Source, Symbol = p.Symbol,
            LifecycleId = p.Id, EntryIntentId = p.E1EntryIntentId, PositionId = p.Id,
            DecisionId = p.E1DecisionId,
            Status = closed ? OutcomeStatus.Closed : OutcomeStatus.Unresolved,
            Side = p.Side, EntryBasis = string.IsNullOrWhiteSpace(p.EntryBasis) ? p.ConfidenceSource : p.EntryBasis,
            EntryEvidenceIncomplete = entryIncomplete,
            RequestedQuantity = entryQty, RoundedQuantity = entryQty,
            EntryQuantity = entryQty, ExitQuantity = exitQty, DustQuantity = dust,
            AverageEntryPrice = avgEntry, AverageExitPrice = avgExit,
            InitialStopLoss = p.InitialStopLoss, InitialRiskQuote = risk > 0 ? risk : null,
            RealizedGrossQuote = gross, RealizedFeesQuote = fees, RealizedNetQuote = net,
            RealizedNetR = net.HasValue && risk > 0 ? net.Value / risk : null,
            ExitReason = reason, ExitTimeUtc = exit.Count > 0 ? exit.Max(f => f.ExchangeTimeUtc) : null,
            HoldingSeconds = exit.Count > 0 && entry.Count > 0
                ? (decimal)(exit.Max(f => f.ExchangeTimeUtc) - entry.Min(f => f.ExchangeTimeUtc)).TotalSeconds : null,
            ProtectionIdentity = protectionSnapshot.Current != null ? ProtectionIdentity(protectionSnapshot.Current)
                : protectionSnapshot.History.Length > 0 ? ProtectionIdentity(protectionSnapshot.History[^1]) : null,
            ProtectionResolution = p.E1ProtectionResolution,
            ProtectionConfirmed = p.E1ProtectionConfirmed,
            UnresolvedReason = unresolved,
            EntryFillIds = entry.Select(f => f.FillId).ToList(),
            ExitFillIds = exit.Select(f => f.FillId).ToList()
        }, ct);
    }

    private async Task FinalizeFromFillsAsync(string lifecycleId, string reason, decimal dust, CancellationToken ct)
    {
        var outcomes = await _ledger.LoadOutcomesAsync(ct);
        var current = outcomes.FirstOrDefault(o => o.LifecycleId == lifecycleId);
        if (current == null || current.Status != OutcomeStatus.Unresolved) return;
        // Blocker 9: разобранный оператором lifecycle (manual-entry/archive) не переписывается автоматически.
        if (current.IsOperatorResolved) return;
        var fills = await _ledger.LoadFillsAsync(ct);
        var linked = SelectFills(fills, current.EntryIntentId, lifecycleId);
        var entry = linked.Where(f => f.Role == FillRole.Entry).ToList();
        var exit = linked.Where(f => f.Role != FillRole.Entry).ToList();
        var entryQty = entry.Sum(f => f.Quantity);
        var exitQty = exit.Sum(f => f.Quantity);
        // Blocker 10: dust из прежней записи не может превышать непроданный остаток входа.
        dust = DustPolicy.ResolveDustQuantity(entryQty, exitQty, dust);
        if (entryQty <= 0)
        {
            var intent = (await _journal.LoadAsync(ct)).FirstOrDefault(i => i.EntryIntentId == current.EntryIntentId);
            // NO_FILL — не сделка: если выход уже наблюдался (в т.ч. записан как entry-evidence gap),
            // переписывать запись в NoFill нельзя, это стёрло бы биржевой факт.
            if (intent?.Status == ExecutionIntentStatus.Failed
                && exitQty <= 0m && current.ExitQuantity == 0m && !current.EntryEvidenceIncomplete)
            {
                TrackEntryEvidence(lifecycleId, false);
                await RecordOutcomeAsync(current with
                {
                    Status = OutcomeStatus.NoFill, UnresolvedReason = string.Empty,
                    ExitReason = reason.Length > 0 ? reason : "no-fill", DustQuantity = 0
                }, ct);
                return;
            }
            // Blocker 8: external/manual lifecycle без entry-evidence. Прежде здесь был молчаливый
            // return: терминальный MARKET exit не доходил до журнала вовсе. Теперь наблюдаемый
            // exit фиксируется как Unresolved-запись с явной причиной — без выдуманного входа.
            if (exitQty > 0m)
                await RecordEntryEvidenceGapAsync(current, entry, exit, exitQty, dust, reason, ct);
            return;
        }
        if (exitQty + dust > entryQty)
        {
            // Подтверждённый вход меньше наблюдаемого выхода: часть входа не восстановлена.
            await RecordEntryEvidenceGapAsync(current, entry, exit, exitQty, dust, reason, ct);
            return;
        }
        if (exitQty + dust < entryQty) return; // still open / dust unresolved; do not finalize a partial as closed.

        var avgEntry = WeightedPrice(entry);
        var avgExit = WeightedPrice(exit);
        var feesKnown = linked.All(f => f.FeeValuation != FeeValuation.Unvalued);
        var fees = feesKnown ? linked.Sum(f => f.FeeQuote ?? 0m) : (decimal?)null;
        var gross = avgEntry.HasValue && avgExit.HasValue
            ? (current.Side == OrderSide.Buy ? avgExit.Value - avgEntry.Value : avgEntry.Value - avgExit.Value) * exitQty
            : (decimal?)null;
        var net = gross.HasValue && fees.HasValue ? gross.Value - fees.Value : (decimal?)null;
        var risk = current.InitialRiskQuote ?? 0m;
        var unresolved = OutcomeUnresolvedReason(true, false, feesKnown, risk,
            current.ProtectionConfirmed, current.ProtectionResolution);
        TrackEntryEvidence(lifecycleId, false);
        await RecordOutcomeAsync(current with
        {
            Status = OutcomeStatus.Closed,
            EntryQuantity = entryQty, ExitQuantity = exitQty, DustQuantity = dust,
            AverageEntryPrice = avgEntry, AverageExitPrice = avgExit,
            RealizedGrossQuote = gross, RealizedFeesQuote = fees, RealizedNetQuote = net,
            RealizedNetR = net.HasValue && risk > 0 ? net.Value / risk : null,
            ExitReason = reason, ExitTimeUtc = exit.Count > 0 ? exit.Max(f => f.ExchangeTimeUtc) : DateTime.UtcNow,
            HoldingSeconds = exit.Count > 0 && entry.Count > 0
                ? (decimal)(exit.Max(f => f.ExchangeTimeUtc) - entry.Min(f => f.ExchangeTimeUtc)).TotalSeconds : null,
            UnresolvedReason = unresolved,
            EntryFillIds = entry.Select(f => f.FillId).ToList(),
            ExitFillIds = exit.Select(f => f.FillId).ToList()
        }, ct);
    }

    /// <summary>
    /// Blocker 8: терминальный выход состоялся, но вход не подтверждён биржевой историей.
    /// Пишем наблюдаемые факты (exit qty/price/комиссии) как Unresolved с EntryEvidenceIncomplete.
    /// Это не net outcome и не статистика: human PnL по estimated entry не принимается.
    /// </summary>
    private async Task RecordEntryEvidenceGapAsync(OutcomeLedgerRecord current,
        List<FillLedgerRecord> entry, List<FillLedgerRecord> exit, decimal exitQty, decimal dust,
        string reason, CancellationToken ct)
    {
        var entryQty = entry.Sum(f => f.Quantity);
        var exitFeesKnown = exit.All(f => f.FeeValuation != FeeValuation.Unvalued);
        // Freeze входов нужен только пока lifecycle ещё жив/исполнение неизвестно.
        // Закрытый historical outcome без entry-evidence остаётся Unresolved для статистики,
        // но не должен навсегда блокировать новые входы после рестарта.
        TrackEntryEvidence(current.LifecycleId, _positions.GetPositionById(current.LifecycleId) != null);
        // Blocker 9: терминальный lifecycle алертится один раз на изменение состояния, а не на каждый refresh.
        AlertEntryEvidenceOnce(current.LifecycleId, current.Symbol,
            $"{entryQty}|{exitQty}|{dust}|{reason}",
            $"lifecycle={current.LifecycleId} entry_qty={LogOptions.N(entryQty)} exit_qty={LogOptions.N(exitQty)} dust={LogOptions.N(dust)} " +
            $"reason={reason} — терминальный выход записан как unresolved: вход не подтверждён биржевой историей");
        // Blocker 9: операторское разрешение/архивация не стирается повторным refresh.
        if (current.IsOperatorResolved) return;
        await RecordOutcomeAsync(current with
        {
            Status = OutcomeStatus.Unresolved,
            EntryEvidenceIncomplete = true,
            EntryQuantity = entryQty, ExitQuantity = exitQty, DustQuantity = dust,
            AverageEntryPrice = WeightedPrice(entry), AverageExitPrice = WeightedPrice(exit),
            // Gross/net/R не публикуются: они были бы основаны на оценочном входе.
            RealizedGrossQuote = null, RealizedNetQuote = null, RealizedNetR = null,
            RealizedFeesQuote = exitFeesKnown ? exit.Sum(f => f.FeeQuote ?? 0m) : (decimal?)null,
            InitialRiskQuote = null,
            ExitReason = reason, ExitTimeUtc = exit.Count > 0 ? exit.Max(f => f.ExchangeTimeUtc) : DateTime.UtcNow,
            HoldingSeconds = null,
            UnresolvedReason = "entry-evidence-incomplete",
            EntryFillIds = entry.Select(f => f.FillId).ToList(),
            ExitFillIds = exit.Select(f => f.FillId).ToList()
        }, ct);
    }

    /// <summary>
    /// Restart/reconcile can meet an outcome whose decision record is absent (external/legacy identity,
    /// interrupted evidence write) or belongs to another symbol. Do not abort startup with a raw
    /// LedgerConflictException: preserve the lifecycle by recording an explicit synthetic recovery
    /// decision and pointing the outcome at it. This is evidence repair, not a trading permission.
    /// </summary>
    private async Task<OutcomeLedgerRecord> EnsureOutcomeDecisionLinkAsync(OutcomeLedgerRecord record, CancellationToken ct)
    {
        var decisionId = record.DecisionId;
        if (string.IsNullOrWhiteSpace(decisionId)) return record;

        var decisions = await _ledger.LoadDecisionsAsync(ct);
        var linked = decisions.FirstOrDefault(d => string.Equals(d.DecisionId, decisionId, StringComparison.Ordinal));
        if (linked != null && string.Equals(linked.Symbol, record.Symbol, StringComparison.Ordinal))
            return record;

        var recoveryId = $"{decisionId}:recovery:{record.Symbol}";
        var recoveryExisting = decisions.FirstOrDefault(d => string.Equals(d.DecisionId, recoveryId, StringComparison.Ordinal));
        if (recoveryExisting != null && string.Equals(recoveryExisting.Symbol, record.Symbol, StringComparison.Ordinal))
            return record with { DecisionId = recoveryId };

        var recovery = NewDecision(record.Symbol) with
        {
            DecisionId = recoveryId,
            GateStage = "recovery",
            ReasonCode = linked == null ? "missing_decision_link" : "mismatched_decision_link",
            Outcome = DecisionOutcome.Error,
            ReasonText = "E1 recovery: outcome decision link was missing or mismatched; synthetic decision created to preserve lifecycle evidence.",
            AiDisposition = AiDisposition.NotInvoked,
            LlmRole = string.Empty,
            BucketKey = "recovery",
            BucketLevel = "decision"
        };
        await _ledger.RecordDecisionAsync(recovery, ct);
        TradeLog.Warn("E1-DECISION-LINK-RECOVERED", record.Symbol,
            $"lifecycle={record.LifecycleId} decision={recoveryId} original_decision={decisionId} — создана recovery-связка для outcome");
        return record with { DecisionId = recoveryId };
    }

    private async Task RecordOutcomeAsync(OutcomeLedgerRecord record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(record.LifecycleId) || string.IsNullOrWhiteSpace(record.EntryIntentId))
        {
            // Phase 1.5: запись без идентичности — дефект продюсера, а не причина останавливать
            // reconcile/защиту исключением. Пропускаем и оставляем след для разбора.
            TradeLog.Warn("E1-OUTCOME-SKIPPED", record.Symbol,
                $"lifecycle='{record.LifecycleId}' entry_intent='{record.EntryIntentId}' — outcome без идентичности не записан");
            return;
        }
        // Blocker 8: каноническая external decision должна существовать до проверки связи,
        // иначе каждый проход плодит recovery-связку и новый конфликт после close.
        if (ExternalIdentity.IsExternal(record.DecisionId))
        {
            var decisions = await _ledger.LoadDecisionsAsync(ct);
            if (!decisions.Any(d => string.Equals(d.DecisionId, record.DecisionId, StringComparison.Ordinal)
                                    && string.Equals(d.Symbol, record.Symbol, StringComparison.Ordinal)))
            {
                var position = _positions.GetPositionById(record.LifecycleId);
                if (position != null) await EnsureExternalDecisionAsync(position, ct);
            }
        }
        record = await EnsureOutcomeDecisionLinkAsync(record, ct);
        await _gate.WaitAsync(ct);
        try
        {
            var existing = (await _ledger.LoadOutcomesAsync(ct))
                .FirstOrDefault(o => o.LifecycleId == record.LifecycleId);
            // Blocker 9: операторское разрешение — терминальное решение человека; автоматический
            // refresh/reconcile не имеет права откатить его обратно в неразобранный unresolved.
            if (existing != null && existing.IsOperatorResolved && !record.IsOperatorResolved)
            {
                _logger.LogDebug("E1 outcome {LifecycleId} operator-resolved ({Resolution}); skipping automatic rewrite",
                    record.LifecycleId, existing.OperatorResolution);
                return;
            }
            if (existing != null && existing.Status != OutcomeStatus.Unresolved)
            {
                // Final evidence is immutable. Repeated reconcile/protection passes are idempotent no-ops,
                // not conflicts: a rewrite here used to abort reconciliation and block all entries.
                _logger.LogDebug("E1 outcome {LifecycleId} already resolved as {Status}; skipping {Requested} rewrite",
                    record.LifecycleId, existing.Status, record.Status);
                return;
            }
            await _ledger.RecordOutcomeAsync(record, ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Blocker 8: явная причина незакрытого outcome. Уточнимый дефект evidence (estimated entry,
    /// невалидный initial risk, неопознанная комиссия) больше не роняет reconcile исключением —
    /// он виден как причина и удерживает запись в Unresolved/непригодной для статистики.
    /// </summary>
    private static string OutcomeUnresolvedReason(bool closed, bool entryIncomplete, bool feesKnown,
        decimal risk, bool protectionConfirmed, string protectionResolution)
    {
        var reasons = new List<string>();
        if (entryIncomplete) reasons.Add("entry-evidence-incomplete");
        if (!closed && !entryIncomplete) reasons.Add("position-open-or-partial");
        if (!feesKnown) reasons.Add("fee-evidence-missing");
        if (risk <= 0m) reasons.Add("initial-risk-invalid");
        if (!protectionConfirmed || string.IsNullOrWhiteSpace(protectionResolution))
            reasons.Add("protection-evidence-missing");
        return string.Join(";", reasons);
    }

    /// <summary>Blocker 8: lifecycle, у которых вход не подтверждён биржевой evidence.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _entryEvidenceGaps =
        new(StringComparer.Ordinal);

    /// <summary>Сколько lifecycle ждут подтверждения входа (0 = журнал подтверждает все входы).</summary>
    public int EntryEvidenceGapCount => _entryEvidenceGaps.Count;

    private void TrackEntryEvidence(string lifecycleId, bool incomplete)
    {
        if (string.IsNullOrWhiteSpace(lifecycleId)) return;
        if (incomplete) _entryEvidenceGaps[lifecycleId] = 0;
        else _entryEvidenceGaps.TryRemove(lifecycleId, out _);
    }

    /// <summary>
    /// Blocker 10: entry-evidence-gap — состояние ЖИВОГО lifecycle. Закрытые/исчезнувшие lifecycle
    /// не должны держать entry-freeze вечно (07.12: EXECUTION-STATE-BLOCKED e1:entry-evidence-gap
    /// жил 5.2 ч после terminal close). Операторский путь снятия — manual-entry/archive.
    /// </summary>
    public int PruneEntryEvidenceGaps(Func<string, bool> isLive)
    {
        if (isLive is null) return 0;
        var removed = 0;
        foreach (var id in _entryEvidenceGaps.Keys.ToArray())
        {
            bool live;
            try { live = isLive(id); }
            catch { live = true; }
            if (live) continue;
            if (_entryEvidenceGaps.TryRemove(id, out _)) removed++;
        }
        if (removed > 0)
            TradeLog.Info("E1-ENTRY-GAP-PRUNED", null,
                $"pruned={removed} remaining={_entryEvidenceGaps.Count} — lifecycle больше не жив: " +
                "entry-evidence-gap снят, вечный entry-freeze запрещён (unresolved остаётся в ledger)");
        return removed;
    }

    /// <summary>
    /// Blocker 9: структурное состояние терминального entry-evidence алерта по lifecycle.
    /// E1-алерты не дедуплицируются by design, но вечный повтор одной и той же терминальной
    /// записи (legacy BNB ×3001 за окно) — это спам, а не новое событие. Пишем один раз на
    /// изменение состояния (entry/exit/dust/reason/basis), а не на каждый refresh/reconcile.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _entryEvidenceAlertState =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Blocker 9: число активных unresolved lifecycle (EntryEvidenceIncomplete/незакрытый outcome,
    /// НЕ разобранных оператором). Видно в RECON-SUMMARY рядом с unresolved; критерий soak проверяет оба.
    /// Пересчитывается на каждом ReconcileAsync из ledger.
    /// </summary>
    public int E1UnresolvedCount { get; private set; }

    /// <summary>Blocker 9: однократный терминальный entry-evidence алерт на изменение состояния.</summary>
    private void AlertEntryEvidenceOnce(string lifecycleId, string symbol, string payload, string detail)
    {
        if (string.IsNullOrWhiteSpace(lifecycleId)) return;
        if (_entryEvidenceAlertState.TryGetValue(lifecycleId, out var prev) && string.Equals(prev, payload, StringComparison.Ordinal))
            return;
        _entryEvidenceAlertState[lifecycleId] = payload;
        TradeLog.Warn("E1-OUTCOME-ENTRY-EVIDENCE", symbol, detail);
    }

    /// <summary>
    /// Blocker 9: операторское разрешение терминального unresolved lifecycle ручной ценой входа.
    /// Запись остаётся Unresolved + EntryEvidenceIncomplete (операторская цена — не биржевая evidence,
    /// поэтому НЕ статистически пригодна и не validated net R), но помечается OperatorResolution=manual-entry:
    /// исключается из активных предупреждений и счётчика e1_unresolved. Gross/net пересчитываются от
    /// ручной цены как операторская оценка; RealizedNetR не публикуется (initial risk legacy неизвестен).
    /// </summary>
    public async Task<bool> ResolveManualEntryAsync(string lifecycleId, decimal manualEntryPrice, string? note, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(lifecycleId) || manualEntryPrice <= 0m) return false;
        await _gate.WaitAsync(ct);
        try
        {
            var outcomes = await _ledger.LoadOutcomesAsync(ct);
            var current = outcomes.FirstOrDefault(o => o.LifecycleId == lifecycleId);
            if (current == null || current.Status != OutcomeStatus.Unresolved || !current.EntryEvidenceIncomplete)
                return false;

            var fills = await _ledger.LoadFillsAsync(ct);
            var exit = SelectFills(fills, current.EntryIntentId, lifecycleId).Where(f => f.Role != FillRole.Entry).ToList();
            var exitQty = exit.Sum(f => f.Quantity);
            var dust = current.DustQuantity;
            var avgExit = WeightedPrice(exit);
            var exitFeesKnown = exit.All(f => f.FeeValuation != FeeValuation.Unvalued);
            var fees = exitFeesKnown ? exit.Sum(f => f.FeeQuote ?? 0m) : (decimal?)null;
            // Операторская оценка gross/net от ручной цены входа. Не validated net R.
            var gross = avgExit.HasValue && exitQty > 0m
                ? (current.Side == OrderSide.Buy ? avgExit.Value - manualEntryPrice : manualEntryPrice - avgExit.Value) * exitQty
                : (decimal?)null;
            var net = gross.HasValue && fees.HasValue ? gross.Value - fees.Value : (decimal?)null;

            var resolved = current with
            {
                OperatorResolution = "manual-entry",
                OperatorResolvedAtUtc = DateTime.UtcNow,
                OperatorNote = note ?? string.Empty,
                ManualEntryPrice = manualEntryPrice,
                EntryBasis = "manual",
                AverageEntryPrice = manualEntryPrice,
                EntryQuantity = exitQty + dust,
                RealizedGrossQuote = gross,
                RealizedFeesQuote = fees,
                RealizedNetQuote = net,
                RealizedNetR = null,
                InitialRiskQuote = null,
                UnresolvedReason = "entry-evidence-incomplete;operator-manual-entry"
            };
            await _ledger.RecordOutcomeAsync(resolved, ct);
            _entryEvidenceAlertState.TryRemove(lifecycleId, out _);
            TrackEntryEvidence(lifecycleId, false);
            E1UnresolvedCount = (await _ledger.LoadOutcomesAsync(ct)).Count(o => o.IsActiveUnresolved);
            TradeLog.Info("E1-OPERATOR-RESOLVED", current.Symbol,
                $"lifecycle={lifecycleId} resolution=manual-entry price={LogOptions.N(manualEntryPrice)} exit_qty={LogOptions.N(exitQty)} dust={LogOptions.N(dust)} " +
                "— оператор задал цену входа; запись исключена из e1_unresolved, остаётся не validated net R (операторская оценка)");
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Blocker 9: явная архивация терминального unresolved lifecycle. Запись остаётся в ledger
    /// (аудиторский след), но OperatorResolution=unresolved-archive исключает её из активных
    /// предупреждений, счётчика e1_unresolved и статистики. Требует заметку оператора.
    /// </summary>
    public async Task<bool> ArchiveUnresolvedAsync(string lifecycleId, string note, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(lifecycleId) || string.IsNullOrWhiteSpace(note)) return false;
        await _gate.WaitAsync(ct);
        try
        {
            var outcomes = await _ledger.LoadOutcomesAsync(ct);
            var current = outcomes.FirstOrDefault(o => o.LifecycleId == lifecycleId);
            if (current == null || current.Status != OutcomeStatus.Unresolved || !current.EntryEvidenceIncomplete)
                return false;

            var resolved = current with
            {
                OperatorResolution = "unresolved-archive",
                OperatorResolvedAtUtc = DateTime.UtcNow,
                OperatorNote = note,
                UnresolvedReason = "entry-evidence-incomplete;operator-archived"
            };
            await _ledger.RecordOutcomeAsync(resolved, ct);
            _entryEvidenceAlertState.TryRemove(lifecycleId, out _);
            TrackEntryEvidence(lifecycleId, false);
            E1UnresolvedCount = (await _ledger.LoadOutcomesAsync(ct)).Count(o => o.IsActiveUnresolved);
            TradeLog.Info("E1-OPERATOR-ARCHIVED", current.Symbol,
                $"lifecycle={lifecycleId} resolution=unresolved-archive — запись сохранена в ledger, исключена из e1_unresolved и статистики; note={note}");
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Blocker 10 (шаг 20): авто-замыкание ФАНТОМНЫХ lifecycle, созданных из собственных
    /// ордеров бота до фикса распознавания (06–07.12: DOGE/BNB/XRP). Такие записи не
    /// замыкаются собственными fills и вечно держат e1_unresolved > 0.
    /// Условие консервативное: lifecycle не жив, и ВСЯ его биржевая evidence (entry+exit)
    /// принадлежит боту — по префиксу, журналу намерений или durable BotOrderIds.
    /// Настоящие external/manual lifecycle не трогаем: для них операторский manual-entry/archive.
    /// Запись остаётся в ledger (аудиторский след) с AutoResolution=own-order-reclassified.
    /// </summary>
    public async Task<int> ReclassifyOwnOrderPhantomsAsync(
        Func<string, IEnumerable<long>>? botOrderIdsProvider = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var outcomes = await _ledger.LoadOutcomesAsync(ct);
            var active = outcomes.Where(o => o.IsActiveUnresolved).ToList();
            if (active.Count == 0) return 0;

            var fills = await _ledger.LoadFillsAsync(ct);
            var knownClientIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var intent in await _journal.LoadAsync(ct))
                if (!string.IsNullOrWhiteSpace(intent.ClientOrderId)) knownClientIds.Add(intent.ClientOrderId);

            var reclassified = 0;
            foreach (var o in active)
            {
                ct.ThrowIfCancellationRequested();
                // Живой lifecycle — не фантом по определению: его ещё сопровождает движок.
                if (_positions.GetPositionById(o.LifecycleId) != null) continue;

                var knownOrderIds = new HashSet<long>();
                if (botOrderIdsProvider != null)
                {
                    try { foreach (var id in botOrderIdsProvider(o.Symbol).Where(x => x > 0)) knownOrderIds.Add(id); }
                    catch { /* провайдер не критичен: остаёмся на префиксах/журнале */ }
                }

                var linked = SelectFills(fills, o.EntryIntentId, o.LifecycleId);
                if (!PhantomLifecyclePolicy.IsPhantom(linked.Select(f => f.ClientOrderId), knownClientIds, knownOrderIds))
                    continue;

                var resolved = o with
                {
                    AutoResolution = PhantomLifecyclePolicy.OwnOrderResolution,
                    AutoResolvedAtUtc = DateTime.UtcNow,
                    UnresolvedReason = string.IsNullOrWhiteSpace(o.UnresolvedReason)
                        ? PhantomLifecyclePolicy.OwnOrderResolution
                        : o.UnresolvedReason + ";" + PhantomLifecyclePolicy.OwnOrderResolution
                };
                await _ledger.RecordOutcomeAsync(resolved, ct);
                TrackEntryEvidence(o.LifecycleId, false);
                _entryEvidenceAlertState.TryRemove(o.LifecycleId, out _);
                TradeLog.Info("E1-PHANTOM-RECLASSIFIED", o.Symbol,
                    $"lifecycle={o.LifecycleId} fills={linked.Count} resolution={PhantomLifecyclePolicy.OwnOrderResolution} " +
                    "— вся биржевая evidence принадлежит собственным ордерам бота: фантомный external lifecycle " +
                    "закрыт автоматически, исключён из e1_unresolved (запись сохранена в ledger)");
                reclassified++;
            }

            if (reclassified > 0)
                E1UnresolvedCount = (await _ledger.LoadOutcomesAsync(ct)).Count(o => o.IsActiveUnresolved);
            return reclassified;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Blocker 9: список активных unresolved lifecycle для операторского UI/разбора.</summary>
    public async Task<IReadOnlyList<OutcomeLedgerRecord>> GetActiveUnresolvedAsync(CancellationToken ct = default)
    {
        var outcomes = await _ledger.LoadOutcomesAsync(ct);
        return outcomes.Where(o => o.IsActiveUnresolved).OrderBy(o => o.Symbol, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<FillLedgerRecord> SelectFills(IReadOnlyList<FillLedgerRecord> fills, string? entryIntentId, string? positionId)
    {
        var linked = fills.Where(f =>
            (entryIntentId != null && f.EntryIntentId == entryIntentId) ||
            (positionId != null && f.PositionId == positionId)).ToList();
        // Prefer authoritative exchange trades; ignore cumulative fallback for the same order once trades exist.
        var byOrder = linked.GroupBy(f => f.ClientOrderId, StringComparer.OrdinalIgnoreCase);
        var result = new List<FillLedgerRecord>();
        foreach (var g in byOrder)
        {
            var exchange = g.Where(f => f.Evidence == FillEvidence.ExchangeTrade).ToList();
            result.AddRange(exchange.Count > 0 ? exchange : g.ToList());
        }
        return result;
    }

    private static decimal? WeightedPrice(List<FillLedgerRecord> fills)
    {
        var qty = fills.Sum(f => f.Quantity);
        return qty > 0 ? fills.Sum(f => f.Quantity * f.AverageFillPrice) / qty : null;
    }

    private static string ProtectionIdentity(ProtectiveOrderList p) =>
        p.OrderListId > 0 ? $"oco:{p.OrderListId}" : $"oco-client:{p.ListClientOrderId}";

    private static Dictionary<string, string> GateVersions() => new()
    {
        ["e1"] = "1", ["risk"] = "1", ["liquidity"] = "1", ["portfolio"] = "1", ["symbol-policy"] = "1",
        // Phase 2.6: версия external-lifecycle контракта (Blocker 7/8) — бакеты до и после
        // chunked myTrades / canonical identity несравнимы.
        ["external"] = ExternalPositionService.ContractVersion,
        // 1.6: версия формул индикаторов. В записях до фикса ключа нет (v1) —
        // такие бакеты решений несравнимы с собранными на v2.
        ["indicators"] = AITradingSystem.Core.Indicators.IndicatorFormulaVersion.Version
    };

    private string QuoteOf(string symbol) =>
        SymbolNaming.TrySplit(symbol, _config.Trading.QuoteAssets, out _, out var quote) ? quote : "USDT";

    private static bool feeAssetKnown(string asset) => !string.IsNullOrWhiteSpace(asset);

    private static decimal Dec(string? s) =>
        decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0m;

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32].ToLowerInvariant();

    private static string StableId(string prefix, params string[] parts) =>
        prefix + "-" + Hash(string.Join('|', parts))[..32];
}

/// <summary>Mutable per-pass decision context. One final decision is recorded for every gate pass.</summary>
public sealed class E1DecisionContext
{
    private readonly E1Runtime _runtime;
    private readonly DecisionLedgerRecord _record;
    private bool _recorded;
    public Dictionary<string, decimal> Features { get; } = new();
    public Dictionary<string, string> EventFlags { get; } = new();
    public string DecisionId => _record.DecisionId;
    public EngineScore? PreScore { get; set; }
    public TradingSignal? Signal { get; set; }
    public AiDisposition AiDisposition { get; set; } = AiDisposition.NotInvoked;
    public string LlmRole { get; set; } = string.Empty;
    public DateTime? CandleCloseUtc { get; set; }
    public string DataSnapshotHash { get; set; } = string.Empty;

    public E1DecisionContext(E1Runtime runtime, string symbol)
    {
        _runtime = runtime;
        _record = runtime.NewDecision(symbol);
    }

    public async Task RejectAsync(string stage, string reasonCode, string text, CancellationToken ct = default) =>
        await RecordAsync(stage, reasonCode, DecisionOutcome.Reject, text, ct);

    public async Task HoldAsync(string stage, string reasonCode, string text, CancellationToken ct = default) =>
        await RecordAsync(stage, reasonCode, DecisionOutcome.Hold, text, ct);

    public async Task AllowAsync(string stage, string reasonCode, string text, CancellationToken ct = default) =>
        await RecordAsync(stage, reasonCode, DecisionOutcome.Allow, text, ct);

    public async Task ErrorAsync(string stage, string reasonCode, string text, CancellationToken ct = default) =>
        await RecordAsync(stage, reasonCode, DecisionOutcome.Error, text, ct);

    private async Task RecordAsync(string stage, string code, DecisionOutcome outcome, string text, CancellationToken ct)
    {
        if (_recorded) return;
        _recorded = true;
        var signal = Signal;
        var final = _record with
        {
            GateStage = stage,
            ReasonCode = code,
            Outcome = outcome,
            ReasonText = text,
            CandleCloseUtc = CandleCloseUtc,
            EngineDirection = PreScore?.DirectionName ?? string.Empty,
            EnginePrior = PreScore?.PriorConfidence,
            ModelAction = signal?.Action.ToString(),
            ModelConfidence = signal?.ModelConfidence,
            FinalConfidence = signal?.Confidence,
            AiDisposition = AiDisposition,
            LlmRole = LlmRole,
            DataSnapshotHash = DataSnapshotHash,
            Features = new Dictionary<string, decimal>(Features),
            EventFlags = new Dictionary<string, string>(EventFlags),
            EstimatorVersion = "e1-runtime-1",
            BucketKey = signal?.Action.ToString() ?? "none",
            BucketLevel = "decision"
        };
        if (signal != null)
        {
            final.Features["final_confidence"] = signal.Confidence;
            final.Features["model_confidence"] = signal.ModelConfidence;
            if (signal.EngineConfidence.HasValue) final.Features["engine_confidence"] = signal.EngineConfidence.Value;
            if (signal.EntryPrice.HasValue) final.Features["signal_entry_price"] = signal.EntryPrice.Value;
            if (signal.StopLoss.HasValue) final.Features["signal_stop_loss"] = signal.StopLoss.Value;
            if (signal.TakeProfit.HasValue) final.Features["signal_take_profit"] = signal.TakeProfit.Value;
        }
        await _runtime.RecordDecisionAsync(final, ct);
    }
}
