using AITradingSystem.Common.Configuration;
using AITradingSystem.Common.Logging;
using AITradingSystem.Core.Models.News;
using Microsoft.Extensions.Logging;

namespace AITradingSystem.Data.News;

/// <summary>
/// Агрегатор новостей с фильтрацией по релевантности (FR-2.2, FR-2.3).
/// Провайдеры: cryptocurrency.cv (без ключа) + CryptoPanic (по ключу).
/// Кэш не очищается, если все провайдеры упали — иначе модель останется без контекста.
/// </summary>
public sealed class NewsAggregator
{
    private readonly NewsConfig _config;
    private readonly List<INewsProvider> _providers;
    private readonly ILogger<NewsAggregator> _logger;
    private readonly Dictionary<string, List<NewsItem>> _cachedNews = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _updateLock = new(1, 1);
    private DateTime _lastUpdate = DateTime.MinValue;

    // Warmup-fix (news-liveness): счётчики опросов для heartbeat живости пайплайна.
    private long _polls;
    private long _failures;
    private int _lastProvidersOk;
    private int _lastProvidersFailed;
    private int _lastFetched;
    private int _lastRelevant;
    private CancellationTokenSource? _livenessCts;
    private Task? _livenessLoop;

    public NewsAggregator(
        NewsConfig config,
        IEnumerable<INewsProvider> providers,
        ILogger<NewsAggregator> logger)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _providers = providers?.ToList() ?? throw new ArgumentNullException(nameof(providers));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _logger.LogInformation("Новостные провайдеры: {Providers}",
            string.Join(", ", _providers.Select(p => $"{p.Name}({(p.IsAvailable ? "on" : "off")})")));
    }

    /// <summary>Последнее успешное обновление кэша (UTC).</summary>
    public DateTime LastUpdateUtc
    {
        get { lock (_cachedNews) return _lastUpdate; }
    }

    /// <summary>Получить новости для конкретной торговой пары.</summary>
    public async Task<List<NewsItem>> GetNewsForSymbolAsync(string symbol, CancellationToken ct = default)
    {
        await UpdateNewsIfNeededAsync(ct);

        lock (_cachedNews)
        {
            var result = new List<NewsItem>();

            // Провайдеры тегируют новости базовыми активами (BTC, ETH), а не парами (BTCUSDT).
            if (_cachedNews.TryGetValue(symbol, out var byPair))
                result.AddRange(byPair);

            var baseAsset = ExtractBaseAsset(symbol);
            if (baseAsset.Length > 0 &&
                !baseAsset.Equals(symbol, StringComparison.OrdinalIgnoreCase) &&
                _cachedNews.TryGetValue(baseAsset, out var byAsset))
                result.AddRange(byAsset);

            // Если по активу новостей нет — общий фон только при явном разрешении
            // (News:AllowGeneralNewsFallback). Иначе модель получает чужие заголовки.
            if (result.Count == 0 && _config.AllowGeneralNewsFallback &&
                _cachedNews.TryGetValue("GENERAL", out var general))
                result.AddRange(general.Take(_config.MaxNewsPerSymbol));

            return result
                .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderByDescending(n => n.PublishedAt)
                .Take(_config.MaxNewsPerSymbol)
                .ToList();
        }
    }

    /// <summary>Базовый актив из торговой пары (BTCUSDT → BTC).</summary>
    public static string ExtractBaseAsset(string symbol)
    {
        string[] quotes = { "USDT", "USDC", "FDUSD", "TUSD", "BUSD", "DAI", "EUR", "TRY", "BTC", "ETH", "BNB", "USD" };
        foreach (var quote in quotes)
        {
            if (symbol.EndsWith(quote, StringComparison.OrdinalIgnoreCase) && symbol.Length > quote.Length)
                return symbol[..^quote.Length];
        }
        return symbol;
    }

    /// <summary>Обновить новости (с учётом интервала и защиты от параллельных запросов).</summary>
    public async Task UpdateNewsIfNeededAsync(CancellationToken ct = default)
    {
        if (!_config.Enabled)
            return;

        lock (_cachedNews)
        {
            if (DateTime.UtcNow - _lastUpdate < TimeSpan.FromMinutes(_config.UpdateIntervalMinutes))
                return;
        }

        if (!await _updateLock.WaitAsync(0, ct))
            return; // обновление уже идёт в другом потоке

        try
        {
            lock (_cachedNews)
            {
                if (DateTime.UtcNow - _lastUpdate < TimeSpan.FromMinutes(_config.UpdateIntervalMinutes))
                    return;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var allNews = new List<NewsItem>();
            var succeeded = 0;
            var failed = 0;

            foreach (var provider in _providers)
            {
                if (!provider.IsAvailable)
                {
                    NewsLog.Skipped(provider.Name, "недоступен");
                    continue;
                }

                try
                {
                    var news = await provider.GetLatestNewsAsync(ct);
                    allNews.AddRange(news);
                    succeeded++;
                    _logger.LogInformation("Получено {Count} новостей от {Provider}", news.Count, provider.Name);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    NewsLog.Failure(provider.Name, ex, "обновление ленты");
                    _logger.LogError(ex, "Ошибка получения новостей от {Provider}", provider.Name);
                }
            }

            Interlocked.Increment(ref _polls);
            _lastProvidersOk = succeeded;
            _lastProvidersFailed = failed;
            _lastFetched = allNews.Count;

            if (succeeded == 0)
            {
                Interlocked.Increment(ref _failures);
                _lastRelevant = 0;
                _logger.LogWarning("Все новостные провайдеры недоступны — сохраняем предыдущий кэш");
                lock (_cachedNews) _lastUpdate = DateTime.UtcNow; // не спамим запросами каждый цикл
                // Warmup-fix: даже полностью неудачный опрос виден в канале news.
                NewsLog.PollSummary(succeeded, failed, allNews.Count, 0, 0, sw.Elapsed.TotalMilliseconds);
                return;
            }

            var grouped = FilterAndGroupBySymbol(allNews);
            var relevant = grouped.Where(kv => kv.Key != "GENERAL").Sum(kv => kv.Value.Count);
            _lastRelevant = relevant;

            lock (_cachedNews)
            {
                _cachedNews.Clear();
                foreach (var kvp in grouped)
                    _cachedNews[kvp.Key] = kvp.Value;
                _lastUpdate = DateTime.UtcNow;
            }

            _logger.LogInformation(
                "Новости обновлены: {Total} статей, символов с новостями {Count}", allNews.Count, grouped.Count);
            // Warmup-fix: итог опроса (в т.ч. «0 релевантных») — канал news больше не молчит сутки.
            NewsLog.PollSummary(succeeded, failed, allNews.Count, relevant, grouped.Count, sw.Elapsed.TotalMilliseconds);
        }
        finally
        {
            _updateLock.Release();
        }
    }

    /// <summary>
    /// Warmup-fix (news-liveness): фоновый heartbeat живости news-пайплайна. Периодически опрашивает
    /// провайдеров (независимо от того, запрашивает ли кто-то новости по символу) и пишет NEWS-LIVENESS,
    /// чтобы «новостей нет» отличалось от «пайплайн не работает». Стартует на старте хоста, не кнопки торговли.
    /// </summary>
    public void StartLiveness()
    {
        if (!_config.Enabled || _config.LivenessHeartbeatSeconds <= 0 || _livenessCts != null)
            return;
        _livenessCts = new CancellationTokenSource();
        var token = _livenessCts.Token;
        _livenessLoop = Task.Run(() => LivenessLoopAsync(token), token);
    }

    private async Task LivenessLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(30, _config.LivenessHeartbeatSeconds));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, ct);
                // Опрос по расписанию обновления (UpdateNewsIfNeeded сам соблюдает интервал).
                await UpdateNewsIfNeededAsync(ct);
                EmitLiveness();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "NEWS-LIVENESS: сбойheartbeat опроса новостей");
            }
        }
    }

    private void EmitLiveness()
    {
        int cachedSymbols, cachedItems, providersAvailable;
        double ageSeconds;
        lock (_cachedNews)
        {
            cachedSymbols = _cachedNews.Count;
            cachedItems = _cachedNews.Values.Sum(v => v.Count);
            ageSeconds = _lastUpdate == DateTime.MinValue ? -1 : (DateTime.UtcNow - _lastUpdate).TotalSeconds;
        }
        providersAvailable = _providers.Count(p => p.IsAvailable);
        var polls = Interlocked.Read(ref _polls);
        var failures = Interlocked.Read(ref _failures);
        // Пайплайн жив, если есть доступный провайдер и опросы не падают подряд; кэш может быть пуст (новостей нет).
        var alive = _config.Enabled && providersAvailable > 0 && (polls == 0 || failures < polls || _lastProvidersOk > 0);
        var detail = alive
            ? $"последний опрос: ok={_lastProvidersOk} failed={_lastProvidersFailed} fetched={_lastFetched} relevant={_lastRelevant}"
            : "пайплайн не подтверждён: нет доступных провайдеров или все опросы падают";
        NewsLog.Liveness(_config.Enabled, alive, providersAvailable, cachedSymbols, cachedItems, ageSeconds, polls, failures, detail);
    }

    /// <summary>Остановить heartbeat живости (при остановке хоста).</summary>
    public void StopLiveness()
    {
        try
        {
            _livenessCts?.Cancel();
            _livenessLoop?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "NEWS-LIVENESS: остановка завершилась с исключением");
        }
        finally
        {
            _livenessCts?.Dispose();
            _livenessCts = null;
            _livenessLoop = null;
        }
    }

    private Dictionary<string, List<NewsItem>> FilterAndGroupBySymbol(List<NewsItem> allNews)
    {
        var result = new Dictionary<string, List<NewsItem>>(StringComparer.OrdinalIgnoreCase);
        var maxAge = TimeSpan.FromHours(_config.MaxNewsAgeHours);
        var unique = allNews
            .Where(n => n.IsRelevant && DateTime.UtcNow - n.PublishedAt <= maxAge)
            .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        foreach (var news in unique)
        {
            foreach (var symbol in news.RelatedSymbols.Where(s => !string.IsNullOrWhiteSpace(s)))
            {
                var key = symbol.ToUpperInvariant();
                if (!result.TryGetValue(key, out var list))
                {
                    list = new List<NewsItem>();
                    result[key] = list;
                }
                list.Add(news);
            }

            // P2.8: GENERAL — только крипто-фон (распознанный тикер или крипто-ключевые слова),
            // иначе fallback тащит BBC/Thanksgiving в контекст каждой монеты.
            if (news.RelatedSymbols.Count > 0 || NewsSymbolMapper.IsCryptoRelated(news.Title, news.Text))
            {
                if (!result.TryGetValue("GENERAL", out var general))
                {
                    general = new List<NewsItem>();
                    result["GENERAL"] = general;
                }
                general.Add(news);
            }
        }

        foreach (var kvp in result)
        {
            kvp.Value.Sort((a, b) =>
            {
                var dateCompare = b.PublishedAt.CompareTo(a.PublishedAt);
                return dateCompare != 0 ? dateCompare : Math.Abs(b.SentimentScore).CompareTo(Math.Abs(a.SentimentScore));
            });
        }

        return result;
    }
}
