using AITradingSystem.Common.Logging;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>
/// Blocker 11 (шаг 21): атрибуция ступени памяти первого инференса.
/// Тесты добавлены, но НЕ запускались — прогон один, в конце проекта.
/// </summary>
public sealed class MemoryAttributionTests
{
    [Fact]
    public void Attribution_SplitsExpectedAndUnattributed()
    {
        // KV+compute ≈ 600 MiB, наблюдаемая ступень 3400 MiB (лог 06–07.12).
        var a = AiInferenceTelemetry.ComputeAttribution(600, 3400);
        Assert.Equal(600, a.ExpectedStepMb, 3);
        Assert.Equal(3400, a.ObservedStepMb, 3);
        Assert.Equal(2800, a.UnattributedMb, 3);
        Assert.True(a.CoveragePercent is > 17 and < 18);
        Assert.Contains("unattributed_mb=2800", a.Summary());
    }

    [Fact]
    public void Attribution_ObservedBelowExpectation_HasNoUnattributed()
    {
        var a = AiInferenceTelemetry.ComputeAttribution(900, 500);
        Assert.Equal(0, a.UnattributedMb);
        Assert.Equal(100, a.CoveragePercent, 3);
    }

    [Fact]
    public void Attribution_ZeroObserved_NoDivisionByZero()
    {
        var a = AiInferenceTelemetry.ComputeAttribution(600, 0);
        Assert.Equal(0, a.CoveragePercent);
        Assert.Equal(0, a.UnattributedMb);
    }

    [Fact]
    public void Attribution_NegativeInputs_AreClamped()
    {
        var a = AiInferenceTelemetry.ComputeAttribution(-10, -5);
        Assert.Equal(0, a.ExpectedStepMb);
        Assert.Equal(0, a.ObservedStepMb);
    }

    [Fact]
    public void Expectation_StepIsKvPlusCompute_WeightsAreAlreadyResident()
    {
        AiInferenceTelemetry.Reset();
        AiInferenceTelemetry.SetMemoryExpectation(1900, 480, 120, 4096, 512, "Q8_0", true);
        var e = AiInferenceTelemetry.GetMemoryExpectation();
        Assert.NotNull(e);
        Assert.Equal(600, e!.Value.ExpectedInferenceStepMb, 3);
        Assert.Equal(2500, e.Value.ExpectedTotalMb, 3);
        Assert.Equal(4096, e.Value.Ctx);
        Assert.Equal("Q8_0", e.Value.KvType);
        Assert.True(e.Value.FlashAttention);
        AiInferenceTelemetry.Reset();
        Assert.Null(AiInferenceTelemetry.GetMemoryExpectation());
    }
}
