using AITradingSystem.Core.Models.Trading;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>Phase 7/7.1 (шаг 23): бюджет и роль LLM по факту. Тесты НЕ запускались.</summary>
public sealed class LlmRolePolicyTests
{
    [Fact]
    public void Budget_CoversActualGeneration()
    {
        // Логи 06–07.12: бюджет 10 с, генерация 48.6 с → 6/6 cancelled.
        var budget = LlmRolePolicy.RecommendBudgetSeconds(10, 11000, 48600, 6);
        Assert.True(budget >= 63); // max 48.6 с × 1.3
        Assert.True(budget <= 120);
    }

    [Fact]
    public void Budget_NoSamples_KeepsConfigured() =>
        Assert.Equal(10, LlmRolePolicy.RecommendBudgetSeconds(10, 0, 0, 0));

    [Fact]
    public void Budget_NeverBelowConfigured_AndCapped()
    {
        Assert.Equal(10, LlmRolePolicy.RecommendBudgetSeconds(10, 1000, 1200, 40));
        Assert.Equal(120, LlmRolePolicy.RecommendBudgetSeconds(10, 500000, 900000, 40, 1.3, 120));
    }

    [Fact]
    public void Role_WeakHardwareWithoutUtility_IsOff()
    {
        var (role, reason) = LlmRolePolicy.RecommendRole("Shadow", true, "Off", 0, 6, 6, 0, 0);
        Assert.Equal("Off", role);
        Assert.Contains("польза", reason);
    }

    [Fact]
    public void Role_MostlyCancelled_RevisitsBudget()
    {
        var (role, _) = LlmRolePolicy.RecommendRole("Shadow", false, "Off", 0, 6, 6, 0, 0);
        Assert.Equal("Shadow", role);
        var (weak, _) = LlmRolePolicy.RecommendRole("Shadow", true, "Off", 0, 6, 6, 0, 0);
        Assert.Equal("Off", weak);
    }

    [Fact]
    public void Role_NoBenefit_ShrinksToExplainer()
    {
        var (role, _) = LlmRolePolicy.RecommendRole("VetoOnly", false, "Off", 40, 0, 40, 1.2, 1.5);
        Assert.Equal("Explainer", role);
        var (kept, _) = LlmRolePolicy.RecommendRole("VetoOnly", false, "Off", 40, 0, 40, 3.0, 1.0);
        Assert.Equal("VetoOnly", kept);
    }

    [Theory]
    [InlineData("Buy", null, true)]
    [InlineData("Hold", null, false)]
    [InlineData("Buy", "liquidity-thin-book", false)]
    [InlineData("Buy", "data-stale-kline", false)]
    [InlineData("Buy", "confidence-below-threshold", true)]
    [InlineData("", null, false)]
    public void Utility_ExcludesHoldAndGateRejects(string action, string? reject, bool expected) =>
        Assert.Equal(expected, LlmRolePolicy.CountsForUtility(action, reject));
}
