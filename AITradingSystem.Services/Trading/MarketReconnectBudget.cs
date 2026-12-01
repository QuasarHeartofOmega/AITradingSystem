namespace AITradingSystem.Services.Trading;

/// <summary>
/// P0.3a шаг 5: скользящий бюджет принудительных реконнектов ОБЩЕГО рыночного сокета.
/// Cooldown + jitter + single-flight ограничивают частоту, но не количество: три молчащие пары
/// (ENJ/STRAX/DASH) при cooldown 60 с способны рвать сокет десятки раз в час, и каждый раз
/// здоровые пары теряют стакан и уходят на REST-прогрев. Бюджет ставит потолок на окно:
/// исчерпан — эскалация идёт в per-symbol карантин/изоляцию, а не в новый разрыв сокета.
/// Потокобезопасен: вызывается из контура восстановления по разным символам.
/// </summary>
public sealed class MarketReconnectBudget
{
    private readonly object _gate = new();
    private readonly Queue<DateTime> _acquired = new();
    private readonly TimeSpan _window;
    private readonly int _max;

    public MarketReconnectBudget(int maxPerWindow, TimeSpan? window = null)
    {
        _max = Math.Max(0, maxPerWindow);
        _window = window is { Ticks: > 0 } ? window.Value : TimeSpan.FromHours(1);
    }

    /// <summary>Сколько разрешений выдано внутри окна на момент nowUtc (после очистки устаревших).</summary>
    public int Used(DateTime nowUtc)
    {
        lock (_gate)
        {
            Prune(nowUtc);
            return _acquired.Count;
        }
    }

    public int Limit => _max;

    /// <summary>
    /// Попытаться взять разрешение на принудительный реконнект.
    /// false = бюджет исчерпан (или реконнекты запрещены конфигурацией); retryAfterUtc — когда освободится слот.
    /// </summary>
    public bool TryAcquire(DateTime nowUtc, out int used, out DateTime? retryAfterUtc)
    {
        lock (_gate)
        {
            Prune(nowUtc);
            used = _acquired.Count;
            if (_max == 0)
            {
                retryAfterUtc = null;
                return false;
            }

            if (used >= _max)
            {
                retryAfterUtc = _acquired.Count > 0 ? _acquired.Peek() + _window : nowUtc;
                return false;
            }

            _acquired.Enqueue(nowUtc);
            used++;
            retryAfterUtc = null;
            return true;
        }
    }

    private void Prune(DateTime nowUtc)
    {
        var boundary = nowUtc - _window;
        while (_acquired.Count > 0 && _acquired.Peek() <= boundary)
            _acquired.Dequeue();
    }
}
