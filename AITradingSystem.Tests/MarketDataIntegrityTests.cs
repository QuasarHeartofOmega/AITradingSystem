using AITradingSystem.Common.Configuration;
using AITradingSystem.Core.Indicators;
using AITradingSystem.Core.Models.MarketData;
using AITradingSystem.Services.Analysis;
using AITradingSystem.Services.Monitoring;
using AITradingSystem.Services.Trading;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITradingSystem.Tests;

/// <summary>
/// P1.4: целостность данных после реконнекта WS — сетка свечей, REST-перезагрузка,
/// повторный прогрев и fail-closed запрет входов на протухших данных.
/// Тесты добавлены, но не запускались (запрет сборок/проверок в проходе 21).
/// </summary>
public class MarketDataIntegrityTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private static OHLCV Candle(string symbol, DateTime openTime, decimal close = 100m, decimal volume = 10m) => new()
    {
        Symbol = symbol,
        OpenTime = openTime,
        CloseTime = openTime + Interval - TimeSpan.FromMilliseconds(1),
        Open = close,
        High = close + 1m,
        Low = close - 1m,
        Close = close,
        Volume = volume,
        QuoteVolume = volume * close,
        TradesCount = 1
    };

    private static List<OHLCV> ClosedHistory(string symbol, int count, DateTime? lastClosedOpenTime = null)
    {
        var last = lastClosedOpenTime ?? CandleSchedule.GetLastClosedOpenTime(DateTime.UtcNow, Interval);
        var list = new List<OHLCV>(count);
        for (var i = count - 1; i >= 0; i--)
            list.Add(Candle(symbol, last - TimeSpan.FromTicks(Interval.Ticks * i), 100m + i % 7, 10m + i % 5));
        return list;
    }

    private static MarketAnalyzer NewAnalyzer() => new(NullLogger<MarketAnalyzer>.Instance);

    [Fact]
    public void CandleSchedule_Parses_Valid_Intervals()
    {
        Assert.True(CandleSchedule.TryParseInterval("1m", out var m1));
        Assert.Equal(TimeSpan.FromMinutes(1), m1);
        Assert.True(CandleSchedule.TryParseInterval("15m", out var m15));
        Assert.Equal(TimeSpan.FromMinutes(15), m15);
        Assert.True(CandleSchedule.TryParseInterval("4h", out var h4));
        Assert.Equal(TimeSpan.FromHours(4), h4);
        Assert.True(CandleSchedule.TryParseInterval("1d", out var d1));
        Assert.Equal(TimeSpan.FromDays(1), d1);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0m")]
    [InlineData("-1m")]
    [InlineData("15x")]
    [InlineData("m")]
    [InlineData("1.5m")]
    public void CandleSchedule_Rejects_Invalid_Intervals(string text)
    {
        Assert.False(CandleSchedule.TryParseInterval(text, out _));
    }

    [Fact]
    public void CandleSchedule_Computes_Current_And_LastClosed_OpenTime()
    {
        var now = new DateTime(2026, 11, 24, 12, 7, 30, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 11, 24, 12, 0, 0, DateTimeKind.Utc), CandleSchedule.GetCurrentOpenTime(now, Interval));
        Assert.Equal(new DateTime(2026, 11, 24, 11, 45, 0, DateTimeKind.Utc), CandleSchedule.GetLastClosedOpenTime(now, Interval));
    }

    [Fact]
    public void IndicatorCalculator_Accepts_Contiguous_Closed_Candles()
    {
        var calc = new IndicatorCalculator("BTCUSDT");
        var start = new DateTime(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(CandleAppendResult.Accepted, calc.TryAppendClosed(Candle("BTCUSDT", start), Interval));
        Assert.Equal(CandleAppendResult.Accepted, calc.TryAppendClosed(Candle("BTCUSDT", start + Interval), Interval));
        Assert.Equal(2, calc.ClosedCandles);
        Assert.Equal(start + Interval, calc.LastClosedOpenTime);
    }

    [Fact]
    public void IndicatorCalculator_Detects_Duplicate_OutOfOrder_And_Gap()
    {
        var calc = new IndicatorCalculator("BTCUSDT");
        var start = new DateTime(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);
        calc.TryAppendClosed(Candle("BTCUSDT", start), Interval);
        calc.TryAppendClosed(Candle("BTCUSDT", start + Interval), Interval);

        Assert.Equal(CandleAppendResult.Duplicate, calc.TryAppendClosed(Candle("BTCUSDT", start + Interval), Interval));
        Assert.Equal(CandleAppendResult.OutOfOrder, calc.TryAppendClosed(Candle("BTCUSDT", start), Interval));
        Assert.Equal(CandleAppendResult.Gap, calc.TryAppendClosed(Candle("BTCUSDT", start + 3 * Interval), Interval));

        // Разрыв не должен маскироваться: свеча после дыры не попала в индикаторы.
        Assert.Equal(2, calc.ClosedCandles);
        Assert.Equal(start + Interval, calc.LastClosedOpenTime);
    }

    [Fact]
    public void IndicatorCalculator_Reset_Clears_Candle_Sequence()
    {
        var calc = new IndicatorCalculator("BTCUSDT");
        var start = new DateTime(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);
        calc.TryAppendClosed(Candle("BTCUSDT", start), Interval);
        calc.Reset();

        Assert.Null(calc.LastClosedOpenTime);
        Assert.Equal(0, calc.ClosedCandles);
        Assert.Equal(CandleAppendResult.Accepted, calc.TryAppendClosed(Candle("BTCUSDT", start + 10 * Interval), Interval));
    }

    [Fact]
    public void MarketAnalyzer_Reloads_Continuous_History_And_Warms_Indicators()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);

        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out var reason));
        Assert.Equal(string.Empty, reason);
        Assert.False(analyzer.IsRecoveryRequired("BTCUSDT"));

        var warmup = analyzer.GetWarmupInfo("BTCUSDT");
        Assert.True(warmup.Ready);
        Assert.Equal(250, warmup.Candles);
    }

    [Fact]
    public void MarketAnalyzer_Rejects_Gapped_Rest_History()
    {
        var analyzer = NewAnalyzer();
        var history = ClosedHistory("BTCUSDT", 250);
        history.RemoveAt(100);

        Assert.False(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, DateTime.UtcNow, out var reason));
        Assert.Equal("history-gap", reason);
    }

    [Fact]
    public void MarketAnalyzer_Rejects_Duplicate_Rest_History()
    {
        var analyzer = NewAnalyzer();
        var history = ClosedHistory("BTCUSDT", 250);
        history.Add(history[^1]);

        Assert.False(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, DateTime.UtcNow, out var reason));
        Assert.Equal("duplicate-candle", reason);
    }

    [Fact]
    public void MarketAnalyzer_Rejects_Insufficient_History()
    {
        var analyzer = NewAnalyzer();
        var history = ClosedHistory("BTCUSDT", 50);

        Assert.False(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, DateTime.UtcNow, out var reason));
        Assert.StartsWith("insufficient-history", reason);
    }

    [Fact]
    public void MarketAnalyzer_Rejects_Stale_Rest_History()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var expectedLast = CandleSchedule.GetLastClosedOpenTime(now, Interval);
        var history = ClosedHistory("BTCUSDT", 250, expectedLast - 2 * Interval);

        Assert.False(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out var reason));
        Assert.Equal("stale-history", reason);
    }

    [Fact]
    public void MarketAnalyzer_Freshness_Requires_Kline_And_Book()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _));

        // P0.3: REST-прогрев не подтверждает живой стрим.
        // P0.3a шаг 2: суффикс awaiting-live-tick указывает, каких сообщений не хватает.
        Assert.False(analyzer.IsDataFresh("BTCUSDT", now, TimeSpan.FromSeconds(30), out var awaiting));
        Assert.Equal("awaiting-live-tick:both", awaiting);

        // Один kline без стакана больше не объявляет символ живым.
        analyzer.NoteKline("BTCUSDT", now);
        Assert.False(analyzer.IsDataFresh("BTCUSDT", now, TimeSpan.FromSeconds(30), out var noBook));
        Assert.Equal("awaiting-live-tick:book", noBook);

        analyzer.NoteOrderBook("BTCUSDT", now);
        Assert.True(analyzer.IsDataFresh("BTCUSDT", now, TimeSpan.FromSeconds(30), out _));

        var later = now + TimeSpan.FromSeconds(31);
        Assert.False(analyzer.IsDataFresh("BTCUSDT", later, TimeSpan.FromSeconds(30), out var stale));
        Assert.Equal("stale-kline", stale);

        analyzer.NoteKline("BTCUSDT", later);
        Assert.False(analyzer.IsDataFresh("BTCUSDT", later, TimeSpan.FromSeconds(30), out var staleBook));
        Assert.Equal("stale-book", staleBook);

        analyzer.NoteOrderBook("BTCUSDT", later);
        Assert.True(analyzer.IsDataFresh("BTCUSDT", later, TimeSpan.FromSeconds(30), out _));
    }

    [Fact]
    public void MarketAnalyzer_RecoveryRequired_Blocks_Snapshot_And_Freshness()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _));
        analyzer.NoteKline("BTCUSDT", now);
        analyzer.NoteOrderBook("BTCUSDT", now);
        Assert.NotNull(analyzer.GetIndicatorSnapshot("BTCUSDT", history[^1]));

        analyzer.MarkRecoveryRequired("BTCUSDT", "ws-reconnected");
        Assert.True(analyzer.IsRecoveryRequired("BTCUSDT"));
        Assert.Null(analyzer.GetIndicatorSnapshot("BTCUSDT", history[^1]));
        Assert.False(analyzer.IsDataFresh("BTCUSDT", now, TimeSpan.FromSeconds(30), out var reason));
        Assert.Equal("ws-reconnected", reason);

        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _));
        analyzer.NoteKline("BTCUSDT", now);
        analyzer.NoteOrderBook("BTCUSDT", now);
        Assert.True(analyzer.IsDataFresh("BTCUSDT", now, TimeSpan.FromSeconds(30), out _));
    }

    [Fact]
    public void MarketAnalyzer_Closed_Candle_Gap_Marks_Recovery()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _));

        var lastClosed = history[^1].OpenTime;
        // Пропущена одна закрытая свеча: следующая закрытая приходит с дырой.
        var gapped = Candle("BTCUSDT", lastClosed + 2 * Interval);
        // Делаем свечу уже закрытой для контракта UpdateIndicators.
        gapped.CloseTime = now - TimeSpan.FromMilliseconds(1);

        var result = analyzer.UpdateIndicators("BTCUSDT", gapped, Interval, now);
        Assert.Equal(CandleAppendResult.Gap, result);
        Assert.True(analyzer.IsRecoveryRequired("BTCUSDT"));
        Assert.False(analyzer.IsDataFresh("BTCUSDT", now, TimeSpan.FromSeconds(30), out var reason));
        Assert.Equal("candle-gap", reason);
    }

    [Fact]
    public void MarketAnalyzer_Duplicate_Closed_Candle_Does_Not_Advance_History()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _));

        var result = analyzer.UpdateIndicators("BTCUSDT", history[^1], Interval, now);
        Assert.Equal(CandleAppendResult.Duplicate, result);
        Assert.Equal(250, analyzer.GetWarmupInfo("BTCUSDT").Candles);
        Assert.False(analyzer.IsRecoveryRequired("BTCUSDT"));
    }

    [Fact]
    public void Config_Validates_MarketData_Integrity_Settings()
    {
        var config = new TradingConfig { MarketDataMaxAgeSeconds = 4 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataRecoveryRetrySeconds = 4 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataMaxAgeSeconds = 30, MarketDataRecoveryRetrySeconds = 15 };
        config.Validate();
    }

    [Fact]
    public void Metrics_Record_MarketData_Integrity_Events()
    {
        var metrics = new MetricsCollector();
        metrics.RecordMarketDataDisconnect();
        metrics.RecordMarketDataReconnect();
        metrics.RecordMarketDataGap();
        metrics.RecordMarketDataRecovery(success: false);
        metrics.RecordMarketDataRecovery(success: true);
        metrics.RecordMarketDataStaleEntryBlock();

        Assert.Equal(1, metrics.MarketDataDisconnects);
        Assert.Equal(1, metrics.MarketDataReconnects);
        Assert.Equal(1, metrics.MarketDataGaps);
        Assert.Equal(1, metrics.MarketDataRecoveries);
        Assert.Equal(1, metrics.MarketDataRecoveryFailures);
        Assert.Equal(1, metrics.MarketDataStaleEntryBlocks);
        Assert.Contains("market-data disconnects 1", metrics.GetSummary());
        Assert.Contains("stale-entry blocks 1", metrics.GetSummary());
    }

    /// <summary>
    /// P0.3: REST-прогрев — это history_reloaded, а не stream_live. Входы разрешает только живой WS-тик.
    /// Тесты добавлены, но не запускались (запрет сборок/прогонов в этом проходе).
    /// </summary>
    [Fact]
    public void MarketAnalyzer_RestReload_Does_Not_Fake_Live_Tick()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);

        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));
        analyzer.NoteOrderBook("BTCUSDT", now);

        Assert.False(analyzer.IsRecoveryRequired("BTCUSDT"));
        Assert.True(analyzer.IsAwaitingLiveTick("BTCUSDT", out var deadline));
        Assert.Equal(now + TimeSpan.FromSeconds(20), deadline);
        Assert.False(analyzer.IsDataFresh("BTCUSDT", now, TimeSpan.FromSeconds(30), out var reason));
        Assert.Equal("awaiting-live-tick:kline", reason);
        Assert.False(analyzer.IsLiveTickOverdue("BTCUSDT", now));
        Assert.True(analyzer.IsLiveTickOverdue("BTCUSDT", now + TimeSpan.FromSeconds(21)));

        analyzer.NoteKline("BTCUSDT", now + TimeSpan.FromSeconds(5));
        Assert.False(analyzer.IsAwaitingLiveTick("BTCUSDT", out _));
        Assert.True(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out var ttl));
        Assert.Equal(5d, ttl, 3);
        Assert.False(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out _));
        Assert.True(analyzer.IsDataFresh("BTCUSDT", now + TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), out _));
    }

    [Fact]
    public void MarketAnalyzer_Resubscribe_Attempts_Extend_Window_And_Reset_On_Live_Tick()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));

        var window = TimeSpan.FromSeconds(20);
        Assert.Equal(1, analyzer.NoteResubscribeAttempt("BTCUSDT", now + TimeSpan.FromSeconds(21), window));
        Assert.Equal(2, analyzer.NoteResubscribeAttempt("BTCUSDT", now + TimeSpan.FromSeconds(42), window));
        Assert.True(analyzer.IsLiveTickOverdue("BTCUSDT", now + TimeSpan.FromSeconds(63)));

        analyzer.NoteKline("BTCUSDT", now + TimeSpan.FromSeconds(63));
        // P0.3a шаг 2: сброс попыток требует оба типа сообщений, kline в одиночку не подтверждает live.
        Assert.Equal(2, analyzer.GetResubscribeAttempts("BTCUSDT"));
        analyzer.NoteOrderBook("BTCUSDT", now + TimeSpan.FromSeconds(63));
        Assert.Equal(0, analyzer.GetResubscribeAttempts("BTCUSDT"));
        Assert.False(analyzer.IsLiveTickOverdue("BTCUSDT", now + TimeSpan.FromSeconds(100)));
    }

    [Fact]
    public void MarketAnalyzer_Quarantine_Blocks_Entries_And_Expires_Into_Recovery()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _));
        analyzer.NoteKline("BTCUSDT", now);
        analyzer.NoteOrderBook("BTCUSDT", now);
        Assert.True(analyzer.IsDataFresh("BTCUSDT", now, TimeSpan.FromSeconds(30), out _));

        analyzer.Quarantine("BTCUSDT", "no-live-tick:stale-kline", now, TimeSpan.FromSeconds(300));
        Assert.True(analyzer.IsQuarantined("BTCUSDT", now + TimeSpan.FromSeconds(10), out var qReason));
        Assert.Equal("no-live-tick:stale-kline", qReason);
        Assert.False(analyzer.IsDataFresh("BTCUSDT", now + TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), out var blocked));
        Assert.StartsWith("quarantined", blocked);
        Assert.Null(analyzer.GetIndicatorSnapshot("BTCUSDT", history[^1]));
        Assert.False(analyzer.TryLiftExpiredQuarantine("BTCUSDT", now + TimeSpan.FromSeconds(10)));

        Assert.True(analyzer.TryLiftExpiredQuarantine("BTCUSDT", now + TimeSpan.FromSeconds(301)));
        Assert.True(analyzer.IsRecoveryRequired("BTCUSDT"));
        // Снятие срока не равно разрешению входа: символ вернулся в recovery, данные непригодны.
        Assert.False(analyzer.IsDataFresh("BTCUSDT", now + TimeSpan.FromSeconds(301), TimeSpan.FromSeconds(30), out var afterLift));
        Assert.Equal("quarantine-expired", afterLift);
        Assert.True(analyzer.TryConsumeQuarantineLift("BTCUSDT", out var lift, out var served));
        Assert.Equal("no-live-tick:stale-kline", lift);
        Assert.Equal(301d, served, 3);
        Assert.False(analyzer.TryConsumeQuarantineLift("BTCUSDT", out _, out _));
    }

    [Fact]
    public void MarketAnalyzer_Live_Ticks_Lift_Quarantine_Early_Only_With_Both_Streams()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _));
        analyzer.Quarantine("BTCUSDT", "no-live-tick:stale-kline", now, TimeSpan.FromSeconds(300));

        // P0.3a шаг 2: один kline после карантина не снимает её — стакан тоже должен вернуться.
        analyzer.NoteKline("BTCUSDT", now + TimeSpan.FromSeconds(30));
        Assert.True(analyzer.IsQuarantined("BTCUSDT", now + TimeSpan.FromSeconds(30), out _));
        Assert.False(analyzer.TryConsumeQuarantineLift("BTCUSDT", out _, out _));

        analyzer.NoteOrderBook("BTCUSDT", now + TimeSpan.FromSeconds(31));
        Assert.False(analyzer.IsQuarantined("BTCUSDT", now + TimeSpan.FromSeconds(31), out _));
        Assert.True(analyzer.TryConsumeQuarantineLift("BTCUSDT", out _, out var served));
        Assert.Equal(31d, served, 3);
    }

    /// <summary>
    /// P0.3a шаг 2: live-подтверждение требует kline И стакан после начала ожидания.
    /// Тесты добавлены, но не запускались (запрет сборок/прогонов в этом проходе).
    /// </summary>
    [Fact]
    public void MarketAnalyzer_Kline_Only_Does_Not_Confirm_Live()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));

        analyzer.NoteKline("BTCUSDT", now + TimeSpan.FromSeconds(5));
        analyzer.NoteKline("BTCUSDT", now + TimeSpan.FromSeconds(10));

        Assert.True(analyzer.IsAwaitingLiveTick("BTCUSDT", out _));
        Assert.False(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out _));
        Assert.False(analyzer.IsDataFresh("BTCUSDT", now + TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), out var reason));
        Assert.Equal("awaiting-live-tick:book", reason);
        // Молчание стакана продолжает эскалацию recovery, а не маскируется живым kline.
        Assert.True(analyzer.IsLiveTickOverdue("BTCUSDT", now + TimeSpan.FromSeconds(21)));
    }

    [Fact]
    public void MarketAnalyzer_Book_Only_Does_Not_Confirm_Live()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));

        analyzer.NoteOrderBook("BTCUSDT", now + TimeSpan.FromSeconds(5));

        Assert.True(analyzer.IsAwaitingLiveTick("BTCUSDT", out _));
        Assert.False(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out _));
        Assert.False(analyzer.IsDataFresh("BTCUSDT", now + TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), out var reason));
        Assert.Equal("awaiting-live-tick:kline", reason);
        Assert.True(analyzer.IsLiveTickOverdue("BTCUSDT", now + TimeSpan.FromSeconds(21)));
    }

    [Fact]
    public void MarketAnalyzer_Pre_Reload_Book_Does_Not_Count_For_Live_Confirmation()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));
        analyzer.NoteKline("BTCUSDT", now);
        analyzer.NoteOrderBook("BTCUSDT", now);
        Assert.True(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out _));

        // Реконнект: старый стакан до нового REST-прогрева не подтверждает новый live-цикл.
        var later = now + TimeSpan.FromSeconds(60);
        analyzer.MarkRecoveryRequired("BTCUSDT", "ws-reconnected");
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, later, out _, TimeSpan.FromSeconds(20)));

        analyzer.NoteKline("BTCUSDT", later + TimeSpan.FromSeconds(5));
        Assert.True(analyzer.IsAwaitingLiveTick("BTCUSDT", out _));
        Assert.False(analyzer.IsDataFresh("BTCUSDT", later + TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), out var reason));
        Assert.Equal("awaiting-live-tick:book", reason);

        analyzer.NoteOrderBook("BTCUSDT", later + TimeSpan.FromSeconds(6));
        Assert.False(analyzer.IsAwaitingLiveTick("BTCUSDT", out _));
        Assert.True(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out var ttl));
        Assert.Equal(6d, ttl, 3);
    }

    /// <summary>
    /// P0.3a шаг 3: серия карантинов растёт до live-подтверждения обоих стримов;
    /// истечение срока серию не сбрасывает — backoff должен переживать expiry-lift.
    /// Тесты добавлены, но не запускались (запрет сборок/прогонов в этом проходе).
    /// </summary>
    [Fact]
    public void MarketAnalyzer_Quarantine_Streak_Resets_Only_On_Live_Confirmation()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        var history = ClosedHistory("BTCUSDT", 250);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));

        Assert.Equal(1, analyzer.Quarantine("BTCUSDT", "no-live-tick", now, TimeSpan.FromSeconds(300)));
        Assert.True(analyzer.TryLiftExpiredQuarantine("BTCUSDT", now + TimeSpan.FromSeconds(301)));
        Assert.Equal(1, analyzer.GetQuarantineStreak("BTCUSDT"));

        var second = now + TimeSpan.FromSeconds(301);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, second, out _, TimeSpan.FromSeconds(20)));
        Assert.Equal(2, analyzer.Quarantine("BTCUSDT", "no-live-tick", second, TimeSpan.FromSeconds(600)));

        // Live-подтверждение обоих стримов во время карантина сбрасывает серию и снимает карантин досрочно.
        var third = second + TimeSpan.FromSeconds(1);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, third, out _, TimeSpan.FromSeconds(20)));
        analyzer.NoteKline("BTCUSDT", third + TimeSpan.FromSeconds(2));
        analyzer.NoteOrderBook("BTCUSDT", third + TimeSpan.FromSeconds(2));
        Assert.True(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out _));
        Assert.False(analyzer.IsQuarantined("BTCUSDT", third + TimeSpan.FromSeconds(2), out _));
        Assert.Equal(0, analyzer.GetQuarantineStreak("BTCUSDT"));
        Assert.Equal(1, analyzer.Quarantine("BTCUSDT", "no-live-tick", third + TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(300)));
    }

    /// <summary>
    /// P0.3a шаг 3: общий реконнект сохраняет прогресс здоровой пары с непрерывной сеткой свечей
    /// без REST-перезагрузки, но вход требует свежие kline И стакан после реконнекта.
    /// </summary>
    [Fact]
    public void MarketAnalyzer_Reconnect_Keeps_Continuous_History_Without_Rest_Reload()
    {
        var analyzer = NewAnalyzer();
        // now — середина текущей незакрытой свечи: малые смещения не пересекают границу интервала.
        var lastClosed = CandleSchedule.GetLastClosedOpenTime(DateTime.UtcNow, Interval);
        var now = lastClosed + Interval + TimeSpan.FromSeconds(Interval.TotalSeconds / 2);
        var history = ClosedHistory("BTCUSDT", 250, lastClosed);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));
        analyzer.NoteKline("BTCUSDT", now);
        analyzer.NoteOrderBook("BTCUSDT", now);
        Assert.True(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out _));

        // Здоровая пара на момент реконнекта: индикаторы сохраняются, REST не нужен.
        var up = now + TimeSpan.FromSeconds(5);
        Assert.True(analyzer.TryResumeAfterReconnect("BTCUSDT", up, Interval, TimeSpan.FromSeconds(20)));
        Assert.False(analyzer.IsRecoveryRequired("BTCUSDT"));
        Assert.False(analyzer.IsDataFresh("BTCUSDT", up, TimeSpan.FromSeconds(30), out var awaiting));
        Assert.Equal("awaiting-live-tick:both", awaiting);

        // Старые (до реконнекта) сообщения не подтверждают новый live-цикл.
        analyzer.NoteKline("BTCUSDT", up + TimeSpan.FromSeconds(1));
        Assert.False(analyzer.IsDataFresh("BTCUSDT", up + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), out var noBook));
        Assert.Equal("awaiting-live-tick:book", noBook);
        analyzer.NoteOrderBook("BTCUSDT", up + TimeSpan.FromSeconds(2));
        Assert.True(analyzer.IsDataFresh("BTCUSDT", up + TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), out _));
        Assert.True(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out _));

        // После ws-disconnected пара с непрерывной сеткой тоже возвращается без REST.
        analyzer.MarkRecoveryRequired("BTCUSDT", "ws-disconnected");
        Assert.True(analyzer.TryResumeAfterReconnect("BTCUSDT", up + TimeSpan.FromSeconds(3), Interval, TimeSpan.FromSeconds(20)));
        Assert.False(analyzer.IsRecoveryRequired("BTCUSDT"));
    }

    [Fact]
    public void MarketAnalyzer_Reconnect_Requires_Rest_When_Closed_Candle_Missed_Or_Quarantined()
    {
        var analyzer = NewAnalyzer();
        var lastClosed = CandleSchedule.GetLastClosedOpenTime(DateTime.UtcNow, Interval);
        var now = lastClosed + Interval + TimeSpan.FromSeconds(Interval.TotalSeconds / 2);
        var history = ClosedHistory("BTCUSDT", 250, lastClosed);
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));
        analyzer.NoteKline("BTCUSDT", now);
        analyzer.NoteOrderBook("BTCUSDT", now);
        Assert.True(analyzer.TryConsumeLiveConfirmation("BTCUSDT", out _));

        // Пропущена закрытая свеча (даун длиннее интервала) — сетка разорвана, нужен REST.
        analyzer.MarkRecoveryRequired("BTCUSDT", "ws-disconnected");
        var late = now + Interval + TimeSpan.FromSeconds(1);
        Assert.False(analyzer.TryResumeAfterReconnect("BTCUSDT", late, Interval, TimeSpan.FromSeconds(20)));
        Assert.True(analyzer.IsRecoveryRequired("BTCUSDT"));

        // Реальная проблема данных (candle-gap) не лечится resume — только REST.
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));
        analyzer.MarkRecoveryRequired("BTCUSDT", "candle-gap");
        Assert.False(analyzer.TryResumeAfterReconnect("BTCUSDT", now + TimeSpan.FromSeconds(1), Interval, TimeSpan.FromSeconds(20)));

        // Карантин не снимается реконнектом.
        Assert.True(analyzer.TryReloadHistory("BTCUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));
        analyzer.Quarantine("BTCUSDT", "no-live-tick", now, TimeSpan.FromSeconds(300));
        Assert.False(analyzer.TryResumeAfterReconnect("BTCUSDT", now + TimeSpan.FromSeconds(10), Interval, TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public void Config_Validates_Quarantine_Backoff_Cap()
    {
        var config = new TradingConfig { MarketDataQuarantineMaxSeconds = 30 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataQuarantineSeconds = 300, MarketDataQuarantineMaxSeconds = 120 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig();
        config.Validate();
    }

    [Fact]
    public void Config_Validates_MarketData_Live_Confirm_Settings()
    {
        var config = new TradingConfig { MarketDataLiveConfirmSeconds = 4 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataMaxResubscribeAttempts = 6 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataQuarantineSeconds = 10 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataReconnectCooldownSeconds = 5 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig();
        config.Validate();
    }

    [Fact]
    public void Metrics_Record_Live_Confirm_And_Quarantine_Events()
    {
        var metrics = new MetricsCollector();
        metrics.RecordMarketDataRecoveryAttempt();
        metrics.RecordMarketDataRecoveryAttempt();
        metrics.RecordMarketDataLiveConfirmed(4d);
        metrics.RecordMarketDataLiveConfirmed(8d);
        metrics.RecordMarketDataResubscribe();
        metrics.RecordMarketDataReconnectRequest();
        metrics.RecordMarketDataQuarantine();
        metrics.RecordMarketDataQuarantineLift();

        Assert.Equal(2, metrics.MarketDataRecoveryAttempts);
        Assert.Equal(2, metrics.MarketDataLiveConfirmations);
        Assert.Equal(6d, metrics.MarketDataMeanTimeToLiveSeconds, 3);
        Assert.Equal(8d, metrics.MarketDataMaxTimeToLiveSeconds, 3);
        Assert.Equal(1, metrics.MarketDataResubscribes);
        Assert.Equal(1, metrics.MarketDataReconnectRequests);
        Assert.Equal(1, metrics.MarketDataQuarantines);
        Assert.Equal(1, metrics.MarketDataQuarantineLifts);
        Assert.Contains("live confirmations 2", metrics.GetSummary());
        Assert.Contains("quarantines 1", metrics.GetSummary());
    }

    /// <summary>
    /// P0.3a шаги 3–4: backoff-серия/эскалация, фактические секунды карантина, причины реконнекта,
    /// collateral-эффект общего реконнекта и recovery-циклы по символам.
    /// Тесты добавлены, но не запускались (запрет сборок/прогонов в этом проходе).
    /// </summary>
    [Fact]
    public void Metrics_Record_Reconnect_Isolation_And_Quarantine_Backoff()
    {
        var metrics = new MetricsCollector();
        metrics.RecordMarketDataReconnectRequest("no-live-tick:stale-kline");
        metrics.RecordMarketDataReconnectRequest("no-live-tick:stale-kline");
        metrics.RecordMarketDataReconnectRequest("awaiting-live-tick:book");
        metrics.RecordMarketDataQuarantine(1);
        metrics.RecordMarketDataQuarantine(3);
        metrics.RecordMarketDataQuarantineEscalation();
        metrics.RecordMarketDataQuarantineServed(300d);
        metrics.RecordMarketDataQuarantineServed(600d);
        metrics.RecordMarketDataQuarantineLift();
        metrics.RecordMarketDataReconnectKept();
        metrics.RecordMarketDataReconnectKept();
        metrics.RecordMarketDataReconnectReload();
        metrics.RecordMarketDataRecoveryCycle("ENJUSDT", success: false);
        metrics.RecordMarketDataRecoveryCycle("ENJUSDT", success: true);
        metrics.RecordMarketDataRecoveryCycle("DOGEUSDT", success: true);

        Assert.Equal(3, metrics.MarketDataReconnectRequests);
        Assert.Equal(2, metrics.MarketDataReconnectCauses["no-live-tick:stale-kline"]);
        Assert.Equal(1, metrics.MarketDataReconnectCauses["awaiting-live-tick:book"]);
        Assert.Equal(2, metrics.MarketDataQuarantines);
        Assert.Equal(3, metrics.MarketDataQuarantineMaxStreak);
        Assert.Equal(1, metrics.MarketDataQuarantineEscalations);
        Assert.Equal(900d, metrics.MarketDataQuarantinedSeconds, 3);
        Assert.Equal(2, metrics.MarketDataReconnectKept);
        Assert.Equal(1, metrics.MarketDataReconnectReloads);
        Assert.Equal(2, metrics.MarketDataRecoveryCyclesBySymbol["ENJUSDT"]);
        Assert.Equal(1, metrics.MarketDataRecoveryFailedCyclesBySymbol["ENJUSDT"]);
        Assert.Equal(1, metrics.MarketDataRecoveryCyclesBySymbol["DOGEUSDT"]);

        var summary = metrics.GetSummary();
        Assert.Contains("max streak 3", summary);
        Assert.Contains("escalations 1", summary);
        Assert.Contains("served 900s", summary);
        Assert.Contains("reconnect kept 2/reloads 1", summary);
        Assert.Contains("no-live-tick:stale-kline=2", summary);
        Assert.Contains("ENJUSDT=2(failed 1)", summary);
        Assert.Contains("DOGEUSDT=1", summary);
    }

    /// <summary>
    /// P0.3a шаг 5: backoff с потолком не прекращает цикл — после порога серии символ изолируется
    /// терминально. Ни истечение срока, ни живой тик, ни реконнект не возвращают его сами:
    /// только явная команда оператора, и она возвращает в восстановление, а не в торговлю.
    /// Тесты добавлены, но не запускались (запрет сборок/прогонов в этом проходе).
    /// </summary>
    [Fact]
    public void MarketAnalyzer_Park_Is_Terminal_Until_Operator_Resume()
    {
        var analyzer = NewAnalyzer();
        var lastClosed = CandleSchedule.GetLastClosedOpenTime(DateTime.UtcNow, Interval);
        var now = lastClosed + Interval + TimeSpan.FromSeconds(Interval.TotalSeconds / 2);
        var history = ClosedHistory("ENJUSDT", 250, lastClosed);
        Assert.True(analyzer.TryReloadHistory("ENJUSDT", history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));

        var t = now;
        for (var i = 1; i <= 5; i++)
        {
            Assert.Equal(i, analyzer.Quarantine("ENJUSDT", "no-live-tick:silent-both", t, TimeSpan.FromSeconds(300)));
            t += TimeSpan.FromSeconds(301);
            Assert.True(analyzer.TryLiftExpiredQuarantine("ENJUSDT", t));
        }

        var (streak, quarantinedSeconds) = analyzer.Park("ENJUSDT", "no-live-tick:silent-both", t);
        Assert.Equal(5, streak);
        Assert.True(quarantinedSeconds >= 1500d);
        Assert.True(analyzer.IsParked("ENJUSDT", out var parkReason));
        Assert.Equal("no-live-tick:silent-both", parkReason);
        Assert.Contains("ENJUSDT", analyzer.GetParkedSymbols());

        Assert.False(analyzer.IsDataFresh("ENJUSDT", t, TimeSpan.FromSeconds(30), out var parkedReason));
        Assert.StartsWith("parked:", parkedReason);

        // expiry-lift, живой тик и resume-after-reconnect не выводят символ из изоляции.
        Assert.False(analyzer.TryLiftExpiredQuarantine("ENJUSDT", t + TimeSpan.FromHours(5)));
        analyzer.NoteKline("ENJUSDT", t + TimeSpan.FromSeconds(1));
        analyzer.NoteOrderBook("ENJUSDT", t + TimeSpan.FromSeconds(1));
        Assert.True(analyzer.IsParked("ENJUSDT", out _));
        Assert.False(analyzer.TryConsumeLiveConfirmation("ENJUSDT", out _));
        Assert.False(analyzer.TryResumeAfterReconnect("ENJUSDT", t + TimeSpan.FromSeconds(2), Interval, TimeSpan.FromSeconds(20)));
        Assert.False(analyzer.IsDataFresh("ENJUSDT", t + TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), out _));

        // Команда оператора: серия обнуляется, символ идёт в REST-прогрев, вход всё ещё запрещён.
        Assert.True(analyzer.TryResumeParked("ENJUSDT", t + TimeSpan.FromSeconds(10), out var previousReason, out var parkedSeconds));
        Assert.Equal("no-live-tick:silent-both", previousReason);
        Assert.True(parkedSeconds >= 10d);
        Assert.False(analyzer.IsParked("ENJUSDT", out _));
        Assert.Empty(analyzer.GetParkedSymbols());
        Assert.Equal(0, analyzer.GetQuarantineStreak("ENJUSDT"));
        Assert.True(analyzer.IsRecoveryRequired("ENJUSDT"));
        Assert.False(analyzer.IsDataFresh("ENJUSDT", t + TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), out var afterResume));
        Assert.Equal("operator-resume", afterResume);
        Assert.False(analyzer.TryResumeParked("ENJUSDT", t + TimeSpan.FromSeconds(11), out _, out _));
    }

    /// <summary>
    /// P0.3a шаг 5: изоляция ENJ/STRAX/DASH не должна стоить здоровым парам свежести —
    /// критерий P0.3a «healthy пары не теряют freshness».
    /// </summary>
    [Fact]
    public void Parked_Symbol_Does_Not_Cost_Healthy_Symbol_Freshness()
    {
        var analyzer = NewAnalyzer();
        var lastClosed = CandleSchedule.GetLastClosedOpenTime(DateTime.UtcNow, Interval);
        var now = lastClosed + Interval + TimeSpan.FromSeconds(Interval.TotalSeconds / 2);

        foreach (var symbol in new[] { "ENJUSDT", "STRAXUSDT", "DASHUSDT", "DOGEUSDT", "XRPUSDT", "BNBUSDT" })
        {
            var history = ClosedHistory(symbol, 250, lastClosed);
            Assert.True(analyzer.TryReloadHistory(symbol, history, Interval, 200, now, out _, TimeSpan.FromSeconds(20)));
            analyzer.NoteKline(symbol, now);
            analyzer.NoteOrderBook(symbol, now);
            Assert.True(analyzer.TryConsumeLiveConfirmation(symbol, out _));
        }

        foreach (var silent in new[] { "ENJUSDT", "STRAXUSDT", "DASHUSDT" })
        {
            analyzer.Quarantine(silent, "no-live-tick:silent-both", now, TimeSpan.FromSeconds(300));
            analyzer.Park(silent, "no-live-tick:silent-both", now + TimeSpan.FromSeconds(1));
        }

        var later = now + TimeSpan.FromSeconds(5);
        foreach (var healthy in new[] { "DOGEUSDT", "XRPUSDT", "BNBUSDT" })
        {
            analyzer.NoteKline(healthy, later);
            analyzer.NoteOrderBook(healthy, later);
            Assert.True(analyzer.IsDataFresh(healthy, later, TimeSpan.FromSeconds(30), out var reason), $"{healthy}: {reason}");
            Assert.False(analyzer.IsParked(healthy, out _));
        }

        Assert.Equal(new[] { "DASHUSDT", "ENJUSDT", "STRAXUSDT" }, analyzer.GetParkedSymbols());
    }

    /// <summary>
    /// P0.3a шаг 5: cooldown ограничивает частоту общего реконнекта, бюджет — количество за окно.
    /// Исчерпанный бюджет не даёт нескольким молчащим парам рвать сокет здоровых пар по кругу.
    /// </summary>
    [Fact]
    public void Reconnect_Budget_Caps_Forced_Reconnects_Per_Sliding_Window()
    {
        var start = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var budget = new MarketReconnectBudget(3, TimeSpan.FromHours(1));

        for (var i = 0; i < 3; i++)
            Assert.True(budget.TryAcquire(start + TimeSpan.FromMinutes(i * 10), out _, out _));

        Assert.False(budget.TryAcquire(start + TimeSpan.FromMinutes(30), out var used, out var retryAfter));
        Assert.Equal(3, used);
        Assert.Equal(start + TimeSpan.FromHours(1), retryAfter);
        Assert.Equal(3, budget.Used(start + TimeSpan.FromMinutes(30)));

        // Окно скользит: слот освобождается ровно через час после первого разрешения.
        Assert.True(budget.TryAcquire(start + TimeSpan.FromMinutes(61), out _, out _));
        Assert.Equal(3, budget.Used(start + TimeSpan.FromMinutes(61)));
    }

    [Fact]
    public void Reconnect_Budget_Zero_Forbids_Forced_Reconnect_Entirely()
    {
        var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var budget = new MarketReconnectBudget(0);
        Assert.False(budget.TryAcquire(now, out var used, out var retryAfter));
        Assert.Equal(0, used);
        Assert.Null(retryAfter);
        Assert.Equal(0, budget.Used(now + TimeSpan.FromHours(2)));
    }

    [Fact]
    public void Config_Validates_Park_Streak_And_Reconnect_Budget()
    {
        var config = new TradingConfig { MarketDataQuarantineParkStreak = 2 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataQuarantineParkStreak = 51 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataReconnectMaxPerHour = -1 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataReconnectMaxPerHour = 61 };
        Assert.Throws<InvalidOperationException>(() => config.Validate());

        config = new TradingConfig { MarketDataQuarantineParkStreak = 5, MarketDataReconnectMaxPerHour = 0 };
        config.Validate();
    }

    [Fact]
    public void Metrics_Record_Park_Resume_And_Reconnect_Budget_Skips()
    {
        var metrics = new MetricsCollector();
        metrics.RecordMarketDataSymbolParked("ENJUSDT");
        metrics.RecordMarketDataSymbolParked("ENJUSDT");
        metrics.RecordMarketDataSymbolParked("STRAXUSDT");
        metrics.RecordMarketDataOperatorResume();
        metrics.RecordMarketDataReconnectBudgetSkip();
        metrics.RecordMarketDataReconnectBudgetSkip();

        Assert.Equal(3, metrics.MarketDataSymbolParks);
        Assert.Equal(2, metrics.MarketDataParksBySymbol["ENJUSDT"]);
        Assert.Equal(1, metrics.MarketDataParksBySymbol["STRAXUSDT"]);
        Assert.Equal(1, metrics.MarketDataOperatorResumes);
        Assert.Equal(2, metrics.MarketDataReconnectBudgetSkips);

        var summary = metrics.GetSummary();
        Assert.Contains("symbol parks 3", summary);
        Assert.Contains("operator resumes 1", summary);
        Assert.Contains("reconnect budget skips 2", summary);
    }

    // Phase 1.3 (шаг 17): REST-проба kline-молчания и политика свежести тихих пар.
    // Тесты добавлены, но не запускались (сборки/тесты в этом шаге запрещены).

    private static MarketAnalyzer WarmLiveAnalyzer(string symbol, DateTime now)
    {
        var analyzer = NewAnalyzer();
        Assert.True(analyzer.TryReloadHistory(symbol, ClosedHistory(symbol, 250), Interval, 200, now, out _));
        analyzer.NoteKline(symbol, now);
        analyzer.NoteOrderBook(symbol, now);
        Assert.True(analyzer.IsDataFresh(symbol, now, TimeSpan.FromSeconds(30), out _));
        return analyzer;
    }

    [Fact]
    public void Quiet_Kline_Verdict_Keeps_Quiet_Pair_Fresh_While_Book_Live()
    {
        var now = DateTime.UtcNow;
        var analyzer = WarmLiveAnalyzer("ENJUSDT", now);

        // Kline молчит 31 с при живом стакане — без пробы это stale-kline (churn ENJ/STRAX/DASH).
        var later = now + TimeSpan.FromSeconds(31);
        analyzer.NoteOrderBook("ENJUSDT", later);
        Assert.False(analyzer.IsDataFresh("ENJUSDT", later, TimeSpan.FromSeconds(30), out var stale));
        Assert.Equal("stale-kline", stale);

        // REST-проба: сделок не было — quiet-grace подавляет stale-kline, пока стакан жив.
        analyzer.MarkKlineQuietVerified("ENJUSDT", later, TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(3600));
        Assert.True(analyzer.IsKlineQuietVerified("ENJUSDT", later));
        Assert.True(analyzer.IsDataFresh("ENJUSDT", later, TimeSpan.FromSeconds(30), out _));

        // Grace истёк — снова stale-kline до следующей пробы (fail-closed, не вечный quiet).
        var expired = later + TimeSpan.FromSeconds(301);
        analyzer.NoteOrderBook("ENJUSDT", expired);
        Assert.False(analyzer.IsKlineQuietVerified("ENJUSDT", expired));
        Assert.False(analyzer.IsDataFresh("ENJUSDT", expired, TimeSpan.FromSeconds(30), out var again));
        Assert.Equal("stale-kline", again);
    }

    [Fact]
    public void Quiet_Kline_Hard_Cap_Returns_Stale_Even_When_Verified()
    {
        var now = DateTime.UtcNow;
        var analyzer = WarmLiveAnalyzer("STRAXUSDT", now);

        var later = now + TimeSpan.FromSeconds(31);
        analyzer.NoteOrderBook("STRAXUSDT", later);
        // Потолок молчания 60 с: даже подтверждённо тихая пара старше потолка — снова stale.
        analyzer.MarkKlineQuietVerified("STRAXUSDT", later, TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(60));

        var beyondCap = now + TimeSpan.FromSeconds(61);
        analyzer.NoteOrderBook("STRAXUSDT", beyondCap);
        Assert.False(analyzer.IsKlineQuietVerified("STRAXUSDT", beyondCap));
        Assert.False(analyzer.IsDataFresh("STRAXUSDT", beyondCap, TimeSpan.FromSeconds(30), out var reason));
        Assert.Equal("stale-kline", reason);
    }

    [Fact]
    public void Quiet_Kline_Requires_Fresh_Book()
    {
        var now = DateTime.UtcNow;
        var analyzer = WarmLiveAnalyzer("DASHUSDT", now);

        var later = now + TimeSpan.FromSeconds(31);
        analyzer.NoteOrderBook("DASHUSDT", later);
        analyzer.MarkKlineQuietVerified("DASHUSDT", later, TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(3600));

        // Стакан тоже протух — quiet не действует: мёртвый стрим по-прежнему детектится.
        var bookStale = later + TimeSpan.FromSeconds(31);
        Assert.False(analyzer.IsDataFresh("DASHUSDT", bookStale, TimeSpan.FromSeconds(30), out var reason));
        Assert.Equal("stale-kline", reason);
    }

    [Fact]
    public void Real_Kline_Tick_Clears_Quiet_Verdict()
    {
        var now = DateTime.UtcNow;
        var analyzer = WarmLiveAnalyzer("ENJUSDT", now);

        var later = now + TimeSpan.FromSeconds(31);
        analyzer.NoteOrderBook("ENJUSDT", later);
        analyzer.MarkKlineQuietVerified("ENJUSDT", later, TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(3600));

        // Сделки пошли снова: реальный kline-тик снимает quiet, свежесть — обычный возраст тика.
        var tick = later + TimeSpan.FromSeconds(10);
        analyzer.NoteKline("ENJUSDT", tick);
        analyzer.NoteOrderBook("ENJUSDT", tick);
        Assert.False(analyzer.IsKlineQuietVerified("ENJUSDT", tick));
        Assert.True(analyzer.IsDataFresh("ENJUSDT", tick, TimeSpan.FromSeconds(30), out _));

        var afterTick = tick + TimeSpan.FromSeconds(31);
        analyzer.NoteOrderBook("ENJUSDT", afterTick);
        Assert.False(analyzer.IsDataFresh("ENJUSDT", afterTick, TimeSpan.FromSeconds(30), out var reason));
        Assert.Equal("stale-kline", reason);
    }

    [Fact]
    public void Quiet_Verdict_Completes_Live_Confirmation_And_Lifts_Quarantine()
    {
        var analyzer = NewAnalyzer();
        var now = DateTime.UtcNow;
        const string symbol = "ENJUSDT";

        // Kline-тик был до REST-прогрева; после прогрева живой только стакан.
        analyzer.NoteKline(symbol, now - TimeSpan.FromSeconds(60));
        analyzer.NoteOrderBook(symbol, now - TimeSpan.FromSeconds(60));
        Assert.True(analyzer.TryReloadHistory(symbol, ClosedHistory(symbol, 250), Interval, 200, now, out _));
        analyzer.NoteOrderBook(symbol, now + TimeSpan.FromSeconds(1));
        Assert.False(analyzer.IsDataFresh(symbol, now + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), out var awaiting));
        Assert.Equal("awaiting-live-tick:kline", awaiting);

        // Quiet-вердикт завершает live-подтверждение живым стаканом (kline без сделок не тикает).
        analyzer.MarkKlineQuietVerified(symbol, now + TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(3600));
        Assert.True(analyzer.TryConsumeLiveConfirmation(symbol, out _));
        Assert.True(analyzer.IsDataFresh(symbol, now + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), out _));

        // Карантин за молчание kline снимается тем же фактом; серия обнуляется.
        analyzer.Quarantine(symbol, "no-live-tick:stale-kline:silent-kline", now + TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(300));
        Assert.True(analyzer.IsQuarantined(symbol, now + TimeSpan.FromSeconds(2), out _));
        analyzer.NoteOrderBook(symbol, now + TimeSpan.FromSeconds(3));
        analyzer.MarkKlineQuietVerified(symbol, now + TimeSpan.FromSeconds(3),
            TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(3600));
        Assert.False(analyzer.IsQuarantined(symbol, now + TimeSpan.FromSeconds(3), out _));
        Assert.True(analyzer.TryConsumeQuarantineLift(symbol, out var liftReason, out _));
        Assert.Equal("quiet-no-trades", liftReason);
        Assert.Equal(0, analyzer.GetQuarantineStreak(symbol));
    }

    [Fact]
    public void Parked_Symbol_Is_Not_Quiet_Verified()
    {
        var now = DateTime.UtcNow;
        var analyzer = WarmLiveAnalyzer("ENJUSDT", now);
        analyzer.Park("ENJUSDT", "persistent-silence", now + TimeSpan.FromSeconds(31));

        // Изоляция терминальна: quiet-вердикт не возвращает пару — только команда оператора.
        analyzer.MarkKlineQuietVerified("ENJUSDT", now + TimeSpan.FromSeconds(31),
            TimeSpan.FromSeconds(300), TimeSpan.FromSeconds(3600));
        Assert.False(analyzer.IsDataFresh("ENJUSDT", now + TimeSpan.FromSeconds(31), TimeSpan.FromSeconds(30), out var reason));
        Assert.StartsWith("parked:", reason);
    }

    [Fact]
    public void Kline_Quiet_Config_Validation()
    {
        var config = new TradingConfig();
        config.Validate(); // дефолты: cooldown 120 < grace 300 < cap 3600

        Assert.Throws<InvalidOperationException>(() => new TradingConfig { KlineQuietProbeCooldownSeconds = 9 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new TradingConfig { KlineQuietGraceSeconds = 29 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new TradingConfig { KlineQuietMaxSilenceSeconds = 59 }.Validate());
        // Grace должен быть больше cooldown, потолок — больше grace: иначе тихая пара попадает в recovery между пробами.
        Assert.Throws<InvalidOperationException>(() => new TradingConfig { KlineQuietGraceSeconds = 120 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new TradingConfig { KlineQuietMaxSilenceSeconds = 300 }.Validate());

        var custom = new TradingConfig
        {
            KlineQuietProbeCooldownSeconds = 60,
            KlineQuietGraceSeconds = 120,
            KlineQuietMaxSilenceSeconds = 600
        };
        custom.Validate();
    }

    [Fact]
    public void Metrics_Record_Kline_Probe_Verdicts()
    {
        var metrics = new MetricsCollector();
        metrics.RecordKlineProbe("quiet-no-trades");
        metrics.RecordKlineProbe("quiet-no-trades");
        metrics.RecordKlineProbe("stream-dead");
        metrics.RecordKlineProbe("probe-failed");

        Assert.Equal(2, metrics.KlineProbeQuiet);
        Assert.Equal(1, metrics.KlineProbeStreamDead);
        Assert.Equal(1, metrics.KlineProbeFailed);
        Assert.Contains("kline probes quiet 2/dead 1/failed 1", metrics.GetSummary());
    }
}
