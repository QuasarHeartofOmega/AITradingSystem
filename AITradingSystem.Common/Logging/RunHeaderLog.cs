using System.Globalization;
using System.Text;
using AITradingSystem.Common.Diagnostics;

namespace AITradingSystem.Common.Logging;

/// <summary>
/// Phase 2.6 / 3.1: стартовая шапка прогона (RUN-HEADER).
///
/// Проблема логов 28–29.11: config hash жил только в SYMBOL-UNIVERSE, build hash отсутствовал,
/// версия формул индикаторов не писалась, а сопоставление «какой бинарник / какой конфиг /
/// какой backend» делалось руками по разным файлам. Шапка пишется ОДИН раз на старте и на
/// каждом изменении эффективной конфигурации — и сразу во ВСЕ каналы, чтобы любой отдельно
/// собранный файл (в том числе ai-*.log и exchange-*.log) был атрибутируем сам по себе.
///
/// Формат: <c>RUN-HEADER stage=... build=... config=... formulas=... gates=... ...</c>
/// Значения — инвариантная культура, без пробелов внутри значения.
/// </summary>
public static class RunHeaderLog
{
    /// <summary>Каналы, в каждый из которых кладётся копия шапки.</summary>
    private static readonly string[] Channels =
    {
        LogChannel.System, LogChannel.Trade, LogChannel.Exchange,
        LogChannel.Ai, LogChannel.AiNative, LogChannel.News
    };

    private static string _lastFingerprint = string.Empty;
    private static readonly object Gate = new();

    /// <summary>
    /// Записать шапку. Повторный вызов с тем же набором значений подавляется
    /// (рестарт логгера не должен плодить одинаковые шапки в одном файле).
    /// </summary>
    /// <param name="stage">boot | engine-start | config-changed.</param>
    /// <param name="fields">Упорядоченные пары ключ=значение.</param>
    public static void Emit(string stage, IEnumerable<KeyValuePair<string, string>> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var payload = new StringBuilder();
        foreach (var pair in fields)
        {
            if (string.IsNullOrWhiteSpace(pair.Key)) continue;
            if (payload.Length > 0) payload.Append(' ');
            payload.Append(pair.Key).Append('=').Append(Sanitize(pair.Value));
        }

        var line = $"RUN-HEADER stage={Sanitize(stage)} build={BuildInfo.Hash} build_version={Sanitize(BuildInfo.Version)} " +
                   $"pid={BuildInfo.ProcessId.ToString(CultureInfo.InvariantCulture)} " +
                   $"process_start_utc={BuildInfo.ProcessStartUtc:yyyy-MM-ddTHH:mm:ssZ} {payload}";

        lock (Gate)
        {
            if (string.Equals(_lastFingerprint, line, StringComparison.Ordinal)) return;
            _lastFingerprint = line;
        }

        foreach (var channel in Channels)
            Serilog.Log.ForContext("Channel", channel).Information("{Header}", line);
    }

    /// <summary>Сброс дедупликации (переинициализация логгера).</summary>
    public static void Reset()
    {
        lock (Gate) { _lastFingerprint = string.Empty; }
    }

    /// <summary>Значение не должно рвать строку шапки: пробелы/переводы строк заменяются.</summary>
    private static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "-";
        var text = value.Replace('\r', ' ').Replace('\n', ' ').Replace(' ', '_');
        return LogOptions.Mask(text);
    }
}
