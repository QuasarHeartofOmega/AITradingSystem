using AITradingSystem.Core.Models.Enums;

namespace AITradingSystem.Core.Models.Trading;

/// <summary>Phase 1.7: источник lifecycle позиции.</summary>
public enum PositionSource
{
    Bot,
    External,
    /// <summary>Символ совпал с позицией бота; объёмы объединены в один lifecycle с раздельным учётом долей.</summary>
    Mixed
}

/// <summary>
/// Phase 1.7: кандидат на подхват ручного/external остатка по символу реестра.
/// Не является позицией бота, пока оператор не подтвердил (или режим Auto).
/// </summary>
public sealed class ExternalPositionCandidate
{
    public string Symbol { get; init; } = string.Empty;
    public string BaseAsset { get; init; } = string.Empty;
    public decimal ExchangeTotalQuantity { get; init; }
    public decimal ExchangeFreeQuantity { get; init; }
    public decimal ExchangeLockedQuantity { get; init; }
    public decimal BotQuantity { get; init; }
    /// <summary>Объём, не принадлежащий боту и ещё не отпущенный оператору (Release).</summary>
    public decimal ExternalQuantity { get; init; }
    public decimal MarkPrice { get; init; }
    public decimal ExternalNotionalQuote => ExternalQuantity * MarkPrice;
    public decimal ProposedEntryPrice { get; init; }
    public decimal ProposedStopLoss { get; init; }
    public decimal ProposedTakeProfit { get; init; }
    /// <summary>mytrades-vwap | mark-price-estimate | manual.</summary>
    public string EntryBasis { get; init; } = "mark-price-estimate";
    public bool EntryIsEstimated => EntryBasis == "mark-price-estimate";
    public string EntryEvidence { get; init; } = string.Empty;
    /// <summary>Blocker 8: реальные биржевые покупки (не бота), восстановленные chunked-окнами myTrades.
    /// Это evidence входа external-доли: без неё outcome не может быть validated net.</summary>
    public IReadOnlyList<ExternalEntryFill> EntryFills { get; init; } = Array.Empty<ExternalEntryFill>();
    /// <summary>Blocker 8: история прочитана до конца (все окна запрошены, ни одно не потеряно).</summary>
    public bool EntryHistoryComplete { get; init; }
    /// <summary>Blocker 8: сумма восстановленных покупок покрывает наблюдаемый external-объём.</summary>
    public decimal EntryCoveredQuantity { get; init; }
    public DateTime? FirstExternalTradeUtc { get; init; }
    public bool HasExternalOpenOrders { get; init; }
    public bool IsReleased { get; init; }
    public bool IsEligible { get; init; }
    public string Status { get; init; } = string.Empty;
    public DateTime DetectedAtUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>Phase 1.7: durable-журнал операторских решений по external-остаткам.</summary>
public sealed class ExternalPositionLedgerState
{
    public Dictionary<string, ExternalReleaseRecord> Released { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Phase 1.7: биржевые orderId входов бота по символу (переживают закрытие позиции).
    /// Реконструкция external entry исключает их из myTrades, иначе VWAP ручного остатка
    /// загрязнялся бы собственными сделками бота за lookback-окно.</summary>
    public Dictionary<string, HashSet<long>> BotOrderIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Blocker 8: терминальные закрытия external/Mixed lifecycle. Переживают рестарт:
    /// stale balance не должен превращать только что проданный объём в нового кандидата.</summary>
    public Dictionary<string, ExternalTerminalCloseRecord> TerminalCloses { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Blocker 8: один биржевой факт входа manual/external объёма (myTrades).
/// Комиссия хранится как есть — конверсия в quote делается в E1 по цене этого же филла.
/// </summary>
public sealed record ExternalEntryFill
{
    public long OrderId { get; init; }
    public long TradeId { get; init; }
    public decimal Price { get; init; }
    public decimal Quantity { get; init; }
    public decimal Fee { get; init; }
    public string FeeAsset { get; init; } = string.Empty;
    public DateTime TimeUtc { get; init; }
    public bool IsMaker { get; init; }
}

/// <summary>
/// Blocker 8: терминальное закрытие external-доли. Пока биржевая история не покажет новую
/// постороннюю покупку ПОСЛЕ этого момента, тот же объём не может стать кандидатом снова.
/// </summary>
public sealed class ExternalTerminalCloseRecord
{
    public string Symbol { get; set; } = string.Empty;
    public string LifecycleId { get; set; } = string.Empty;
    /// <summary>Объём, проданный при терминальном закрытии (lifetime exit этого lifecycle).</summary>
    public decimal ClosedQuantity { get; set; }
    /// <summary>Биржевой total базового актива на момент закрытия (ожидаемый остаток после него).</summary>
    public decimal ExchangeTotalAtClose { get; set; }
    public long ExitOrderId { get; set; }
    public DateTime ClosedAtUtc { get; set; } = DateTime.UtcNow;
    public string Reason { get; set; } = string.Empty;
    /// <summary>Последняя проверка биржевой истории на новую покупку после закрытия.</summary>
    public DateTime? LastVerifiedAtUtc { get; set; }
}

/// <summary>
/// Blocker 8: политика повторного детекта после terminal close. Баланс биржи отстаёт от
/// исполненного MARKET-ордера, поэтому «тот же объём снова виден» — это stale snapshot,
/// а не новая ручная покупка. Кандидат допускается только при подтверждённой истории:
/// не-бот покупка ПОСЛЕ закрытия, покрывающая наблюдаемый объём.
/// </summary>
public static class ExternalReadoptionPolicy
{
    public enum Verdict
    {
        /// <summary>Терминального закрытия по символу нет — обычная детекция.</summary>
        NoTerminalClose,
        /// <summary>Объём не превышает проданный при закрытии и новая покупка не подтверждена.</summary>
        BlockStaleBalance,
        /// <summary>Биржевая история подтвердила новую постороннюю покупку после закрытия.</summary>
        AllowConfirmedNewBuy,
        /// <summary>Наблюдаемый объём больше проданного: превышение — новая покупка, требуется сверка.</summary>
        AllowExcessQuantity
    }

    /// <summary>
    /// externalQty — наблюдаемый неучтённый остаток; closedQty — проданный при terminal close;
    /// confirmedNewBuyQty — сумма не-бот покупок строго после ClosedAtUtc; step — шаг лота.
    /// </summary>
    public static Verdict Evaluate(decimal externalQty, decimal closedQty, decimal confirmedNewBuyQty, decimal step)
    {
        if (closedQty <= 0m) return Verdict.NoTerminalClose;
        var tolerance = Math.Max(step, 0m);
        if (confirmedNewBuyQty > 0m && confirmedNewBuyQty + tolerance >= externalQty)
            return Verdict.AllowConfirmedNewBuy;
        if (externalQty > closedQty + tolerance)
            return Verdict.AllowExcessQuantity;
        return Verdict.BlockStaleBalance;
    }
}


public sealed class ExternalReleaseRecord
{
    public string Symbol { get; set; } = string.Empty;
    /// <summary>Объём, который оператор забрал себе на момент Release; новые покупки выше него снова кандидаты.</summary>
    public decimal ReleasedQuantity { get; set; }
    public DateTime ReleasedAtUtc { get; set; } = DateTime.UtcNow;
    public string Reason { get; set; } = string.Empty;
}

/// <summary>
/// Blocker 8: какие биржевые покупки относятся к подхваченному объёму.
/// Берём самые свежие филлы, пока они помещаются в наблюдаемый объём: чужая старая покупка,
/// уже проданная до подхвата, не должна раздувать entry lifecycle и делать outcome незакрытым.
/// Если объём не набирается точно — покрытие неполное, и outcome обязан остаться unresolved.
/// </summary>
public static class ExternalEntryAllocation
{
    public const decimal QuantityTolerance = 0.00000001m;

    public static (IReadOnlyList<ExternalEntryFill> Fills, decimal Covered, bool Complete) SelectForQuantity(
        IReadOnlyList<ExternalEntryFill> fills, decimal quantity)
    {
        if (quantity <= 0m || fills.Count == 0)
            return (Array.Empty<ExternalEntryFill>(), 0m, false);

        var selected = new List<ExternalEntryFill>();
        var covered = 0m;
        foreach (var fill in fills.OrderByDescending(f => f.TimeUtc).ThenByDescending(f => f.TradeId))
        {
            if (fill.Quantity <= 0m || fill.Price <= 0m) continue;
            if (covered + fill.Quantity > quantity + QuantityTolerance) break;
            selected.Add(fill);
            covered += fill.Quantity;
            if (Math.Abs(covered - quantity) <= QuantityTolerance) break;
        }
        selected.Reverse(); // хронологический порядок для журнала
        return (selected, covered, Math.Abs(covered - quantity) <= QuantityTolerance);
    }
}
