using System;

namespace AITradingSystem.Core.Models.Trading;

public enum MakerSubmission { Ok, NoBook, WideSpread, CrossesSpread, DriftTooWide }
public enum MakerResting { Keep, Reprice, Cancel }

/// <summary>
/// Phase 8.1: жизненный цикл post-only входа. Наблюдения: DOGE LIMIT_MAKER отклонён -2010
/// «Order would immediately match and take»; DASH maker простоял 60 с и был отменён по таймауту;
/// BTTC со спредом 3.28 % проходил дальше. Политика чистая и тестируемая:
/// цена по стакану, коридор спреда/дрейфа, -2010 как штатный исход, модель очереди для paper.
/// </summary>
public static class PostOnlyPolicy
{
    /// <summary>Спред в базисных пунктах от mid.</summary>
    public static double SpreadBps(decimal bestBid, decimal bestAsk)
    {
        if (bestBid <= 0m || bestAsk <= 0m || bestAsk < bestBid) return double.MaxValue;
        var mid = (bestBid + bestAsk) / 2m;
        return mid <= 0m ? double.MaxValue : (double)((bestAsk - bestBid) / mid * 10000m);
    }

    /// <summary>Уход цены от mid в базисных пунктах (по модулю).</summary>
    public static double DriftBps(decimal price, decimal bestBid, decimal bestAsk)
    {
        if (bestBid <= 0m || bestAsk <= 0m) return double.MaxValue;
        var mid = (bestBid + bestAsk) / 2m;
        return mid <= 0m ? double.MaxValue : (double)Math.Abs((price - mid) / mid * 10000m);
    }

    /// <summary>
    /// Цена maker строго внутри спреда: BUY не выше bestAsk − tick, SELL не ниже bestBid + tick.
    /// Пересечение лечится reprice, а не exception-отказом. null = стакана нет.
    /// </summary>
    public static decimal? ResolveMakerPrice(bool isBuy, decimal reference, decimal? bestBid, decimal? bestAsk, decimal tickSize)
    {
        if (bestBid is not { } bid || bestAsk is not { } ask || bid <= 0m || ask <= 0m) return null;
        var tick = tickSize > 0m ? tickSize : 0m;
        var price = isBuy ? Math.Min(reference, ask - tick) : Math.Max(reference, bid + tick);
        if (tick > 0m)
        {
            // Округление в сторону «безопаснее для maker»: BUY вниз, SELL вверх.
            price = isBuy ? Math.Floor(price / tick) * tick : Math.Ceiling(price / tick) * tick;
        }
        return price > 0m ? price : null;
    }

    /// <summary>Проверка перед постановкой: спред, пересечение, дрейф.</summary>
    public static MakerSubmission EvaluateSubmission(bool isBuy, decimal price, decimal? bestBid, decimal? bestAsk,
        double maxSpreadBps, double maxDriftBps)
    {
        if (bestBid is not { } bid || bestAsk is not { } ask || bid <= 0m || ask <= 0m) return MakerSubmission.NoBook;
        if (SpreadBps(bid, ask) > Math.Max(1d, maxSpreadBps)) return MakerSubmission.WideSpread;
        if (isBuy ? price >= ask : price <= bid) return MakerSubmission.CrossesSpread;
        if (DriftBps(price, bid, ask) > Math.Max(1d, maxDriftBps)) return MakerSubmission.DriftTooWide;
        return MakerSubmission.Ok;
    }

    /// <summary>
    /// Судьба resting-ордера: отмена при уходе цены/спреда за коридор, а не только по таймауту.
    /// Reprice — когда цена ещё в коридоре, но перестала быть maker-safe.
    /// </summary>
    public static MakerResting EvaluateResting(bool isBuy, decimal price, decimal? bestBid, decimal? bestAsk,
        double maxSpreadBps, double maxDriftBps)
    {
        if (bestBid is not { } bid || bestAsk is not { } ask || bid <= 0m || ask <= 0m) return MakerResting.Keep;
        if (SpreadBps(bid, ask) > Math.Max(1d, maxSpreadBps)) return MakerResting.Cancel;
        if (DriftBps(price, bid, ask) > Math.Max(1d, maxDriftBps)) return MakerResting.Cancel;
        if (isBuy ? price >= ask : price <= bid) return MakerResting.Reprice;
        return MakerResting.Keep;
    }

    /// <summary>
    /// Paper-модель очереди: maker не исполняется мгновенно. Доля исполнения падает с расстоянием
    /// от touch и растёт со временем ожидания; при пересечении цены рынком — полный fill.
    /// Детерминированно (без Random), чтобы статистика paper была воспроизводимой.
    /// </summary>
    public static decimal PaperFillFraction(bool isBuy, decimal price, decimal bestBid, decimal bestAsk,
        decimal tickSize, double elapsedSeconds, double timeoutSeconds)
    {
        if (bestBid <= 0m || bestAsk <= 0m || timeoutSeconds <= 0) return 0m;
        // Рынок прошёл сквозь нашу цену — maker исполнен полностью.
        if (isBuy ? bestAsk <= price : bestBid >= price) return 1m;

        var tick = tickSize > 0m ? tickSize : (bestAsk - bestBid);
        if (tick <= 0m) return 0m;
        var distanceTicks = (double)((isBuy ? bestAsk - price : price - bestBid) / tick);
        if (distanceTicks < 0) distanceTicks = 0;

        var progress = Math.Clamp(elapsedSeconds / timeoutSeconds, 0d, 1d);
        // Чем дальше от touch, тем ниже вероятность дойти до нас за окно ожидания.
        var reach = Math.Exp(-distanceTicks / 3d);
        var fraction = (decimal)Math.Clamp(progress * reach, 0d, 1d);
        return Math.Round(fraction, 8);
    }
}
