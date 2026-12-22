// Phase 8.3: физически лежит в Common (TradingConfig использует enum),
// namespace сохранён Core.Models.Enums — Core ссылается на Common, обратная ссылка создала бы цикл.
namespace AITradingSystem.Core.Models.Enums;

/// <summary>Phase 8.3: реакция на отказ постановки биржевой защиты (OCO) в live.</summary>
public enum ProtectionFailureMode
{
    /// <summary>Закрыть позицию market'ом при первом отказе («нет защиты → нет позиции», дефолт).</summary>
    EmergencyClose,
    /// <summary>Пауза входов по символу + алерт оператору; позиция живёт с локальным SL, попытки защиты продолжаются.</summary>
    Quarantine,
    /// <summary>Только локальный SL; после порога отказов — алерт оператору (осознанный режим отладки).</summary>
    LocalOnly
}
