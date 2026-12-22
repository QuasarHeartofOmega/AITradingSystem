using System;
using System.Collections.Generic;
using System.Linq;

namespace AITradingSystem.Core.Models.Trading;

/// <summary>
/// Phase 8.3: учёт времени без биржевой защиты (unprotected_seconds) по каждой позиции.
/// Чистая логика с инъекцией времени — покрыта тестами; PositionMonitor отмечает состояние
/// каждый цикл, MetricsCollector публикует агрегаты, алерт — по порогу длины серии.
/// </summary>
public sealed class UnprotectedExposureTracker
{
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTime> _streakStart = new(StringComparer.Ordinal);
    private double _accumulatedSeconds;
    private double _longestStreakSeconds;

    public readonly record struct Snapshot(
        int MissingPositions, double MaxCurrentStreakSeconds, double TotalUnprotectedSeconds, double LongestStreakSeconds);

    /// <summary>Позиция осталась без биржевой защиты: серия начинается, если ещё не идёт.</summary>
    public void MarkUnprotected(string positionId, DateTime nowUtc)
    {
        lock (_lock)
        {
            if (!_streakStart.ContainsKey(positionId))
                _streakStart[positionId] = nowUtc;
        }
    }

    /// <summary>Защита подтверждена: серия заканчивается, секунды копятся в общий итог.</summary>
    public void MarkProtected(string positionId, DateTime nowUtc) => EndStreak(positionId, nowUtc);

    /// <summary>Позиция закрыта/снята: серия заканчивается.</summary>
    public void Remove(string positionId, DateTime nowUtc) => EndStreak(positionId, nowUtc);

    /// <summary>Завершить серии позиций, которых больше нет среди открытых (закрылись вне монитора).</summary>
    public void RetainOnly(IEnumerable<string> openPositionIds, DateTime nowUtc)
    {
        var open = new HashSet<string>(openPositionIds, StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var id in _streakStart.Keys.Where(id => !open.Contains(id)).ToArray())
                EndStreakCore(id, nowUtc);
        }
    }

    /// <summary>Текущая непрерывная серия без защиты по позиции, секунды (0 — защита есть).</summary>
    public double CurrentStreakSeconds(string positionId, DateTime nowUtc)
    {
        lock (_lock)
            return _streakStart.TryGetValue(positionId, out var start) ? Math.Max(0d, (nowUtc - start).TotalSeconds) : 0d;
    }

    public Snapshot SnapshotAt(DateTime nowUtc)
    {
        lock (_lock)
        {
            var maxCurrent = 0d;
            var ongoing = 0d;
            foreach (var start in _streakStart.Values)
            {
                var s = Math.Max(0d, (nowUtc - start).TotalSeconds);
                ongoing += s;
                if (s > maxCurrent) maxCurrent = s;
            }
            return new Snapshot(_streakStart.Count, maxCurrent, _accumulatedSeconds + ongoing,
                Math.Max(_longestStreakSeconds, maxCurrent));
        }
    }

    private void EndStreak(string positionId, DateTime nowUtc)
    {
        lock (_lock) EndStreakCore(positionId, nowUtc);
    }

    private void EndStreakCore(string positionId, DateTime nowUtc)
    {
        if (!_streakStart.TryGetValue(positionId, out var start)) return;
        var seconds = Math.Max(0d, (nowUtc - start).TotalSeconds);
        _accumulatedSeconds += seconds;
        if (seconds > _longestStreakSeconds) _longestStreakSeconds = seconds;
        _streakStart.Remove(positionId);
    }
}
