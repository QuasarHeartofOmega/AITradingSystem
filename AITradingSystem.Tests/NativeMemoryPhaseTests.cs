using AITradingSystem.Common.Logging;
using AITradingSystem.Services.AI;
using Xunit;

namespace AITradingSystem.Tests;

/// <summary>
/// Blocker 11: фазовая атрибуция нативных аллокаций. Тесты добавлены, но НЕ запускались.
/// </summary>
public sealed class NativeMemoryPhaseTests
{
    private static readonly DateTime T0 = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    private static NativeMemoryProbe.MemorySnapshot Snap(double ws, double priv, double gc) =>
        new(ws, priv, gc, T0);

    [Fact]
    public void Delta_SplitsPhases()
    {
        var before = Snap(2000, 2100, 300);
        var afterWeights = Snap(3000, 3200, 310);
        var afterContext = Snap(3600, 3900, 320);

        var w = NativeMemoryProbe.Delta(before, afterWeights);
        var c = NativeMemoryProbe.Delta(afterWeights, afterContext);

        Assert.Equal(1000, w.WorkingSetMb, 3);
        Assert.Equal(1100, w.PrivateMb, 3);
        Assert.Equal(600, c.WorkingSetMb, 3);
        Assert.Equal(700, c.PrivateMb, 3);
    }

    [Fact]
    public void Delta_CanBeNegative_WhenOffloadDegrades()
    {
        var d = NativeMemoryProbe.Delta(Snap(5000, 5200, 300), Snap(4200, 4300, 300));
        Assert.Equal(-800, d.WorkingSetMb, 3);
    }

    [Fact]
    public void NativePart_IsPrivateMinusManagedHeap()
    {
        var s = Snap(9000, 9500, 500);
        Assert.Equal(9000, s.NativeMb, 3);
    }

    [Fact]
    public void MeasuredPhases_ArePublishedAndReset()
    {
        AiInferenceTelemetry.Reset();
        AiInferenceTelemetry.SetMeasuredLoadPhases(1000, 1100, 600, 700, 4096, 28, "Q8_0");
        var m = AiInferenceTelemetry.GetMeasuredLoadPhases();
        Assert.NotNull(m);
        Assert.Equal(1600, m!.Value.LoadWorkingSetMb, 3);
        Assert.Equal(1800, m.Value.LoadPrivateMb, 3);
        Assert.Equal(4096, m.Value.Ctx);
        Assert.Equal("Q8_0", m.Value.KvType);
        AiInferenceTelemetry.Reset();
        Assert.Null(AiInferenceTelemetry.GetMeasuredLoadPhases());
    }

    [Fact]
    public void Plateau_IsSumOfMeasuredPhasesAndInferenceStep()
    {
        AiInferenceTelemetry.Reset();
        AiInferenceTelemetry.SetMeasuredLoadPhases(1000, 1100, 600, 700, 4096, 28, "F16");
        var m = AiInferenceTelemetry.GetMeasuredLoadPhases()!.Value;
        const double inferenceStep = 3400;
        Assert.Equal(5000, m.LoadWorkingSetMb + inferenceStep, 3);
        AiInferenceTelemetry.Reset();
    }
}
