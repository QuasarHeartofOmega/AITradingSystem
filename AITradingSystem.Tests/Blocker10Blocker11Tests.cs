using AITradingSystem.Common.Logging;
using AITradingSystem.Core.Models.Enums;
using AITradingSystem.Core.Models.Trading;
using AITradingSystem.Services.Monitoring;
using AITradingSystem.Services.Trading;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>
/// Blocker 10/11 (шаг 12 мастер-плана). Регрессионные контракты добавлены, но НЕ запускались:
/// сборка/тесты/runtime в этом шаге не выполнялись по решению заказчика.
/// </summary>
public sealed class Blocker10Blocker11Tests
{
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    private static Order OwnEntry(string id = "e1-6c086440", string symbol = "DOGEUSDT", decimal filled = 0m) => new()
    {
        Symbol = symbol, ClientOrderId = id, BinanceOrderId = 2580172892,
        Status = OrderStatus.New, ExecutedQuantity = filled
    };

    private static ActiveEntryIntent Active(string id, string symbol) => new(
        id, symbol, Guid.NewGuid(), Now.AddSeconds(-19), Now.AddSeconds(-1), Now.AddSeconds(120),
        ExecutionIntentStatus.Confirmed, OrderStatus.New, 0m, false);

    private static ReconciliationService.ReconciliationReport Classify(
        Order order, IReadOnlyList<ActiveEntryIntent>? entries = null,
        IEnumerable<string>? knownIds = null, IEnumerable<long>? knownOrderIds = null) =>
        ReconciliationService.Classify(Array.Empty<Position>(), new[] { order },
            Array.Empty<ProtectiveOrderList>(), entries, Now, knownIds, knownOrderIds);

    [Fact]
    public void OwnRestingE1Entry_IsNotExternalOrder()
    {
        var report = Classify(OwnEntry(), new[] { Active("e1-6c086440", "DOGEUSDT") });
        Assert.Equal(0, report.ExternalOrders);
        Assert.Equal(1, report.ActiveEntries);
        Assert.DoesNotContain(report.Findings, f => f.StartsWith("EXTERNAL-ORDER"));
    }

    [Fact]
    public void OwnRestingE1Entry_WithoutRegistry_IsBotOrphanNotExternal()
    {
        var report = Classify(OwnEntry());
        Assert.Equal(0, report.ExternalOrders);
        Assert.Equal(1, report.OrphanOrders);
    }

    [Fact]
    public void UnknownPrefix_KnownByIntentJournal_IsNotExternal()
    {
        var report = Classify(OwnEntry("weird-key"), knownIds: new[] { "weird-key" });
        Assert.Equal(0, report.ExternalOrders);
    }

    [Fact]
    public void UnknownPrefix_KnownByBotOrderId_IsNotExternal()
    {
        var report = Classify(OwnEntry("weird-key"), knownOrderIds: new[] { 2580172892L });
        Assert.Equal(0, report.ExternalOrders);
    }

    [Fact]
    public void TrulyExternalOrder_StaysExternal()
    {
        var report = Classify(OwnEntry("manual-1"));
        Assert.Equal(1, report.ExternalOrders);
    }

    [Theory]
    [InlineData("e1-abc", true)]
    [InlineData("ent-abc", true)]
    [InlineData("sl-abc", true)]
    [InlineData("e1abc", false)]
    [InlineData("external:123", false)]
    public void BotPrefixRecognition_IsExact(string id, bool expected) =>
        Assert.Equal(expected, BotOrderIdentity.HasBotPrefix(id));

    [Fact]
    public void E1Prefix_IsEntryPrefix() => Assert.True(BotOrderIdentity.IsEntryClientOrderId("e1-abc"));

    [Fact]
    public void Dust_IsClampedToUnsoldRemainder()
    {
        Assert.Equal(0.099m, DustPolicy.ResolveDustQuantity(1401m, 1400.901m, 1399.4873m));
        Assert.Equal(0m, DustPolicy.ResolveDustQuantity(100m, 100m, 5m));
        Assert.Equal(5m, DustPolicy.ResolveDustQuantity(0m, 100m, 5m));
        Assert.Equal(0m, DustPolicy.ResolveDustQuantity(100m, 10m, 0m));
    }

    [Fact]
    public void SubmitGrace_YoungIntentIsNotLost()
    {
        Assert.True(EntrySubmitPolicy.ShouldWaitForSubmit(Now.AddSeconds(-10), Now.AddSeconds(-3), Now, 90, false));
        Assert.False(EntrySubmitPolicy.ShouldWaitForSubmit(Now.AddSeconds(-600), Now.AddSeconds(-600), Now, 90, false));
        Assert.True(EntrySubmitPolicy.ShouldWaitForSubmit(Now.AddSeconds(-600), Now.AddSeconds(-600), Now, 90, true));
    }

    [Fact]
    public void AdoptGuard_SeesEntryOfSameSymbolWithDifferentKey()
    {
        var entries = new[] { Active("e1-second-attempt", "XRPUSDT") };
        Assert.True(EntrySubmitPolicy.IsEntryInFlight("XRPUSDT", Now.AddSeconds(-600), Now, 120, entries));
        Assert.False(EntrySubmitPolicy.IsEntryInFlight("BNBUSDT", Now.AddSeconds(-600), Now, 120, entries));
        Assert.True(EntrySubmitPolicy.IsEntryInFlight("BNBUSDT", Now.AddSeconds(-5), Now, 120, entries));
        Assert.False(EntrySubmitPolicy.IsEntryInFlight("BNBUSDT", Now.AddSeconds(-600), Now, 120, entries));
    }

    [Fact]
    public void MemoryAlertPayload_IgnoresExactNumbers()
    {
        var a = ResourceHeartbeatService.MemoryAlertPayload(151.4, 150, true);
        var b = ResourceHeartbeatService.MemoryAlertPayload(169.9, 150, true);
        Assert.Equal(a, b);
        Assert.NotEqual(a, ResourceHeartbeatService.MemoryAlertPayload(310, 150, true));
        Assert.NotEqual(a, ResourceHeartbeatService.MemoryAlertPayload(151.4, 150, false));
    }

    [Fact]
    public void CancelledInferences_AreCountedAndMeasured()
    {
        AiInferenceTelemetry.Reset();
        AiInferenceTelemetry.Record("cancelled", 48600, 1200, 1);
        AiInferenceTelemetry.Record("cancelled", 10700, 300, 1);
        AiInferenceTelemetry.Record("signal:Hold", 9000, 100, 1);
        var s = AiInferenceTelemetry.GetSnapshot();
        Assert.Equal(3, s.Total);
        Assert.Equal(2, s.Cancelled);
        Assert.Equal(1, s.Succeeded);
        Assert.Equal(2, s.CancelledSamples);
        Assert.Equal(48600, s.CancelledMaxMs);
        Assert.True(s.CancelledP90Ms > 10700);
        Assert.Equal(1200, s.QueueMaxMs);
        Assert.NotNull(s.FirstFinishedUtc);
        AiInferenceTelemetry.Reset();
    }
}
