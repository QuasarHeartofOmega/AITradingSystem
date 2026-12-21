namespace AITradingSystem.Core.Models.Trading;

/// <summary>
/// Blocker 10: ЕДИНЫЙ источник распознавания «ордер поставил бот». Раньше распознавание было
/// разведено: ReconciliationService знал {mkt-,ent-,cls-,oco-,sl-,tp-} (без e1-), а
/// ExternalPositionService принимал любой id на "e1" (без дефиса). Итог логов 06–07.12:
/// собственные resting LIMIT_MAKER-входы e1-… → EXTERNAL-ORDER → фантомные external
/// lifecycle → вечный entry-freeze.
/// Правило: ордер свой, если ЛЮБОЕ из: (1) актуальный bot-префикс (включая e1-);
/// (2) clientOrderId в durable журнале намерений/реестре активных входов; (3) orderId в BotOrderIds.
/// </summary>
public static class BotOrderIdentity
{
    /// <summary>Префикс clientOrderId входа E1 (E1Runtime.StableId("e1", …)).</summary>
    public const string E1EntryPrefix = "e1-";

    public static readonly IReadOnlyList<string> BotPrefixes = new[] { "mkt-", "ent-", E1EntryPrefix, "cls-", "oco-", "sl-", "tp-" };
    public static readonly IReadOnlyList<string> EntryPrefixes = new[] { "mkt-", "ent-", E1EntryPrefix };

    public static bool HasBotPrefix(string? clientOrderId) =>
        !string.IsNullOrWhiteSpace(clientOrderId)
        && BotPrefixes.Any(p => clientOrderId.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public static bool IsEntryClientOrderId(string? clientOrderId) =>
        !string.IsNullOrWhiteSpace(clientOrderId)
        && EntryPrefixes.Any(p => clientOrderId.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public static bool IsBotOrder(string? clientOrderId, long orderId = 0,
        IEnumerable<string>? knownBotClientOrderIds = null, IEnumerable<long>? knownBotOrderIds = null)
    {
        if (HasBotPrefix(clientOrderId)) return true;
        if (!string.IsNullOrWhiteSpace(clientOrderId) && knownBotClientOrderIds != null
            && knownBotClientOrderIds.Any(id => string.Equals(id, clientOrderId, StringComparison.OrdinalIgnoreCase)))
            return true;
        return orderId > 0 && knownBotOrderIds != null && knownBotOrderIds.Contains(orderId);
    }

    /// <summary>Чем именно ордер опознан как свой (для журналов/тестов).</summary>
    public static string DescribeRecognition(string? clientOrderId, long orderId = 0,
        IEnumerable<string>? knownBotClientOrderIds = null, IEnumerable<long>? knownBotOrderIds = null)
    {
        if (HasBotPrefix(clientOrderId)) return "prefix";
        if (!string.IsNullOrWhiteSpace(clientOrderId) && knownBotClientOrderIds != null
            && knownBotClientOrderIds.Any(id => string.Equals(id, clientOrderId, StringComparison.OrdinalIgnoreCase)))
            return "intent-journal";
        return orderId > 0 && knownBotOrderIds != null && knownBotOrderIds.Contains(orderId) ? "bot-order-id" : "external";
    }
}
