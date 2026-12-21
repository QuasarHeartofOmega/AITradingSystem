using System;
using System.Globalization;

namespace AITradingSystem.Core.Models.Trading;

/// <summary>
/// Phase 8.3: гэп через stop-limit. Наблюдение 27.11 (DASH): stop-limit срабатывает по stop-цене,
/// но limit-исполнение остаётся в стакане и не срабатывает на сильном гэпе — позиция остаётся
/// без стопа, пока трейлинг не поднимет новый. Это не «защита работает», это «защита не работает,
/// но выглядит как будто».
///
/// Правило: stop-limit допустим только когда лимитная цена достаточно далеко от стоп-цены
/// (≥ max(tick·k_tick, atr·k_atr, фиксированный буфер)). Если цена актива уже за пределами
/// буфера в сторону стопа — защита считается «на гэпе», позиция должна быть закрыта
/// аварийно (market) или в quarantine (без повторных входов).
/// </summary>
public static class StopGapPolicy
{
    public const decimal DefaultTickBufferMultiplier = 5m;
    public const decimal DefaultAtrBufferMultiplier = 0.5m;
    public const decimal DefaultFixedBufferPercent = 0.003m; // 0.3 %

    public readonly record struct Decision(
        bool IsGapped,
        decimal StopPrice,
        decimal LimitPrice,
        decimal MarketPrice,
        decimal RequiredBuffer,
        decimal ActualBuffer,
        decimal AtrAbsolute,
        decimal TickSize,
        string Reason)
    {
        /// <summary>Чистая строка для журнала/алертов без форматирования в бизнес-логике.</summary>
        public string Describe() => string.Format(CultureInfo.InvariantCulture,
            "stop={0} limit={1} market={2} required_buffer={3} actual_buffer={4} atr={5} tick={6} gapped={7} ({8})",
            StopPrice, LimitPrice, MarketPrice, RequiredBuffer, ActualBuffer, AtrAbsolute, TickSize, IsGapped, Reason);
    }

    /// <summary>
    /// side: BUY означает long-позицию, стоп = SELL; SELL означает short-позицию, стоп = BUY.
    /// tick/atr: параметры фильтра символа и текущая ATR (может быть 0 на прогреве —
    /// тогда используется только фиксированный буфер).
    /// </summary>
    public static Decision Evaluate(
        decimal stopPrice,
        decimal limitPrice,
        decimal marketPrice,
        OrderSide side,
        decimal tickSize,
        decimal atrAbsolute,
        decimal tickBufferMultiplier = DefaultTickBufferMultiplier,
        decimal atrBufferMultiplier = DefaultAtrBufferMultiplier,
        decimal fixedBufferPercent = DefaultFixedBufferPercent)
    {
        if (stopPrice <= 0m || limitPrice <= 0m || marketPrice <= 0m)
            return new Decision(false, stopPrice, limitPrice, marketPrice, 0m, 0m, atrAbsolute, tickSize, "invalid-arguments");

        // Требуемый буфер: max(tick·k, atr·k, %·market). На малых тикерах доминирует ATR,
        // на BTC/ETH с маленьким тиком — процент.
        var tickBuffer = Math.Max(0m, tickSize) * tickBufferMultiplier;
        var atrBuffer = Math.Max(0m, atrAbsolute) * atrBufferMultiplier;
        var fixedBuffer = Math.Max(0m, fixedBufferPercent) * marketPrice;
        var required = Math.Max(tickBuffer, Math.Max(atrBuffer, fixedBuffer));

        var actual = side == OrderSide.Buy
            ? stopPrice - limitPrice   // long: стоп ниже рынка, лимит ещё ниже
            : limitPrice - stopPrice;  // short: стоп выше рынка, лимит ещё выше

        // Гэп: цена актива уже за пределами требуемого буфера в сторону стопа,
        // либо лимитная цена «смотрит» не в ту сторону (меньше требуемого буфера).
        var wrongSide = side == OrderSide.Buy
            ? marketPrice < limitPrice
            : marketPrice > limitPrice;
        var insufficientBuffer = actual < required;

        string reason;
        if (wrongSide)
            reason = $"market already past limit (side={side})";
        else if (insufficientBuffer)
            reason = $"buffer {actual} < required {required}";
        else
            reason = "ok";

        return new Decision(wrongSide || insufficientBuffer,
            stopPrice, limitPrice, marketPrice, required, actual, atrAbsolute, tickSize, reason);
    }

    /// <summary>
    /// Минимальное расстояние от текущей цены до допустимого stop-limit: используется при
    /// установке защиты, чтобы новый стоп не оказался сразу на гэпе.
    /// </summary>
    public static decimal MinDistanceFromMarket(
        decimal marketPrice, decimal atrAbsolute, decimal tickSize,
        decimal atrBufferMultiplier = DefaultAtrBufferMultiplier,
        decimal tickBufferMultiplier = DefaultTickBufferMultiplier,
        decimal fixedBufferPercent = DefaultFixedBufferPercent) =>
        Math.Max(Math.Max(Math.Max(0m, atrAbsolute) * atrBufferMultiplier,
                          Math.Max(0m, tickSize) * tickBufferMultiplier),
                 Math.Max(0m, fixedBufferPercent) * marketPrice);
}
