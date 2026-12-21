using AITradingSystem.Common.Configuration;
using AITradingSystem.Common.Logging;
using AITradingSystem.Core.Models.Enums;
using AITradingSystem.Core.Models.Trading;
using AITradingSystem.Data.Binance;
using AITradingSystem.Data.Storage;
using AITradingSystem.Services.Monitoring;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace AITradingSystem.Services.Trading;

/// <summary>
/// P0.5: реконсиляция с биржей + user-data stream.
///  - listenKey: создание, keepalive, пересоздание при обрыве/истечении, health-check;
///  - стартовая и пост-реконнектная инвентаризация: открытые ордера/OCO против positions.json;
///  - применение филлов защитных ног к позициям/истории/балансу без повторного MARKET;
///  - подхват сиротских позиций бота из журнала намерений и исполненных entry-ордеров;
///  - снятие сиротских ордеров/OCO бота (внешние ордера не трогаем);
///  - учёт частичных филлов через кумулятив ордера и durable-леджер Position.AppliedExchangeFills.
/// P0.4: явная проверка поддержки user-data stream в окружении, режим POLLING-FALLBACK с интервалом,
/// fail-closed по неизвестному состоянию ордеров/позиций (IsExecutionStateTrusted) и журнал RECON-*.
/// </summary>
public sealed class ReconciliationService : IAsyncDisposable
{
    private readonly TradingConfig _config;
    private readonly IBinanceRestClient _rest;
    private readonly IBinanceWebSocketClient _ws;
    private readonly PositionManager _positions;
    private readonly ExecutionQueue _executionQueue;
    private readonly IExecutionJournal _journal;
    private readonly MetricsCollector _metrics;
    private readonly ILogger<ReconciliationService> _logger;
    private readonly E1Runtime? _e1;

    private CancellationTokenSource? _cts;
    private Task? _keepAliveLoop;
    private Task? _healthLoop;
    private Task? _pollingLoop;
    private string? _listenKey;

    /// <summary>P0.4: результат явной проверки поддержки user-data stream в текущем окружении.</summary>
    public bool UserDataStreamProbeCompleted { get; private set; }
    public bool IsUserDataStreamSupported { get; private set; }
    private string _executionMode = "UNKNOWN";
    private readonly ConcurrentDictionary<string, byte> _unresolvedStateReasons = new(StringComparer.Ordinal);

    /// <summary>P0.4: момент последней успешной реконсиляции — основа доверия к состоянию исполнения.</summary>
    public DateTime LastSuccessfulReconcileUtc { get; private set; }

    /// <summary>
    /// Phase 1.5: торговый контур сообщает о недостоверном состоянии lifecycle (исчерпаны
    /// принудительные закрытия, аномалия «продано больше купленного», отложенная evidence).
    /// Это freeze входов и алерт, а не исключение, останавливающее сопровождение позиций.
    /// </summary>
    public void FlagUnresolvedState(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return;
        _unresolvedStateReasons[reason] = 0;
        TradeLog.ExecutionStateBlocked(reason);
    }

    /// <summary>Снять подтверждённое реконсиляцией неизвестное состояние (например terminal OCO разобрана).</summary>
    public void ResolveUnresolvedState(string reasonPrefix)
    {
        foreach (var key in _unresolvedStateReasons.Keys.Where(k => k.StartsWith(reasonPrefix, StringComparison.Ordinal)).ToArray())
            _unresolvedStateReasons.TryRemove(key, out _);
    }

    /// <summary>P0.4: STREAM | POLLING-FALLBACK | UNAVAILABLE | PAPER | DISABLED.</summary>
    public string ExecutionMode => _executionMode;

    /// <summary>
    /// P0.4: можно ли доверять состоянию ордеров/позиций. Ложь = freeze entries, не угадывать.
    /// </summary>
    public bool IsExecutionStateTrusted =>
        EvaluateExecutionTrust(
            _config.PaperTradingMode, _rest.HasApiKeys, _config.UserDataStreamEnabled,
            _ws.IsUserDataStreamConnected, _config.UserDataPollingFallbackEnabled,
            LastSuccessfulReconcileUtc, DateTime.UtcNow, _config.ExecutionStateMaxStalenessSeconds,
            _unresolvedStateReasons.Count, out _);

    /// <summary>P0.4: причина недоверия к состоянию исполнения (для журнала отказов).</summary>
    public string ExecutionStateBlockReason =>
        EvaluateExecutionTrust(
            _config.PaperTradingMode, _rest.HasApiKeys, _config.UserDataStreamEnabled,
            _ws.IsUserDataStreamConnected, _config.UserDataPollingFallbackEnabled,
            LastSuccessfulReconcileUtc, DateTime.UtcNow, _config.ExecutionStateMaxStalenessSeconds,
            _unresolvedStateReasons.Count, out var reason)
            ? string.Empty
            : reason;

    /// <summary>
    /// P0.4: чистая политика fail-closed. Отправленный REST-запрос сам по себе не доказывает исполнение:
    /// нужна либо живая лента executionReport, либо свежая успешная реконсиляция в polling-режиме.
    /// </summary>
    public static bool EvaluateExecutionTrust(
        bool paperMode, bool hasApiKeys, bool streamEnabled, bool streamConnected,
        bool pollingFallbackEnabled, DateTime lastSuccessfulReconcileUtc, DateTime nowUtc,
        int maxStalenessSeconds, int unresolvedIssues, out string reason)
    {
        if (unresolvedIssues > 0)
        {
            reason = $"unknown-order-or-position-state:{unresolvedIssues}";
            return false;
        }

        // Paper/без ключей/контур выключен — реального биржевого состояния нет.
        if (paperMode || !hasApiKeys || !streamEnabled)
        {
            reason = string.Empty;
            return true;
        }

        if (lastSuccessfulReconcileUtc == default)
        {
            reason = "no-successful-reconciliation";
            return false;
        }

        var age = (nowUtc - lastSuccessfulReconcileUtc).TotalSeconds;
        if (streamConnected)
        {
            // Стрим жив, но состояние всё равно должно быть сверено хотя бы раз и не быть древним.
            if (age > maxStalenessSeconds * 4)
            {
                reason = $"execution-state-stale:{age:F0}s";
                return false;
            }
            reason = string.Empty;
            return true;
        }

        if (!pollingFallbackEnabled)
        {
            reason = "user-data-stream-down-without-polling-fallback";
            return false;
        }

        if (age > maxStalenessSeconds)
        {
            reason = $"execution-state-stale:{age:F0}s";
            return false;
        }

        reason = string.Empty;
        return true;
    }
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    private readonly SemaphoreSlim _listenKeyLock = new(1, 1);

    /// <summary>Колбэки движка: применить биржевой филл к позиции и подхватить сиротскую позицию.</summary>
    private Func<Position, ExecutionReport, string, CancellationToken, Task<bool>>? _applyExchangeFill;
    private Func<Position, CancellationToken, Task>? _adoptOrphanPosition;
    /// <summary>Blocker 10: durable BotOrderIds (символ → свои биржевые orderId) из external-леджера.</summary>
    private Func<string, IEnumerable<long>>? _botOrderIdsProvider;

    public ReconciliationReport? LastReport { get; private set; }
    public bool IsRunning => _cts is { IsCancellationRequested: false };

    /// <summary>
    /// Blocker 10: единый источник префиксов — BotOrderIdentity (Core), включая e1-.
    /// Локальный список без e1- превращал собственные resting-входы в EXTERNAL-ORDER.
    /// </summary>
    private static IReadOnlyList<string> EntryPrefixes => BotOrderIdentity.EntryPrefixes;

    public sealed record ReconciliationReport(
        DateTime AtUtc,
        int PositionsChecked,
        int OrphanOcoLists,
        int OrphanOrders,
        int ExternalOrders,
        int ProtectionMissing,
        IReadOnlyList<string> Findings,
        int ActiveEntries = 0, int SkippedActiveEntryCancels = 0, int UnresolvedEntries = 0)
    {
        public int TotalIssues => OrphanOcoLists + OrphanOrders + ProtectionMissing + UnresolvedEntries;
    }

    public ReconciliationService(
        TradingConfig config,
        IBinanceRestClient rest,
        IBinanceWebSocketClient ws,
        PositionManager positions,
        ExecutionQueue executionQueue,
        IExecutionJournal journal,
        MetricsCollector metrics,
        ILogger<ReconciliationService> logger,
        E1Runtime? e1 = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _rest = rest ?? throw new ArgumentNullException(nameof(rest));
        _ws = ws ?? throw new ArgumentNullException(nameof(ws));
        _positions = positions ?? throw new ArgumentNullException(nameof(positions));
        _executionQueue = executionQueue ?? throw new ArgumentNullException(nameof(executionQueue));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _e1 = e1;
    }

    /// <summary>Подключить колбэки движка до StartAsync.</summary>
    public void Configure(
        Func<Position, ExecutionReport, string, CancellationToken, Task<bool>> applyExchangeFill,
        Func<Position, CancellationToken, Task> adoptOrphanPosition,
        Func<string, IEnumerable<long>>? botOrderIdsProvider = null)
    {
        _botOrderIdsProvider = botOrderIdsProvider;
        _applyExchangeFill = applyExchangeFill ?? throw new ArgumentNullException(nameof(applyExchangeFill));
        _adoptOrphanPosition = adoptOrphanPosition ?? throw new ArgumentNullException(nameof(adoptOrphanPosition));
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (IsRunning) return;

        if (_config.PaperTradingMode || !_rest.HasApiKeys || !_config.UserDataStreamEnabled)
        {
            _executionMode = _config.PaperTradingMode ? "PAPER" : "DISABLED";
            TradeLog.ExecutionMode(_executionMode,
                $"paper={_config.PaperTradingMode} keys={_rest.HasApiKeys} enabled={_config.UserDataStreamEnabled}",
                _config.UserDataPollingIntervalSeconds);
            // Инвентаризация всё равно полезна в live без stream; в paper — нет.
            if (!_config.PaperTradingMode && _rest.HasApiKeys)
                await ReconcileAsync(ct, "startup-no-stream");
            return;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            await ConnectUserDataAsync(_cts.Token);
            _keepAliveLoop = Task.Run(() => KeepAliveLoopAsync(_cts.Token), _cts.Token);
            _healthLoop = Task.Run(() => HealthLoopAsync(_cts.Token), _cts.Token);
            SetExecutionMode("STREAM", "user-data-stream-connected");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // P0.4: недоступность stream — не «тихое продолжение», а явный режим с политикой fail-closed.
            TradeLog.Warn("USER-DATA-FAIL", null, "user-data stream не поднят", ex);
            EnterDegradedMode($"start-failed:{ex.GetType().Name}", _cts.Token);
        }

        await ReconcileAsync(ct, "startup");
    }

    /// <summary>P0.4: явный режим исполнения и его причина в trade-log.</summary>
    private void SetExecutionMode(string mode, string reason)
    {
        _executionMode = mode;
        TradeLog.ExecutionMode(mode, reason, _config.UserDataPollingIntervalSeconds);
    }

    /// <summary>
    /// P0.4: stream недоступен. Если polling разрешён — переходим на периодическую REST-реконсиляцию,
    /// иначе состояние исполнения считается неизвестным и входы запрещаются.
    /// </summary>
    private void EnterDegradedMode(string reason, CancellationToken ct)
    {
        if (_config.UserDataPollingFallbackEnabled)
        {
            SetExecutionMode("POLLING-FALLBACK", reason);
            if (_pollingLoop is null && _cts is { IsCancellationRequested: false })
                _pollingLoop = Task.Run(() => PollingLoopAsync(ct), ct);
            return;
        }

        SetExecutionMode("UNAVAILABLE", reason);
        if (_config.UserDataStreamRequiredForEntries)
            TradeLog.ExecutionStateBlocked("user-data-stream-down-without-polling-fallback");
    }

    /// <summary>P0.4: polling-fallback — периодическая реконсиляция вместо executionReport.</summary>
    private async Task PollingLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_config.UserDataPollingIntervalSeconds));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_ws.IsUserDataStreamConnected)
                {
                    SetExecutionMode("STREAM", "user-data-stream-restored");
                    return;
                }

                _metrics.RecordPollingFallbackReconcile();
                await ReconcileAsync(ct, "polling-fallback");
            }
        }
        catch (OperationCanceledException) { /* остановка */ }
    }

    private async Task ConnectUserDataAsync(CancellationToken ct)
    {
        // P0.4: явная проверка поддержки user-data stream в Demo/Testnet/Live (410 = окружение не поддерживает).
        try
        {
            _listenKey = await _rest.CreateListenKeyAsync(ct);
        }
        catch (BinanceApiException ex)
        {
            UserDataStreamProbeCompleted = true;
            IsUserDataStreamSupported = false;
            _metrics.RecordUserDataStreamProbe(supported: false);
            TradeLog.UserDataProbe(_rest.EnvironmentName, false, ex.HttpStatus, ex.ApiCode, ex.ApiMessage);
            throw;
        }

        _ws.OnExecutionReport -= OnExecutionReport;
        _ws.OnExecutionReport += OnExecutionReport;
        await _ws.ConnectUserDataStreamAsync(_listenKey, ct);

        UserDataStreamProbeCompleted = true;
        IsUserDataStreamSupported = true;
        _metrics.RecordUserDataStreamProbe(supported: true);
        TradeLog.UserDataProbe(_rest.EnvironmentName, true, null, null, "listenKey+socket ok");
        TradeLog.UserDataStart(_config.UserDataKeepAliveMinutes, _config.UserDataStreamHealthCheckSeconds);
    }

    private async Task RecreateListenKeyAsync(CancellationToken ct)
    {
        await _listenKeyLock.WaitAsync(ct);
        try
        {
            if (!IsRunning || ct.IsCancellationRequested) return;
            TradeLog.Warn("USER-DATA-RECREATE", null, "пересоздаю listenKey и переподключаю user-data stream");
            try { await _ws.DisconnectUserDataStreamAsync(); } catch { /* best effort */ }
            if (_listenKey != null)
            {
                try { await _rest.CloseListenKeyAsync(_listenKey); } catch { /* истечёт сам */ }
            }
            await ConnectUserDataAsync(ct);
            _metrics.RecordListenKeyRecreation();
            SetExecutionMode("STREAM", "listenKey-recreated");
            await ReconcileAsync(ct, "listenKey-recreated");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            TradeLog.Error("USER-DATA-RECREATE-FAIL", null, "не удалось пересоздать listenKey", ex);
        }
        finally
        {
            _listenKeyLock.Release();
        }
    }

    public async Task<ReconciliationReport?> ReconcileAsync(CancellationToken ct = default) =>
        await ReconcileAsync(ct, "manual");

    public async Task<ReconciliationReport?> ReconcileAsync(CancellationToken ct, string trigger)
    {
        if (_config.PaperTradingMode || !_rest.HasApiKeys) return null;

        var positionsSnapshot = _positions.GetOpenPositions();
        TradeLog.ReconStart(trigger, positionsSnapshot.Count);
        // Пересчитываем только transient recon/e1-причины; sticky-причины (protection-gone,
        // forced-close-exhausted, oversell) живут до явного подтверждения/разбора.
        foreach (var key in _unresolvedStateReasons.Keys.Where(k =>
                     k.StartsWith("recon:", StringComparison.Ordinal) ||
                     k.StartsWith("e1:", StringComparison.Ordinal) ||
                     k.StartsWith("execution-intents:", StringComparison.Ordinal)).ToArray())
            _unresolvedStateReasons.TryRemove(key, out _);

        try
        {
            var openOrders = await _rest.GetOpenOrdersAsync(ct: ct);
            var openLists = await _rest.GetOpenOrderListsAsync(ct: ct);

            var activeEntries = _executionQueue.ActiveEntries.Snapshot();
            // Blocker 10: распознавание «свой» = префиксы ∪ durable журнал ∪ активные входы ∪ BotOrderIds.
            var journalIntents = await _journal.LoadAsync(ct);
            var knownBotClientIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var i in journalIntents)
                if (!string.IsNullOrWhiteSpace(i.ClientOrderId)) knownBotClientIds.Add(i.ClientOrderId);
            foreach (var e in activeEntries)
                if (!string.IsNullOrWhiteSpace(e.ClientOrderId)) knownBotClientIds.Add(e.ClientOrderId);
            var knownBotOrderIds = new HashSet<long>();
            foreach (var pos in positionsSnapshot)
            {
                if (long.TryParse(pos.OpeningOrderId, out var opening) && opening > 0) knownBotOrderIds.Add(opening);
                var snap = pos.SnapshotProtection();
                foreach (var prot in snap.History.Concat(snap.Current != null ? new[] { snap.Current } : Array.Empty<ProtectiveOrderList>()))
                {
                    if (prot.StopOrderId > 0) knownBotOrderIds.Add(prot.StopOrderId);
                    if (prot.TakeProfitOrderId > 0) knownBotOrderIds.Add(prot.TakeProfitOrderId);
                    foreach (var id in prot.OrderIds.Where(x => x > 0)) knownBotOrderIds.Add(id);
                }
                if (_botOrderIdsProvider is null) continue;
                try { foreach (var id in _botOrderIdsProvider(pos.Symbol).Where(x => x > 0)) knownBotOrderIds.Add(id); }
                catch (Exception ex) { _logger.LogDebug(ex, "BotOrderIds provider failed for {Symbol}", pos.Symbol); }
            }
            var report = Classify(positionsSnapshot, openOrders, openLists, activeEntries, null, knownBotClientIds, knownBotOrderIds);
            LastReport = report;
            _metrics.RecordReconciliation(report.TotalIssues);

            foreach (var finding in report.Findings)
                TradeLog.ReconFinding(finding);

            await RemediateAsync(positionsSnapshot, openOrders, openLists, ct, activeEntries,
                journalIntents, knownBotClientIds, knownBotOrderIds);
            foreach (var pending in _executionQueue.UnresolvedIntents)
                FlagUnresolvedState($"execution-intents:{pending.Symbol}:{pending.ClientOrderId}");
            if (_e1 != null)
            {
                await _e1.ReconcileAsync(ct);
                // Blocker 10: entry-evidence-gap задуман только для ЖИВЫХ позиций; закрытый lifecycle
                // не имеет права держать вечный entry-freeze (лог 07.12: 5.2 ч после terminal close).
                _e1.PruneEntryEvidenceGaps(id => _positions.GetPositionById(id) != null);
                // Blocker 10 (шаг 20): уже созданные фантомные lifecycle из своих ордеров
                // замыкаются автоматически — e1_unresolved не должен висеть из-за старой ошибки.
                await _e1.ReclassifyOwnOrderPhantomsAsync(_botOrderIdsProvider, ct);
                // Phase 1.5: журнал не догнал биржевые факты — входы запрещены, но закрытие/защита работают.
                if (_e1.EvidencePendingCount > 0 && _config.EvidenceFailureFreezesEntries)
                {
                    FlagUnresolvedState("e1:evidence-pending");
                    TradeLog.Warn("E1-EVIDENCE-PENDING", null,
                        $"pending={_e1.EvidencePendingCount} failures={_e1.EvidenceFailureCount} — входы заблокированы до догона evidence");
                }
                // Blocker 8: потерянная evidence и неподтверждённый вход — тоже неизвестное состояние.
                // Защита и закрытие продолжают работать, но новые входы запрещены до разбора.
                if (_e1.EvidenceDeadLetterCount > 0 && _config.EvidenceFailureFreezesEntries)
                {
                    FlagUnresolvedState("e1:evidence-dead-letter");
                    TradeLog.Error("E1-EVIDENCE-ABANDONED", null,
                        $"dead_letter={_e1.EvidenceDeadLetterCount} abandoned={_e1.EvidenceAbandonedCount} — часть evidence не принята журналом; входы заблокированы, нужен ручной разбор");
                }
                if (_e1.EntryEvidenceGapCount > 0 && _config.EvidenceFailureFreezesEntries)
                {
                    FlagUnresolvedState("e1:entry-evidence-gap");
                    TradeLog.Warn("E1-OUTCOME-ESTIMATE", null,
                        $"lifecycles={_e1.EntryEvidenceGapCount} — вход не подтверждён биржевой историей: net R не публикуется, входы заблокированы");
                }
            }

            // P0.4: успех фиксируется только если не осталось неразрешённых состояний.
            var unresolved = _unresolvedStateReasons.Count;
            if (unresolved == 0)
                LastSuccessfulReconcileUtc = DateTime.UtcNow;
            else
                TradeLog.ExecutionStateBlocked($"unknown-order-or-position-state:{unresolved}");

            // Blocker 9: e1_unresolved виден рядом с unresolved; критерий soak проверяет оба.
            var e1Unresolved = _e1?.E1UnresolvedCount ?? 0;
            TradeLog.ReconSummary(report.PositionsChecked, report.OrphanOcoLists, report.OrphanOrders,
                report.ExternalOrders, report.ProtectionMissing, unresolved, IsExecutionStateTrusted,
                report.ActiveEntries, report.SkippedActiveEntryCancels, e1Unresolved);



            return report;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // P0.4: неизвестное состояние — freeze entries, а не оптимистичное продолжение.
            FlagUnresolvedState("recon:failed");
            _metrics.RecordReconciliationFailure();
            TradeLog.ReconFail(trigger, ex.Message, ex);
            TradeLog.ExecutionStateBlocked("reconciliation-failed");
            return null;
        }
    }

    /// <summary>
    /// Чистая классификация: известные защиты — по id связки/ног из Position.Protection;
    /// ордера бота — по префиксам clientOrderId; всё прочее — внешние (не трогаем).
    /// </summary>
    public static ReconciliationReport Classify(
        IReadOnlyList<Position> positions,
        IReadOnlyList<Order> openOrders,
        IReadOnlyList<ProtectiveOrderList> openLists,
        IReadOnlyList<ActiveEntryIntent>? activeEntries = null,
        DateTime? nowUtc = null,
        IEnumerable<string>? knownBotClientOrderIds = null,
        IEnumerable<long>? knownBotOrderIds = null)
    {
        var findings = new List<string>();
        var knownListIds = new HashSet<long>();
        var knownOrderIds = new HashSet<long>();
        var knownClientIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pos in positions)
        {
            if (pos.Protection is not { } prot || !prot.IsLive) continue;
            knownListIds.Add(prot.OrderListId);
            knownOrderIds.Add(prot.StopOrderId);
            knownOrderIds.Add(prot.TakeProfitOrderId);
            foreach (var id in prot.OrderIds) knownOrderIds.Add(id);
            if (prot.ListClientOrderId.Length > 0) knownClientIds.Add(prot.ListClientOrderId);
            if (prot.StopClientOrderId.Length > 0) knownClientIds.Add(prot.StopClientOrderId);
            if (prot.TakeProfitClientOrderId.Length > 0) knownClientIds.Add(prot.TakeProfitClientOrderId);
        }

        var openListIds = openLists.Select(l => l.OrderListId).ToHashSet();

        var orphanOco = 0;
        foreach (var list in openLists)
        {
            if (knownListIds.Contains(list.OrderListId)) continue;
            orphanOco++;
            findings.Add($"ORPHAN-OCO: связка {list.OrderListId} ({list.Symbol}) на бирже не принадлежит ни одной позиции бота");
        }

        var orphanOrders = 0;
        var externalOrders = 0;
        var activeCount = 0;
        var skipped = 0;
        var unresolvedEntries = 0;
        var entries = activeEntries ?? Array.Empty<ActiveEntryIntent>();
        var now = nowUtc ?? DateTime.UtcNow;
        foreach (var order in openOrders)
        {
            if (knownOrderIds.Contains(order.BinanceOrderId) || knownClientIds.Contains(order.ClientOrderId))
                continue;

            if (IsBotOrder(order, knownBotClientOrderIds, knownBotOrderIds))
            {
                if (EntryPrefixes.Any(p => order.ClientOrderId.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    var entry = entries.FirstOrDefault(x => x.ClientOrderId.Equals(order.ClientOrderId, StringComparison.OrdinalIgnoreCase)
                        && x.Symbol.Equals(order.Symbol, StringComparison.OrdinalIgnoreCase));
                    var action = ActiveEntryRegistry.Evaluate(entry, order, now);
                    if (action == EntryReconciliationAction.SkipActive)
                    {
                        activeCount++; skipped++;
                        findings.Add($"ACTIVE-ENTRY: {order.ClientOrderId} ({order.Symbol}) owner={entry!.OwnerId} remaining_s={Math.Max(0, (entry.DeadlineUtc-now).TotalSeconds):F1} filled={order.ExecutedQuantity} protection_required={order.ExecutedQuantity > 0}");
                        continue;
                    }
                    if (action == EntryReconciliationAction.IgnoreTerminal) continue;
                    if (action == EntryReconciliationAction.ResolveUnresolved)
                    {
                        unresolvedEntries++;
                        findings.Add($"UNRESOLVED-ENTRY: {order.ClientOrderId} ({order.Symbol}) submission/ownership state is uncertain");
                        continue;
                    }
                    findings.Add($"ENTRY-{action}: {order.ClientOrderId} ({order.Symbol})");
                }
                orphanOrders++;
                findings.Add($"ORPHAN-ORDER: ордер бота {order.ClientOrderId} ({order.Symbol}) открыт без позиции/защиты в снапшоте");
            }
            else
            {
                externalOrders++;
                findings.Add($"EXTERNAL-ORDER: ордер {order.ClientOrderId} ({order.Symbol}) поставлен не ботом — не трогаем");
            }
        }

        var protectionMissing = 0;
        foreach (var pos in positions)
        {
            if (pos.Protection is not { } prot || !prot.IsLive) continue;
            if (openListIds.Contains(prot.OrderListId)) continue;
            protectionMissing++;
            findings.Add($"PROTECTION-MISSING: у позиции {pos.Symbol} ({pos.Id}) связка {prot.OrderListId} исчезла с биржи — " +
                         "возможно, стоп/тейк сработал пока процесс был мёртв");
        }

        return new ReconciliationReport(DateTime.UtcNow, positions.Count,
            orphanOco, orphanOrders, externalOrders, protectionMissing, findings, activeCount, skipped, unresolvedEntries);
    }

    /// <summary>Blocker 10: префикс ∪ durable журнал/активные входы ∪ BotOrderIds.</summary>
    private static bool IsBotOrder(Order order,
        IEnumerable<string>? knownBotClientOrderIds = null, IEnumerable<long>? knownBotOrderIds = null) =>
        BotOrderIdentity.IsBotOrder(order.ClientOrderId, order.BinanceOrderId, knownBotClientOrderIds, knownBotOrderIds);

    private static bool HasActiveEntry(IEnumerable<ActiveEntryIntent> entries, string clientOrderId) =>
        entries.Any(x => x.ClientOrderId.Equals(clientOrderId, StringComparison.OrdinalIgnoreCase)
                         && !x.IsTerminal && !x.LifecycleCompleted);

    /// <summary>
    /// Blocker 10: bounded retry подтверждения ордера по origClientOrderId.
    /// null = биржа не знает ключ после всех попыток (приговор намерению — только вне submit-grace).
    /// </summary>
    private async Task<Order?> TryConfirmOrderAsync(string symbol, string clientOrderId, CancellationToken ct)
    {
        var attempts = Math.Max(1, _config.ReconciliationIntentConfirmAttempts);
        var delay = Math.Max(0, _config.ReconciliationIntentConfirmRetryMs);
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try { return await _rest.GetOrderAsync(symbol, clientOrderId, ct); }
            catch (BinanceApiException ex) when (ex.IsUnknownOrderOrList)
            {
                if (attempt == attempts) return null;
                if (delay > 0) await Task.Delay(delay, ct);
            }
        }
        return null;
    }

    /// <summary>
    /// Blocker 10: объём подхвата — sellable (free-баланс базового актива), а не полный fill.
    /// Лог 07.12 XRP: RECON-ADOPT qty=1401 вместо sellable 1399.599.
    /// </summary>
    private async Task<decimal> ResolveAdoptQuantityAsync(Order order, CancellationToken ct)
    {
        var filled = order.ExecutedQuantity;
        if (filled <= 0m) return 0m;
        var quote = _config.QuoteAssets.FirstOrDefault(q => order.Symbol.EndsWith(q, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(quote)) return filled;
        var baseAsset = order.Symbol[..^quote.Length];
        try
        {
            var balance = await _rest.GetAccountBalanceAsync(ct);
            var free = balance.Assets.TryGetValue(baseAsset, out var asset) ? asset.Free : filled;
            var sellable = Math.Max(0m, Math.Min(filled, free));
            if (sellable < filled)
                TradeLog.Warn("RECON-ADOPT-SELLABLE", order.Symbol,
                    $"filled={LogOptions.N(filled)} exchange_free={LogOptions.N(free)} adopt_qty={LogOptions.N(sellable)} " +
                    "— подхват ограничен sellable, полный fill включает заблокированный/комиссионный объём");
            return sellable;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "adopt sellable resolution failed for {Symbol}", order.Symbol);
            return filled;
        }
    }

    /// <summary>Применение филлов, подхват сирот, снятие сиротских ордеров бота.</summary>
    private async Task RemediateAsync(
        IReadOnlyList<Position> positions,
        IReadOnlyList<Order> openOrders,
        IReadOnlyList<ProtectiveOrderList> openLists,
        CancellationToken ct,
        IReadOnlyList<ActiveEntryIntent> activeEntries,
        IReadOnlyList<ExecutionIntent>? journalIntents = null,
        IEnumerable<string>? knownBotClientOrderIds = null,
        IEnumerable<long>? knownBotOrderIds = null)
    {
        if (_applyExchangeFill is null || _adoptOrphanPosition is null)
        {
            TradeLog.Warn("RECON-CALLBACKS-MISSING", null, "колбэки движка не настроены — только детект, без применения филлов/подхвата");
            return;
        }

        var openListIds = openLists.Select(l => l.OrderListId).ToHashSet();

        // 1. Пропавшая защита: разбираем current + history identity, а не только текущую ссылку.
        // После жёсткого рестарта/PROTECTION-GONE current может быть уже очищен старой версией,
        // но E1ProtectionHistory сохраняет orderListId/clientOrderId ног.
        foreach (var pos in positions)
        {
            var snapshot = pos.SnapshotProtection();
            var protections = snapshot.History
                .Concat(snapshot.Current != null ? new[] { snapshot.Current } : Array.Empty<ProtectiveOrderList>())
                .Where(p => p.IsLive)
                .GroupBy(p => p.OrderListId > 0 ? $"id:{p.OrderListId}" : $"client:{p.ListClientOrderId}")
                .Select(g => g.Last())
                .ToArray();

            foreach (var prot in protections)
            {
                if (openListIds.Contains(prot.OrderListId))
                {
                    ResolveUnresolvedState($"protection-gone:{pos.Symbol}:{prot.OrderListId}");
                    continue;
                }

                var appliedAny = false;
                var unknownLegs = 0;
                var knownTerminalLegs = 0;
                foreach (var (clientId, orderId, reason) in new[]
                         {
                             (prot.StopClientOrderId, prot.StopOrderId, "ExchangeStopLoss"),
                             (prot.TakeProfitClientOrderId, prot.TakeProfitOrderId, "ExchangeTakeProfit")
                         })
                {
                    if (string.IsNullOrWhiteSpace(clientId) && orderId <= 0) continue;
                    try
                    {
                        var order = !string.IsNullOrWhiteSpace(clientId)
                            ? await _rest.GetOrderAsync(pos.Symbol, clientId, ct)
                            : await _rest.GetOrderAsync(pos.Symbol, orderId, ct);
                        if (!order.IsActive) knownTerminalLegs++;
                        if (order.ExecutedQuantity > 0)
                            appliedAny |= await _applyExchangeFill(pos, ToReport(order, reason), reason, ct);
                    }
                    catch (BinanceApiException ex) when (ex.IsUnknownOrderOrList)
                    {
                        unknownLegs++;
                    }
                }

                var live = _positions.GetPositionById(pos.Id);
                if (appliedAny)
                {
                    ResolveUnresolvedState($"protection-gone:{pos.Symbol}:{prot.OrderListId}");
                    continue;
                }

                // Нет филлов: связка отменена/не долетела. Сбрасываем current только если identity совпала.
                if (live != null && live.Protection?.OrderListId == prot.OrderListId)
                {
                    live.SetProtection(null);
                    await _positions.SavePositionsAsync(ct);
                    TradeLog.Warn("RECON-PROTECTION-DROPPED", live.Symbol,
                        $"OCO#{prot.OrderListId} terminal/no-fill подтверждена — будет переставлена контуром сопровождения");
                }
                if (unknownLegs == 0 || knownTerminalLegs > 0 || unknownLegs == 2)
                    ResolveUnresolvedState($"protection-gone:{pos.Symbol}:{prot.OrderListId}");
                else
                    FlagUnresolvedState($"protection-gone:{pos.Symbol}:{prot.OrderListId}");
            }
        }

        // 2. Журнал намерений: филлы, случившиеся пока процесс был мёртв.
        var intents = journalIntents ?? await _journal.LoadAsync(ct);
        foreach (var intent in intents)
        {
            if (ct.IsCancellationRequested) break;
            if (string.IsNullOrWhiteSpace(intent.ClientOrderId) || string.IsNullOrWhiteSpace(intent.Symbol)) continue;

            if (intent.IsUnresolved)
            {
                try
                {
                    if (intent.Operation is nameof(ExecutionPriority.Protection) or nameof(ExecutionPriority.Trailing))
                    {
                        try
                        {
                            var list = await _rest.GetOrderListAsync(intent.Symbol, 0, intent.ClientOrderId, ct);
                            await _executionQueue.MarkRecoveredIntentAsync(intent, accepted: true,
                                $"orderList status={list.ListOrderStatus}", ct);
                        }
                        catch (BinanceApiException ex) when (ex.IsUnknownOrderOrList)
                        {
                            // Blocker 10: связка ещё ставится — «биржа не знает ключ» не доказательство потери.
                            if (EntrySubmitPolicy.ShouldWaitForSubmit(intent.CreatedAtUtc, intent.UpdatedAtUtc, DateTime.UtcNow,
                                    _config.ReconciliationIntentSubmitGraceSeconds, HasActiveEntry(activeEntries, intent.ClientOrderId)))
                                TradeLog.Decision(intent.Symbol, "EXEC-INTENT-SUBMIT-PENDING",
                                    $"{intent.ClientOrderId}: listClientOrderId ещё не известен бирже, submit в окне grace — намерение сохранено");
                            else
                                await _executionQueue.MarkRecoveredIntentAsync(intent, accepted: false,
                                    "exchange does not know listClientOrderId", ct);
                        }
                    }
                    else
                    {
                        // Blocker 10: bounded retry вместо мгновенного EXEC-INTENT-NOT-FOUND.
                        var confirmed = await TryConfirmOrderAsync(intent.Symbol, intent.ClientOrderId, ct);
                        if (confirmed != null)
                        {
                            await _executionQueue.MarkRecoveredIntentAsync(intent, accepted: true,
                                $"order status={confirmed.Status} filled={confirmed.ExecutedQuantity}", ct);
                        }
                        else if (EntrySubmitPolicy.ShouldWaitForSubmit(intent.CreatedAtUtc, intent.UpdatedAtUtc, DateTime.UtcNow,
                                     _config.ReconciliationIntentSubmitGraceSeconds, HasActiveEntry(activeEntries, intent.ClientOrderId)))
                        {
                            TradeLog.Decision(intent.Symbol, "EXEC-INTENT-SUBMIT-PENDING",
                                $"{intent.ClientOrderId}: биржа ещё не знает origClientOrderId, submit не подтверждён " +
                                $"(grace={_config.ReconciliationIntentSubmitGraceSeconds}s attempts={_config.ReconciliationIntentConfirmAttempts}) — намерение НЕ объявлено потерянным");
                        }
                        else
                        {
                            await _executionQueue.MarkRecoveredIntentAsync(intent, accepted: false,
                                "exchange does not know origClientOrderId", ct);
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    FlagUnresolvedState($"execution-intents:{intent.Symbol}:{intent.ClientOrderId}");
                    TradeLog.Error("RECON-INTENT-RESOLVE-FAIL", intent.Symbol,
                        $"не удалось подтвердить судьбу намерения {intent.ClientOrderId}", ex);
                }
            }

            if (intent.Operation is nameof(ExecutionPriority.Entry))
            {
                // Current-process lifecycle owns this intent, including its partial fill.
                if (activeEntries.Any(x => x.ClientOrderId.Equals(intent.ClientOrderId, StringComparison.OrdinalIgnoreCase)
                    && !x.IsTerminal && !x.LifecycleCompleted)) continue;
                if (!_config.ReconciliationAdoptOrphanPositions) continue;
                if (_positions.GetPositionBySymbol(intent.Symbol) != null) continue;
                // Blocker 10: guard гонки по СИМВОЛУ (вторая попытка входа = новый clientOrderId).
                if (EntrySubmitPolicy.IsEntryInFlight(intent.Symbol, intent.UpdatedAtUtc, DateTime.UtcNow,
                        _config.ReconciliationEntryAdoptGuardSeconds, activeEntries))
                {
                    TradeLog.Decision(intent.Symbol, "RECON-ADOPT-GUARDED",
                        $"{intent.ClientOrderId}: entry текущего процесса в работе (guard={_config.ReconciliationEntryAdoptGuardSeconds}s) — подхват сироты запрещён");
                    continue;
                }
                try
                {
                    var order = await _rest.GetOrderAsync(intent.Symbol, intent.ClientOrderId, ct);
                    if (order.ExecutedQuantity <= 0) continue;
                    var adoptQty = await ResolveAdoptQuantityAsync(order, ct);
                    if (adoptQty <= 0m)
                    {
                        TradeLog.Warn("RECON-ADOPT-EMPTY", intent.Symbol,
                            $"lifecycle={intent.ClientOrderId} fill={LogOptions.N(order.ExecutedQuantity)} sellable=0 — объём не подтверждён free-балансом");
                        continue;
                    }
                    var orphan = new Position
                    {
                        Symbol = order.Symbol,
                        Side = order.Side,
                        Quantity = adoptQty,
                        LifetimeBoughtQuantity = adoptQty,
                        EntryPrice = order.AverageFillPrice ?? order.Price,
                        CurrentPrice = order.AverageFillPrice ?? order.Price,
                        OpenedAt = order.CreatedAt,
                        OpeningOrderId = order.ClientOrderId,
                        EntryCommission = order.Commission,
                        // Phase 1.5: идентичность lifecycle берём из намерения, а не теряем при подхвате.
                        E1DecisionId = intent.DecisionId ?? string.Empty,
                        E1EntryIntentId = intent.EntryIntentId ?? string.Empty,
                        Id = !string.IsNullOrWhiteSpace(intent.PositionId)
                            ? intent.PositionId!
                            : !string.IsNullOrWhiteSpace(intent.EntryIntentId)
                                ? intent.EntryIntentId!
                                : Guid.NewGuid().ToString("N")
                    };
                    await _adoptOrphanPosition(orphan, ct);
                    _metrics.RecordOrphanPositionAdopted();
                    TradeLog.ReconAdopt(orphan.Symbol, orphan.Quantity, orphan.EntryPrice, order.ClientOrderId);
                }
                catch (BinanceApiException ex) when (ex.IsUnknownOrderOrList) { }
                catch (Exception ex)
                {
                    FlagUnresolvedState($"recon:adopt-fail:{intent.Symbol}:{intent.ClientOrderId}");
                    TradeLog.Error("RECON-ADOPT-FAIL", intent.Symbol, $"не удалось подхватить позицию по {intent.ClientOrderId}", ex);
                }
            }
            else if (intent.Operation is nameof(ExecutionPriority.Close))
            {
                var pos = _positions.GetPositionBySymbol(intent.Symbol);
                if (pos is null) continue;
                try
                {
                    var order = await _rest.GetOrderAsync(intent.Symbol, intent.ClientOrderId, ct);
                    if (order.ExecutedQuantity > 0)
                        await _applyExchangeFill(pos, ToReport(order, "ExchangeClose"), "ExchangeClose", ct);
                }
                catch (BinanceApiException ex) when (ex.IsUnknownOrderOrList) { }
                catch (Exception ex)
                {
                    FlagUnresolvedState($"recon:close-fail:{intent.Symbol}:{intent.ClientOrderId}");
                    TradeLog.Error("RECON-CLOSE-FAIL", intent.Symbol, $"не удалось применить close-филл {intent.ClientOrderId}", ex);
                }
            }
        }

        // 3. Сиротские ордера/OCO бота: снимаем; внешние не трогаем.
        if (_config.ReconciliationCancelOrphanBotOrders)
        {
            var knownOrderIds = new HashSet<long>();
            var knownClientIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pos in _positions.GetOpenPositions())
            {
                if (pos.Protection is not { IsLive: true } prot) continue;
                knownOrderIds.Add(prot.StopOrderId);
                knownOrderIds.Add(prot.TakeProfitOrderId);
                foreach (var id in prot.OrderIds) knownOrderIds.Add(id);
                if (prot.StopClientOrderId.Length > 0) knownClientIds.Add(prot.StopClientOrderId);
                if (prot.TakeProfitClientOrderId.Length > 0) knownClientIds.Add(prot.TakeProfitClientOrderId);
            }

            foreach (var order in openOrders)
            {
                if (knownOrderIds.Contains(order.BinanceOrderId) || knownClientIds.Contains(order.ClientOrderId)) continue;
                if (!IsBotOrder(order, knownBotClientOrderIds, knownBotOrderIds)) continue;
                var isEntry = EntryPrefixes.Any(p => order.ClientOrderId.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                var entryAction = EntryReconciliationAction.CancelOrphan;
                ActiveEntryIntent? entry = null;
                if (isEntry)
                {
                    entry = activeEntries.FirstOrDefault(x => x.ClientOrderId.Equals(order.ClientOrderId, StringComparison.OrdinalIgnoreCase)
                        && x.Symbol.Equals(order.Symbol, StringComparison.OrdinalIgnoreCase));
                    entryAction = ActiveEntryRegistry.Evaluate(entry, order, DateTime.UtcNow);
                    if (entryAction == EntryReconciliationAction.SkipActive)
                    {
                        _metrics.RecordActiveEntrySkip();
                        TradeLog.ReconSkipActiveEntry(order.Symbol, order.ClientOrderId, entry!.OwnerId,
                            (entry.DeadlineUtc-DateTime.UtcNow).TotalSeconds, order.ExecutedQuantity);
                        continue;
                    }
                    if (entryAction is EntryReconciliationAction.IgnoreTerminal or EntryReconciliationAction.ResolveUnresolved)
                    {
                        if (entryAction == EntryReconciliationAction.ResolveUnresolved) FlagUnresolvedState($"recon:entry-unresolved:{order.Symbol}:{order.ClientOrderId}");
                        continue;
                    }
                }

                // Сиротский entry с исполненным объёмом уже подхвачен выше из журнала;
                // если позиции всё ещё нет — подхватываем прямо из открытого ордера.
                if (_config.ReconciliationAdoptOrphanPositions &&
                    isEntry && entryAction == EntryReconciliationAction.CancelOrphan &&
                    order.ExecutedQuantity > 0 &&
                    _positions.GetPositionBySymbol(order.Symbol) is null &&
                    !EntrySubmitPolicy.IsEntryInFlight(order.Symbol, order.CreatedAt, DateTime.UtcNow,
                        _config.ReconciliationEntryAdoptGuardSeconds, activeEntries))
                {
                    var adoptQty = await ResolveAdoptQuantityAsync(order, ct);
                    if (adoptQty <= 0m)
                    {
                        TradeLog.Warn("RECON-ADOPT-EMPTY", order.Symbol,
                            $"order={order.ClientOrderId} fill={LogOptions.N(order.ExecutedQuantity)} sellable=0 — подхват пропущен");
                        continue;
                    }
                    // Blocker 10: identity lifecycle берём из намерения и здесь — иначе подхват
                    // из открытого ордера терял E1DecisionId/E1EntryIntentId.
                    var intent = intents.FirstOrDefault(i =>
                        i.ClientOrderId.Equals(order.ClientOrderId, StringComparison.OrdinalIgnoreCase));
                    var orphan = new Position
                    {
                        Symbol = order.Symbol,
                        Side = order.Side,
                        Quantity = adoptQty,
                        LifetimeBoughtQuantity = adoptQty,
                        EntryPrice = order.AverageFillPrice ?? order.Price,
                        CurrentPrice = order.AverageFillPrice ?? order.Price,
                        OpenedAt = order.CreatedAt,
                        OpeningOrderId = order.ClientOrderId,
                        EntryCommission = order.Commission,
                        E1DecisionId = intent?.DecisionId ?? string.Empty,
                        E1EntryIntentId = intent?.EntryIntentId ?? string.Empty,
                        Id = !string.IsNullOrWhiteSpace(intent?.PositionId) ? intent!.PositionId!
                            : !string.IsNullOrWhiteSpace(intent?.EntryIntentId) ? intent!.EntryIntentId!
                            : Guid.NewGuid().ToString("N")
                    };
                    await _adoptOrphanPosition(orphan, ct);
                    _metrics.RecordOrphanPositionAdopted();
                    TradeLog.ReconAdopt(orphan.Symbol, orphan.Quantity, orphan.EntryPrice, order.ClientOrderId);
                }

                if (!order.IsActive) continue;
                try
                {
                    await _executionQueue.SubmitAsync<object?>(
                        order.Symbol, ExecutionPriority.Close, null,
                        async token =>
                        {
                            await _rest.CancelOrderAsync(order.Symbol, order.BinanceOrderId, token);
                            return null;
                        }, ct);
                    if (entryAction == EntryReconciliationAction.CancelExpired)
                    {
                        _executionQueue.ActiveEntries.Complete(order.ClientOrderId);
                        _metrics.RecordEntryDeadlineCancel();
                        TradeLog.ReconExpireEntry(order.Symbol, order.ClientOrderId, order.ExecutedQuantity);
                    }
                    else
                    {
                        _metrics.RecordOrphanOrderCanceled();
                        TradeLog.ReconCancel(order.Symbol, "order", order.ClientOrderId, "owner-lost-or-untracked-entry");
                    }

                }
                catch (BinanceApiException ex) when (ex.IsUnknownOrderOrList) { }
                catch (Exception ex)
                {
                    FlagUnresolvedState($"recon:cancel-fail:{order.Symbol}:{order.ClientOrderId}");
                    TradeLog.Error("RECON-CANCEL-FAIL", order.Symbol, $"не удалось снять сиротский ордер {order.ClientOrderId}", ex);
                }
            }

            var knownListIds = _positions.GetOpenPositions()
                .Where(p => p.Protection is { IsLive: true })
                .Select(p => p.Protection!.OrderListId)
                .ToHashSet();
            foreach (var list in openLists)
            {
                if (knownListIds.Contains(list.OrderListId)) continue;
                try
                {
                    await _executionQueue.SubmitAsync<object?>(
                        list.Symbol, ExecutionPriority.Protection, null,
                        async token =>
                        {
                            await _rest.CancelOcoAsync(list.Symbol, list.OrderListId, list.ListClientOrderId, token);
                            return null;
                        }, ct);
                    _metrics.RecordOrphanOrderCanceled();
                    TradeLog.ReconCancel(list.Symbol, "oco", list.OrderListId.ToString());

                }
                catch (BinanceApiException ex) when (ex.IsUnknownOrderOrList) { }
                catch (Exception ex)
                {
                    FlagUnresolvedState($"recon:cancel-fail:{list.Symbol}:{list.OrderListId}");
                    TradeLog.Error("RECON-CANCEL-FAIL", list.Symbol, $"не удалось снять сиротскую OCO#{list.OrderListId}", ex);
                }
            }
        }
    }

    private void OnExecutionReport(ExecutionReport report)
    {
        _metrics.RecordExecutionReport();
        TradeLog.Info("EXEC-REPORT", report.Symbol,
            $"side={report.Side} type={report.ExecutionType} status={report.OrderStatus} " +
            $"last={report.LastQuantity}@{report.LastPrice} cum={report.CumulativeQuantity} client_order_id={report.ClientOrderId}");

        if (!report.IsFill || _applyExchangeFill is null || _cts is null) return;

        var match = _positions.GetOpenPositions().FirstOrDefault(p =>
            p.Protection is { } prot &&
            (string.Equals(prot.StopClientOrderId, report.ClientOrderId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(prot.TakeProfitClientOrderId, report.ClientOrderId, StringComparison.OrdinalIgnoreCase)));

        if (match is null) return;

        var reason = string.Equals(match.Protection!.StopClientOrderId, report.ClientOrderId, StringComparison.OrdinalIgnoreCase)
            ? "ExchangeStopLoss"
            : "ExchangeTakeProfit";

        _ = Task.Run(async () =>
        {
            try
            {
                await _applyLock.WaitAsync(_cts.Token);
                try
                {
                    var live = _positions.GetPositionById(match.Id);
                    if (live is null) return;
                    var applied = await _applyExchangeFill(live, report, reason, _cts.Token);
                    if (applied)
                    {
                        TradeLog.ProtectionFillApplied(live.Symbol, reason, report.CumulativeQuantity, "user-data-stream");
                    }
                }
                finally
                {
                    _applyLock.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                TradeLog.Error("PROTECTION-FILL-APPLY-FAIL", report.Symbol, $"не применён филл {report.ClientOrderId}", ex);
            }
        }, _cts.Token);
    }

    /// <summary>REST-ордер → факт исполнения для применения к позиции (кумулятив, не последний тик).</summary>
    public static ExecutionReport ToReport(Order order, string reason)
    {
        var status = order.Status switch
        {
            OrderStatus.Filled => "FILLED",
            OrderStatus.PartiallyFilled => "PARTIALLY_FILLED",
            OrderStatus.Canceled => "CANCELED",
            OrderStatus.Rejected => "REJECTED",
            OrderStatus.Expired => "EXPIRED",
            _ => "NEW"
        };
        return new ExecutionReport
        {
            Symbol = order.Symbol,
            Side = order.Side,
            OrderId = order.BinanceOrderId,
            ClientOrderId = order.ClientOrderId,
            ExecutionType = order.ExecutedQuantity > 0 ? "TRADE" : "NEW",
            OrderStatus = status,
            LastQuantity = order.ExecutedQuantity,
            LastPrice = order.AverageFillPrice ?? order.Price,
            CumulativeQuantity = order.ExecutedQuantity,
            CumulativeQuoteQuantity = order.FilledQuoteQuantity,
            Commission = order.Commission,
            CommissionAsset = order.CommissionAsset,
            TransactionTimeUtc = order.UpdatedAt ?? order.CreatedAt,
            RejectReason = reason
        };
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(_config.UserDataKeepAliveMinutes));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_listenKey is null) continue;
                try
                {
                    await _rest.KeepAliveListenKeyAsync(_listenKey, ct);
                    _logger.LogDebug("listenKey продлён");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    TradeLog.Warn("USER-DATA-KEEPALIVE-FAIL", null, "продление listenKey не удалось — пересоздаю", ex);
                    await RecreateListenKeyAsync(ct);
                }
            }
        }
        catch (OperationCanceledException) { /* остановка */ }
    }

    private async Task HealthLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_config.UserDataStreamHealthCheckSeconds));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_ws.IsUserDataStreamConnected) continue;
                TradeLog.Warn("USER-DATA-DOWN", null, "socket не подключён — пересоздаю listenKey и реконсилирую");
                EnterDegradedMode("health-check-socket-down", ct);
                await RecreateListenKeyAsync(ct);
            }
        }
        catch (OperationCanceledException) { /* остановка */ }
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();

        foreach (var loop in new[] { _keepAliveLoop, _healthLoop, _pollingLoop })
        {
            if (loop is null) continue;
            try { await loop; }
            catch (OperationCanceledException) { /* ожидаемо */ }
        }
        _keepAliveLoop = null;
        _healthLoop = null;
        _pollingLoop = null;
        _executionMode = "STOPPED";

        _ws.OnExecutionReport -= OnExecutionReport;

        try { await _ws.DisconnectUserDataStreamAsync(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Ошибка отключения user-data stream"); }

        if (_listenKey != null)
        {
            try { await _rest.CloseListenKeyAsync(_listenKey); }
            catch (Exception ex) { _logger.LogDebug(ex, "Не удалось закрыть listenKey (истечёт сам)"); }
            _listenKey = null;
        }

        _cts?.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _applyLock.Dispose();
        _listenKeyLock.Dispose();
    }
}
