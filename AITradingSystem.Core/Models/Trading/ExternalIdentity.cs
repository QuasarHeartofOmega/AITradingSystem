namespace AITradingSystem.Core.Models.Trading;

/// <summary>
/// Blocker 8: каноническая E1-идентичность external/manual lifecycle.
///
/// Прежний продюсер строил decision как "external:" + entry_intent, где entry_intent уже
/// начинался с "external:" → в журнале появлялось `external:external:&lt;lifecycle&gt;`. Такая
/// строка не совпадала ни с одной decision-записью, reconcile падал по unknown/mismatched
/// decision, а recovery-связка плодила новые конфликты после close.
///
/// Правило: ровно один префикс на сущность, оба id выводятся из стабильного Position.Id.
/// Уже записанные строки не переписываются (immutable evidence) — нормализуется только
/// ещё не записанная identity позиции, а legacy double prefix распознаётся и совместим.
/// </summary>
public static class ExternalIdentity
{
    public const string Prefix = "external:";

    /// <summary>Канонический entry intent external lifecycle: external:{lifecycleId}.</summary>
    public static string EntryIntentId(string lifecycleId) => Prefix + lifecycleId;

    /// <summary>Канонический decision external lifecycle: external:{lifecycleId} (без двойного префикса).</summary>
    public static string DecisionId(string lifecycleId) => Prefix + lifecycleId;

    public static bool IsExternal(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id!.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Legacy-строка `external:external:…` (и глубже) — сводим к одному префиксу.</summary>
    public static string Collapse(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return id;
        var collapsed = id;
        while (collapsed.StartsWith(Prefix + Prefix, StringComparison.Ordinal))
            collapsed = collapsed[Prefix.Length..];
        return collapsed;
    }

    /// <summary>
    /// Нормализация identity позиции. Возвращает true, если что-то изменилось.
    /// Entry intent уже мог быть записан в ledger как `external:{id}` — он канонический и не трогается.
    /// Decision с двойным префиксом сверляется с каноном; сам lifecycleId неизменен, поэтому
    /// существующая outcome-запись остаётся той же строкой журнала.
    /// </summary>
    public static bool Normalize(Position position)
    {
        ArgumentNullException.ThrowIfNull(position);
        var changed = false;
        if (string.IsNullOrWhiteSpace(position.E1EntryIntentId))
        {
            position.E1EntryIntentId = string.IsNullOrWhiteSpace(position.OpeningOrderId)
                ? EntryIntentId(position.Id)
                : position.OpeningOrderId;
            changed = true;
        }
        else
        {
            var collapsedIntent = Collapse(position.E1EntryIntentId);
            if (!string.Equals(collapsedIntent, position.E1EntryIntentId, StringComparison.Ordinal))
            {
                position.E1EntryIntentId = collapsedIntent;
                changed = true;
            }
        }

        var canonicalDecision = IsExternal(position.E1EntryIntentId)
            ? Collapse(position.E1EntryIntentId)
            : Prefix + position.E1EntryIntentId;
        if (string.IsNullOrWhiteSpace(position.E1DecisionId))
        {
            position.E1DecisionId = canonicalDecision;
            changed = true;
        }
        else if (IsExternal(position.E1DecisionId))
        {
            var collapsedDecision = Collapse(position.E1DecisionId);
            if (!string.Equals(collapsedDecision, position.E1DecisionId, StringComparison.Ordinal))
            {
                position.E1DecisionId = collapsedDecision;
                changed = true;
            }
        }
        return changed;
    }
}
