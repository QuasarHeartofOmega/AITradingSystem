using AITradingSystem.Common.Configuration;
using AITradingSystem.Common.Diagnostics;
using AITradingSystem.Common.Logging;
using AITradingSystem.Services.Monitoring;

namespace AITradingSystem.Tests;

/// <summary>
/// Шаг 7 (Phases 2.6 + 3.1 + 10): шапка прогона, ресурсная телеметрия, dedup шумных алертов
/// и ротация под soak. Тесты проверяют чистую логику решений — без сборки приложения,
/// без GPU и без сети. Добавлены, но НЕ запускались (запрет сборок/прогонов в этом шаге).
/// </summary>
public class RunTelemetryTests
{
    // ------------------------------------------------------------------
    // Dedup шумных алертов с эскалацией
    // ------------------------------------------------------------------

    [Fact]
    public void AlertGate_FirstOccurrencePasses_AndIdenticalRepeatIsSuppressed()
    {
        LogGate.ResetAlerts();
        LogGate.AlertBaseSeconds = 60;
        LogGate.AlertMaxSeconds = 3600;

        Assert.True(LogGate.PassAlert("dust:DOGEUSDT", "0.661|1|5|true", out var repeats, out var escalation));
        Assert.Equal(0, repeats);
        Assert.Equal(0, escalation);

        Assert.False(LogGate.PassAlert("dust:DOGEUSDT", "0.661|1|5|true", out _, out _));
    }

    [Fact]
    public void AlertGate_ChangedStatePassesImmediately()
    {
        LogGate.ResetAlerts();
        LogGate.AlertBaseSeconds = 60;

        Assert.True(LogGate.PassAlert("execution-state:XRPUSDT", "stale:#s", out _, out _));
        Assert.False(LogGate.PassAlert("execution-state:XRPUSDT", "stale:#s", out _, out _));
        Assert.True(LogGate.PassAlert("execution-state:XRPUSDT", "unknown-order-list", out _, out var escalation));
        Assert.Equal(0, escalation); // новое состояние сбрасывает ступень молчания
    }

    [Fact]
    public void AlertGate_IntervalGrowsExponentially_AndIsCapped()
    {
        LogGate.AlertBaseSeconds = 60;
        LogGate.AlertMaxSeconds = 3600;

        Assert.Equal(60, LogGate.AlertIntervalSeconds(0));
        Assert.Equal(120, LogGate.AlertIntervalSeconds(1));
        Assert.Equal(240, LogGate.AlertIntervalSeconds(2));
        Assert.Equal(3600, LogGate.AlertIntervalSeconds(10));
        Assert.Equal(3600, LogGate.AlertIntervalSeconds(16));
    }

    [Fact]
    public void AlertGate_DisabledSuppressionPassesEverything()
    {
        LogGate.ResetAlerts();
        var heartbeat = LogGate.HeartbeatSeconds;
        try
        {
            LogGate.HeartbeatSeconds = -1;
            Assert.True(LogGate.PassAlert("k", "same", out _, out _));
            Assert.True(LogGate.PassAlert("k", "same", out _, out _));
        }
        finally
        {
            LogGate.HeartbeatSeconds = heartbeat;
        }
    }

    // ------------------------------------------------------------------
    // Перцентили latency инференса
    // ------------------------------------------------------------------

    [Fact]
    public void Percentiles_UseInclusiveInterpolation()
    {
        var samples = new double[] { 10, 20, 30, 40, 50 };
        Assert.Equal(30, MetricsCollector.Percentile(samples, 0.50), 3);
        Assert.Equal(42, MetricsCollector.Percentile(samples, 0.90), 3);
        Assert.Equal(49.2, MetricsCollector.Percentile(samples, 0.99), 3);
    }

    [Fact]
    public void Percentiles_EmptyAndSingleSampleAreSafe()
    {
        Assert.Equal(0, MetricsCollector.Percentile(Array.Empty<double>(), 0.9));
        Assert.Equal(47, MetricsCollector.Percentile(new double[] { 47 }, 0.99), 3);
    }

    [Fact]
    public void InferenceWindow_KeepsPercentilesButNotUnboundedMemory()
    {
        var metrics = new MetricsCollector();
        for (var i = 1; i <= MetricsCollector.InferenceSampleWindow + 200; i++)
            metrics.RecordInferenceTime(i);

        var percentiles = metrics.GetInferencePercentiles();
        Assert.Equal(MetricsCollector.InferenceSampleWindow, percentiles.Samples);
        Assert.True(percentiles.P99 >= percentiles.P90);
        Assert.True(percentiles.P90 >= percentiles.P50);
        Assert.Equal(MetricsCollector.InferenceSampleWindow + 200, percentiles.Max);
    }

    [Fact]
    public void LoopLiveness_IsRecordedPerIteration()
    {
        var metrics = new MetricsCollector();
        Assert.Null(metrics.LastLoopIterationUtc);
        Assert.False(metrics.EngineRunning);

        metrics.SetEngineRunning(true);
        metrics.RecordLoopIteration(120);
        metrics.RecordLoopIteration(450);

        Assert.Equal(2, metrics.LoopIterations);
        Assert.True(metrics.EngineRunning);
        Assert.Equal(450, metrics.LastLoopDurationMs, 3);
        Assert.Equal(450, metrics.MaxLoopDurationMs, 3);
        Assert.NotNull(metrics.LastLoopIterationUtc);
    }

    // ------------------------------------------------------------------
    // Тренд памяти: плоский тренд — критерий soak
    // ------------------------------------------------------------------

    [Fact]
    public void MemoryTrend_FlatSeriesIsZero()
    {
        var start = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        var samples = Enumerable.Range(0, 13)
            .Select(i => (start.AddMinutes(i * 5), 512d))
            .ToList();

        Assert.Equal(0, ResourceHeartbeatService.ComputeTrendMbPerHour(samples), 3);
    }

    [Fact]
    public void MemoryTrend_LinearGrowthIsReportedPerHour()
    {
        var start = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        var samples = Enumerable.Range(0, 13)
            .Select(i => (start.AddMinutes(i * 5), 512d + i * 10d)) // +120 МБ/час
            .ToList();

        Assert.Equal(120, ResourceHeartbeatService.ComputeTrendMbPerHour(samples), 1);
    }

    [Fact]
    public void MemoryTrend_ShortWindowIsNotATrend()
    {
        var start = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        var samples = Enumerable.Range(0, 5)
            .Select(i => (start.AddMinutes(i), 512d + i * 50d))
            .ToList();

        Assert.Equal(0, ResourceHeartbeatService.ComputeTrendMbPerHour(samples));
    }

    // ------------------------------------------------------------------
    // Ротация под soak
    // ------------------------------------------------------------------

    [Fact]
    public void SoakMode_RaisesRotationFloors_AndKeepsLargerOperatorValues()
    {
        var config = new LoggingConfig
        {
            MaxFileSizeMb = 25,
            RetainedFileCount = 14,
            ExchangeMaxFileSizeMb = 100,
            ExchangeRetainedFileCount = 30,
            SoakMode = true
        };

        Assert.Equal(100, config.EffectiveMaxFileSizeMb(LogChannel.Trade));
        Assert.Equal(48, config.EffectiveRetainedFileCount(LogChannel.Trade));
        Assert.Equal(200, config.EffectiveMaxFileSizeMb(LogChannel.Exchange));
        Assert.Equal(60, config.EffectiveRetainedFileCount(LogChannel.Exchange));

        config.MaxFileSizeMb = 500;
        Assert.Equal(500, config.EffectiveMaxFileSizeMb(LogChannel.Trade));
    }

    [Fact]
    public void Rotation_WithoutSoakUsesOperatorBudgets()
    {
        var config = new LoggingConfig
        {
            MaxFileSizeMb = 50,
            RetainedFileCount = 30,
            ExchangeMaxFileSizeMb = 100,
            ExchangeRetainedFileCount = 30,
            SoakMode = false
        };

        Assert.Equal(50, config.EffectiveMaxFileSizeMb(LogChannel.Ai));
        Assert.Equal(30, config.EffectiveRetainedFileCount(LogChannel.Ai));
        Assert.Equal(100, config.EffectiveMaxFileSizeMb(LogChannel.Exchange));
        config.Validate();
    }

    [Fact]
    public void LoggingConfig_RejectsInconsistentAlertEscalation()
    {
        var config = new LoggingConfig { AlertEscalationBaseSeconds = 600, AlertEscalationMaxSeconds = 60 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());
    }

    // ------------------------------------------------------------------
    // Атрибуция прогона
    // ------------------------------------------------------------------

    [Fact]
    public void BuildInfo_HashIsStableAndShort()
    {
        var first = BuildInfo.Hash;
        Assert.Equal(first, BuildInfo.Hash);
        Assert.True(first == "unknown" || first.Length == 16);
        Assert.False(string.IsNullOrWhiteSpace(BuildInfo.Version));
    }

    [Fact]
    public void ContractVersions_CarryFormulaAndExternalVersions()
    {
        var versions = AITradingSystem.Services.Trading.E1Runtime.ContractVersions;
        Assert.Equal(AITradingSystem.Core.Indicators.IndicatorFormulaVersion.Version, versions["indicators"]);
        Assert.Equal(AITradingSystem.Services.Trading.ExternalPositionService.ContractVersion, versions["external"]);
        Assert.True(versions.ContainsKey("e1"));
    }
}
