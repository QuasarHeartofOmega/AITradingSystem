using System.Globalization;

namespace AITradingSystem.Data.Binance;

/// <summary>
/// Blocker 8: планировщик окон myTrades. Binance отклоняет запрос, у которого расстояние
/// между startTime и endTime больше 24 ч (`-1127`). Прежде lookback 72 ч уходил одним
/// запросом, получал -1127 и молча превращался в mark-price-estimate.
///
/// Окна строятся от свежих к старым с запасом под границу (23 ч по умолчанию), чтобы
/// округление/дрейф часов не вытолкнули запрос за лимит.
/// </summary>
public static class MyTradesWindowPlanner
{
    /// <summary>Жёсткий лимит биржи на окно myTrades.</summary>
    public const int ExchangeMaxWindowHours = 24;

    public static IReadOnlyList<(DateTime StartUtc, DateTime EndUtc)> Plan(
        DateTime startUtc, DateTime endUtc, int windowHours)
    {
        if (endUtc <= startUtc) return Array.Empty<(DateTime, DateTime)>();
        var hours = Math.Clamp(windowHours, 1, ExchangeMaxWindowHours);
        var span = TimeSpan.FromHours(hours);
        var windows = new List<(DateTime, DateTime)>();
        var cursor = endUtc;
        while (cursor > startUtc)
        {
            var from = cursor - span;
            if (from < startUtc) from = startUtc;
            windows.Add((DateTime.SpecifyKind(from, DateTimeKind.Utc), DateTime.SpecifyKind(cursor, DateTimeKind.Utc)));
            cursor = from;
        }
        return windows;
    }
}

/// <summary>Результат чтения истории: сами трейды + честная оценка полноты покрытия.</summary>
public sealed record MyTradesHistoryResult
{
    public IReadOnlyList<BinanceMyTrade> Trades { get; init; } = Array.Empty<BinanceMyTrade>();
    public int WindowsRequested { get; init; }
    public int WindowsFailed { get; init; }
    /// <summary>Запрошено больше окон, чем разрешено бюджетом: история дочитана не полностью.</summary>
    public bool BudgetExhausted { get; init; }
    /// <summary>Окно упёрлось в минимальный размер и всё ещё насыщено limit — часть трейдов недоступна.</summary>
    public bool Saturated { get; init; }
    public string Evidence { get; init; } = string.Empty;

    /// <summary>Историю можно считать прочитанной до конца: нет потерянных окон и насыщения.</summary>
    public bool IsComplete => WindowsFailed == 0 && !BudgetExhausted && !Saturated;
}

/// <summary>
/// Blocker 8: чтение myTrades за произвольный lookback окнами ≤24 ч с адаптивным
/// дроблением насыщенного окна и дедупликацией по trade id.
///
/// Правила:
///  - окно больше 24 ч не отправляется никогда;
///  - ответ размера limit означает «в окне может быть ещё» → окно делится пополам
///    (минимум — 1 минута), пока история не будет дочитана;
///  - `-1127` не является поводом сдаться: окно дробится и запрос повторяется;
///  - трейды дедуплицируются по id и сортируются по (time, id) — перекрытие окон безопасно;
///  - полнота сообщается вызывающему: fallback на mark-price допустим только после
///    исчерпания истории, а не после первой ошибки.
/// </summary>
public sealed class MyTradesHistoryReader
{
    private const int PageLimit = 1000;
    private static readonly TimeSpan MinWindow = TimeSpan.FromMinutes(1);

    private readonly IBinanceRestClient _rest;

    public MyTradesHistoryReader(IBinanceRestClient rest) => _rest = rest;

    public async Task<MyTradesHistoryResult> ReadAsync(
        string symbol, DateTime startUtc, DateTime endUtc, int windowHours,
        int maxRequests = 48, CancellationToken ct = default)
    {
        var windows = MyTradesWindowPlanner.Plan(startUtc, endUtc, windowHours);
        var byId = new Dictionary<long, BinanceMyTrade>();
        var requested = 0;
        var failed = 0;
        var saturated = false;
        var budgetExhausted = false;
        var budget = Math.Max(1, maxRequests);

        // Стек вместо рекурсии: порядок обхода не важен, дедуп по id делает перекрытия безопасными.
        var pending = new Stack<(DateTime Start, DateTime End)>();
        foreach (var w in windows.Reverse())
            pending.Push((w.StartUtc, w.EndUtc));

        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (from, to) = pending.Pop();
            if (requested >= budget)
            {
                budgetExhausted = true;
                break;
            }

            requested++;
            List<BinanceMyTrade> page;
            try
            {
                page = await _rest.GetMyTradesAsync(symbol,
                    startTime: new DateTimeOffset(from).ToUnixTimeMilliseconds(),
                    endTime: new DateTimeOffset(to).ToUnixTimeMilliseconds(),
                    limit: PageLimit, ct: ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (BinanceApiException ex) when (ex.ApiCode == -1127 && to - from > MinWindow)
            {
                // Окно всё ещё слишком широкое для биржи — делим, а не сдаёмся.
                foreach (var half in Split(from, to)) pending.Push(half);
                continue;
            }
            catch (Exception)
            {
                failed++;
                continue;
            }

            foreach (var t in page)
                if (t.Id > 0) byId[t.Id] = t;

            if (page.Count < PageLimit) continue;
            if (to - from <= MinWindow)
            {
                saturated = true;
                continue;
            }
            foreach (var half in Split(from, to)) pending.Push(half);
        }

        var ordered = byId.Values.OrderBy(t => t.Time).ThenBy(t => t.Id).ToList();
        var evidence = string.Create(CultureInfo.InvariantCulture,
            $"myTrades-chunked[{startUtc:O}..{endUtc:O}] windows={requested} failed={failed} trades={ordered.Count} " +
            $"saturated={saturated} budget_exhausted={budgetExhausted}");

        return new MyTradesHistoryResult
        {
            Trades = ordered,
            WindowsRequested = requested,
            WindowsFailed = failed,
            BudgetExhausted = budgetExhausted,
            Saturated = saturated,
            Evidence = evidence
        };
    }

    private static IEnumerable<(DateTime Start, DateTime End)> Split(DateTime from, DateTime to)
    {
        var mid = from + TimeSpan.FromTicks((to - from).Ticks / 2);
        if (mid <= from || mid >= to) yield break;
        yield return (from, mid);
        yield return (mid, to);
    }
}
