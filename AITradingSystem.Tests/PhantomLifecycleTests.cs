using AITradingSystem.Core.Models.Trading;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>
/// Blocker 10 (шаг 20): распознавание фантомных lifecycle из собственных ордеров.
/// Тесты добавлены, но НЕ запускались — сборка/тесты запрещены в этом шаге.
/// </summary>
public sealed class PhantomLifecycleTests
{
    private static readonly long[] BotIds = { 2580172892L, 42L };

    [Theory]
    [InlineData("e1-6c086440", true)]
    [InlineData("ent-abc", true)]
    [InlineData("sl-abc", true)]
    [InlineData("manual-1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OwnEvidence_ByPrefix(string? id, bool expected) =>
        Assert.Equal(expected, PhantomLifecyclePolicy.IsOwnEvidence(id));

    [Fact]
    public void OwnEvidence_ExternalWrapperOfBotOrderId()
    {
        Assert.True(PhantomLifecyclePolicy.IsOwnEvidence("external:2580172892", null, BotIds));
        Assert.False(PhantomLifecyclePolicy.IsOwnEvidence("external:999", null, BotIds));
        Assert.False(PhantomLifecyclePolicy.IsOwnEvidence("external:not-a-number", null, BotIds));
        Assert.False(PhantomLifecyclePolicy.IsOwnEvidence("external:0", null, BotIds));
    }

    [Fact]
    public void OwnEvidence_ByIntentJournal() =>
        Assert.True(PhantomLifecyclePolicy.IsOwnEvidence("weird-key", new[] { "weird-key" }));

    [Fact]
    public void Phantom_RequiresAllEvidenceToBeOwn()
    {
        Assert.True(PhantomLifecyclePolicy.IsPhantom(new[] { "e1-abc", "sl-abc" }));
        Assert.True(PhantomLifecyclePolicy.IsPhantom(new[] { "external:42", "e1-abc" }, null, BotIds));
        // Смешанная evidence (ручной выход) — НЕ фантом: остаётся операторский разбор.
        Assert.False(PhantomLifecyclePolicy.IsPhantom(new[] { "e1-abc", "manual-close" }));
        Assert.False(PhantomLifecyclePolicy.IsPhantom(new[] { "manual-close" }));
    }

    [Fact]
    public void Phantom_EmptyEvidenceIsNotPhantom()
    {
        Assert.False(PhantomLifecyclePolicy.IsPhantom(null));
        Assert.False(PhantomLifecyclePolicy.IsPhantom(Array.Empty<string>()));
        Assert.False(PhantomLifecyclePolicy.IsPhantom(new[] { "", "  " }));
    }

    [Fact]
    public void ResolutionLabel_IsStable() =>
        Assert.Equal("own-order-reclassified", PhantomLifecyclePolicy.OwnOrderResolution);
}
