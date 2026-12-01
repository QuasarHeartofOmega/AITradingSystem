using System.Text.Json;
using System.Text.Json.Serialization;
using AITradingSystem.Core.Models.Enums;
using AITradingSystem.Core.Models.Trading;
using AITradingSystem.Data.Binance;
using AITradingSystem.Data.Storage;

namespace AITradingSystem.Tests;

/// <summary>
/// Blocker 8 (Phases 1.7 + 2.3/2.4): chunked myTrades ≤24 ч, каноническая external identity,
/// outcome repair при неподтверждённом входе, запрет re-adoption после terminal close,
/// потокобезопасный снимок защиты.
/// Тесты добавлены, но НЕ запускались в этом проходе (правка кода без сборки/прогона).
/// </summary>
public sealed class Blocker8ExternalLifecycleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "blocker8-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 11, 28, 21, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // --- 1. Chunked myTrades: окно никогда не шире 24 ч ---

    [Fact]
    public void Lookback72h_IsSplitIntoWindows_NoWindowExceedsExchangeLimit()
    {
        var start = Now.AddHours(-72);
        var windows = MyTradesWindowPlanner.Plan(start, Now, windowHours: 23);

        Assert.Equal(4, windows.Count);                       // 23+23+23+3
        Assert.All(windows, w => Assert.True(w.EndUtc - w.StartUtc <= TimeSpan.FromHours(24)));
        Assert.Equal(Now, windows[0].EndUtc);                 // от свежих к старым
        Assert.Equal(start, windows[^1].StartUtc);
        for (var i = 1; i < windows.Count; i++)
            Assert.Equal(windows[i - 1].StartUtc, windows[i].EndUtc); // без дыр и перекрытий
        Assert.All(windows, w => Assert.Equal(DateTimeKind.Utc, w.StartUtc.Kind));
    }

    [Fact]
    public void WindowHours_AreClampedToExchangeLimit_AndEmptyRangeYieldsNoWindows()
    {
        var windows = MyTradesWindowPlanner.Plan(Now.AddHours(-30), Now, windowHours: 999);
        Assert.All(windows, w => Assert.True(w.EndUtc - w.StartUtc <= TimeSpan.FromHours(24)));
        Assert.Empty(MyTradesWindowPlanner.Plan(Now, Now, 23));
        Assert.Empty(MyTradesWindowPlanner.Plan(Now, Now.AddHours(-1), 23));
    }

    // --- 2. Каноническая external identity ---

    [Fact]
    public void ExternalIdentity_HasSinglePrefix_AndNoDoublePrefixDecision()
    {
        var p = new Position { Id = "lifecycle-1", Symbol = "DASHUSDT", Side = OrderSide.Buy };
        Assert.True(ExternalIdentity.Normalize(p));

        Assert.Equal("external:lifecycle-1", p.E1EntryIntentId);
        Assert.Equal("external:lifecycle-1", p.E1DecisionId);
        Assert.DoesNotContain("external:external:", p.E1DecisionId);
        Assert.False(ExternalIdentity.Normalize(p)); // идемпотентно
    }

    [Fact]
    public void LegacyDoublePrefix_Decision_IsCollapsed_WithoutChangingLifecycle()
    {
        var p = new Position
        {
            Id = "lifecycle-1",
            Symbol = "DASHUSDT",
            E1EntryIntentId = "external:lifecycle-1",
            E1DecisionId = "external:external:lifecycle-1"
        };
        Assert.True(ExternalIdentity.Normalize(p));
        Assert.Equal("external:lifecycle-1", p.E1DecisionId);
        Assert.Equal("external:lifecycle-1", p.E1EntryIntentId); // связь с уже записанным outcome цела
        Assert.Equal("external:lifecycle-1", ExternalIdentity.Collapse("external:external:external:lifecycle-1"));
    }

    [Fact]
    public void BotOpeningOrder_StaysEntryIntent_AndIsNotRewritten()
    {
        var p = new Position { Id = "p1", Symbol = "DOGEUSDT", OpeningOrderId = "810032499" };
        ExternalIdentity.Normalize(p);
        Assert.Equal("810032499", p.E1EntryIntentId);
        Assert.Equal("external:810032499", p.E1DecisionId);
        Assert.False(ExternalIdentity.IsExternal(p.E1EntryIntentId));
    }

    // --- 3. Entry-evidence allocation ---

    private static ExternalEntryFill Buy(long tradeId, decimal qty, decimal price, int minutesAgo) => new()
    {
        OrderId = 1000 + tradeId,
        TradeId = tradeId,
        Quantity = qty,
        Price = price,
        Fee = 0.001m,
        FeeAsset = "DASH",
        TimeUtc = Now.AddMinutes(-minutesAgo)
    };

    [Fact]
    public void Allocation_TakesNewestFillsThatFit_AndReportsCompleteCoverage()
    {
        var fills = new[] { Buy(1, 3m, 35m, 120), Buy(2, 4.995m, 35.07m, 30) };
        var (selected, covered, complete) = ExternalEntryAllocation.SelectForQuantity(fills, 4.995m);

        Assert.Single(selected);
        Assert.Equal(2, selected[0].TradeId);
        Assert.Equal(4.995m, covered);
        Assert.True(complete);
    }

    [Fact]
    public void Allocation_DoesNotInventPartialTrade_WhenHistoryDoesNotCoverQuantity()
    {
        var fills = new[] { Buy(1, 10m, 35m, 60) };
        var (selected, covered, complete) = ExternalEntryAllocation.SelectForQuantity(fills, 4.995m);

        Assert.Empty(selected);      // чужая покупка больше остатка — не режем реальный трейд
        Assert.Equal(0m, covered);
        Assert.False(complete);      // → outcome обязан остаться unresolved/estimate
    }

    [Fact]
    public void Allocation_SumsMultipleFills_InChronologicalOrder()
    {
        var fills = new[] { Buy(1, 2m, 35m, 90), Buy(2, 3m, 36m, 40) };
        var (selected, covered, complete) = ExternalEntryAllocation.SelectForQuantity(fills, 5m);

        Assert.Equal(2, selected.Count);
        Assert.Equal(1, selected[0].TradeId);
        Assert.Equal(5m, covered);
        Assert.True(complete);
    }

    // --- 4. Запрет повторного подхвата после terminal close ---

    [Fact]
    public void StaleBalance_AfterTerminalClose_IsNotACandidate()
    {
        var verdict = ExternalReadoptionPolicy.Evaluate(
            externalQty: 4.995m, closedQty: 4.995m, confirmedNewBuyQty: 0m, step: 0.001m);
        Assert.Equal(ExternalReadoptionPolicy.Verdict.BlockStaleBalance, verdict);
    }

    [Fact]
    public void ConfirmedNewBuy_AfterClose_AllowsCandidate()
    {
        var verdict = ExternalReadoptionPolicy.Evaluate(4.995m, 4.995m, confirmedNewBuyQty: 5m, step: 0.001m);
        Assert.Equal(ExternalReadoptionPolicy.Verdict.AllowConfirmedNewBuy, verdict);
    }

    [Fact]
    public void ExcessQuantity_IsTreatedAsNewPurchase_AndNoTerminalCloseIsNormalDetection()
    {
        Assert.Equal(ExternalReadoptionPolicy.Verdict.AllowExcessQuantity,
            ExternalReadoptionPolicy.Evaluate(9m, 4.995m, 0m, 0.001m));
        Assert.Equal(ExternalReadoptionPolicy.Verdict.NoTerminalClose,
            ExternalReadoptionPolicy.Evaluate(4.995m, 0m, 0m, 0.001m));
    }

    [Fact]
    public void TerminalCloseLedger_RoundTrips_AndSurvivesRestart()
    {
        var state = new ExternalPositionLedgerState();
        state.TerminalCloses["DASHUSDT"] = new ExternalTerminalCloseRecord
        {
            Symbol = "DASHUSDT",
            LifecycleId = "lifecycle-1",
            ClosedQuantity = 4.995m,
            ExitOrderId = 810032499,
            ClosedAtUtc = Now,
            Reason = "Stop-Loss"
        };
        var json = JsonSerializer.Serialize(state);
        var restored = JsonSerializer.Deserialize<ExternalPositionLedgerState>(json)!;

        Assert.True(restored.TerminalCloses.ContainsKey("DASHUSDT"));
        Assert.Equal(810032499, restored.TerminalCloses["DASHUSDT"].ExitOrderId);
        Assert.Equal(4.995m, restored.TerminalCloses["DASHUSDT"].ClosedQuantity);
    }

    // --- 5. Outcome validation/repair ---

    private JsonE1Ledger NewLedger() => new(_root, "Demo", "account-hash", LedgerSource.Demo);

    private static OutcomeLedgerRecord ExternalOutcome() => new()
    {
        RunId = "run-1", ConfigHash = "config-1", BuildHash = "unknown",
        Environment = "Demo", AccountFingerprint = "account-hash", QuoteAsset = "USDT",
        Source = LedgerSource.Demo, Symbol = "DASHUSDT", RecordedAtUtc = Now,
        LifecycleId = "lifecycle-1", EntryIntentId = "external:lifecycle-1", PositionId = "lifecycle-1",
        DecisionId = "external:lifecycle-1",
        Status = OutcomeStatus.Unresolved, Side = OrderSide.Buy, EntryBasis = "mark-price-estimate"
    };

    private static DecisionLedgerRecord ExternalDecision() => new()
    {
        RunId = "run-1", ConfigHash = "config-1", BuildHash = "unknown",
        Environment = "Demo", AccountFingerprint = "account-hash", QuoteAsset = "USDT",
        Source = LedgerSource.Demo, Symbol = "DASHUSDT", RecordedAtUtc = Now,
        DecisionId = "external:lifecycle-1", GateStage = "external-adoption",
        ReasonCode = "external_manual_position", Outcome = DecisionOutcome.Allow
    };

    [Fact]
    public async Task UnresolvedOutcome_WithIncompleteEntryEvidence_AcceptsObservedExit()
    {
        var ledger = NewLedger();
        await ledger.RecordDecisionAsync(ExternalDecision());

        // Терминальный MARKET exit 4.995 при неподтверждённом входе: раньше это был
        // LedgerConflictException «Outcome quantity/risk/fee is invalid», ронявший reconcile.
        var repaired = ExternalOutcome() with
        {
            EntryEvidenceIncomplete = true,
            UnresolvedReason = "entry-evidence-incomplete",
            EntryQuantity = 0m,
            ExitQuantity = 4.995m,
            AverageExitPrice = 35.14m,
            ExitReason = "Stop-Loss",
            ExitTimeUtc = Now.AddMinutes(30)
        };
        Assert.True(await ledger.RecordOutcomeAsync(repaired));
        Assert.False(repaired.IsStatisticallyUsable);

        var restarted = NewLedger();
        Assert.Single(await restarted.LoadOutcomesAsync());
    }

    [Fact]
    public async Task UnresolvedOutcome_WithoutFlag_StillRejectsExitAboveEntry()
    {
        var ledger = NewLedger();
        await ledger.RecordDecisionAsync(ExternalDecision());
        var invalid = ExternalOutcome() with { EntryQuantity = 1m, ExitQuantity = 4.995m };
        await Assert.ThrowsAsync<LedgerConflictException>(() => ledger.RecordOutcomeAsync(invalid));
    }

    [Fact]
    public async Task ClosedOutcome_WithIncompleteEntryEvidence_IsRejected()
    {
        var ledger = NewLedger();
        await ledger.RecordDecisionAsync(ExternalDecision());
        var closed = ExternalOutcome() with
        {
            Status = OutcomeStatus.Closed,
            EntryEvidenceIncomplete = true,
            UnresolvedReason = "entry-evidence-incomplete",
            EntryQuantity = 4.995m, ExitQuantity = 4.995m,
            AverageEntryPrice = 35.07m, AverageExitPrice = 35.14m,
            RealizedGrossQuote = 0.34965m
        };
        await Assert.ThrowsAsync<LedgerConflictException>(() => ledger.RecordOutcomeAsync(closed));
    }

    [Fact]
    public void NewOutcomeField_IsOmittedByDefault_SoOldPayloadHashesStayValid()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        };
        var json = JsonSerializer.Serialize(ExternalOutcome(), options);
        Assert.DoesNotContain("entry_evidence_incomplete", json);

        var flagged = JsonSerializer.Serialize(ExternalOutcome() with { EntryEvidenceIncomplete = true }, options);
        Assert.Contains("entry_evidence_incomplete", flagged);
    }

    // --- 6. Потокобезопасный снимок защиты ---

    [Fact]
    public void ProtectionSnapshot_IsSafeWhileTrailingReplacesTheList()
    {
        var position = new Position { Id = "p1", Symbol = "DASHUSDT", Side = OrderSide.Buy, Quantity = 4.995m };
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 2000; i++)
                position.SetProtection(new ProtectiveOrderList
                {
                    ListClientOrderId = "oco-" + i,
                    OrderListId = 1000 + i,
                    StopOrderId = 2000 + i,
                    TakeProfitOrderId = 3000 + i
                });
        });
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < 2000; i++)
            {
                var snapshot = position.SnapshotProtection();
                _ = snapshot.History.Length;
                _ = snapshot.Current?.OrderListId;
            }
        });

        // До фикса прямой foreach по E1ProtectionHistory давал «Collection was modified».
        Task.WaitAll(writer, reader);
        Assert.NotNull(position.SnapshotProtection().Current);
    }
}
