namespace AITradingSystem.Core.Models.Trading;

/// <summary>
/// Blocker 10 (шаг 20): распознавание ФАНТОМНЫХ external lifecycle — тех, что были созданы
/// из собственных ордеров бота до фикса распознавания (логи 06–07.12: DOGE/BNB/XRP e1-…).
/// После фикса новые фантомы не появляются, но уже записанные lifecycle не замыкаются
/// собственными fills и держат e1_unresolved > 0 (критерий soak FAIL).
///
/// Правило консервативное: lifecycle считается фантомом, только если ВСЯ его entry-evidence
/// принадлежит боту (по префиксу, журналу намерений или BotOrderIds). Смешанные и настоящие
/// external lifecycle не трогаем — для них остаётся операторский путь (manual-entry/archive).
/// </summary>
public static class PhantomLifecyclePolicy
{
    /// <summary>Метка автоматического разрешения в outcome-леджере.</summary>
    public const string OwnOrderResolution = "own-order-reclassified";

    /// <summary>E1 пишет филлы внешнего происхождения как external:{биржевой orderId}.</summary>
    public const string ExternalFillPrefix = "external:";

    /// <summary>
    /// Один clientOrderId филла: свой по префиксу/журналу, либо обёртка external:{orderId},
    /// где orderId есть в durable BotOrderIds.
    /// </summary>
    public static bool IsOwnEvidence(string? clientOrderId,
        IEnumerable<string>? knownBotClientOrderIds = null, IEnumerable<long>? knownBotOrderIds = null)
    {
        if (string.IsNullOrWhiteSpace(clientOrderId)) return false;
        if (BotOrderIdentity.IsBotOrder(clientOrderId, 0, knownBotClientOrderIds, knownBotOrderIds)) return true;
        if (!clientOrderId.StartsWith(ExternalFillPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        var tail = clientOrderId[ExternalFillPrefix.Length..];
        return long.TryParse(tail, out var orderId) && orderId > 0
               && BotOrderIdentity.IsBotOrder(null, orderId, null, knownBotOrderIds);
    }

    /// <summary>Фантом = непустая entry-evidence, целиком принадлежащая боту.</summary>
    public static bool IsPhantom(IEnumerable<string>? entryClientOrderIds,
        IEnumerable<string>? knownBotClientOrderIds = null, IEnumerable<long>? knownBotOrderIds = null)
    {
        var ids = entryClientOrderIds?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        if (ids is null || ids.Count == 0) return false;
        return ids.All(x => IsOwnEvidence(x, knownBotClientOrderIds, knownBotOrderIds));
    }
}
