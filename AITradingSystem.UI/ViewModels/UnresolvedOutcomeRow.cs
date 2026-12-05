using System.Globalization;
using AITradingSystem.Core.Models.Trading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AITradingSystem.UI.ViewModels;

/// <summary>
/// Blocker 9: строка списка незамкнутых E1 lifecycle (терминальный unresolved с неподтверждённым
/// биржевой историей входом — например legacy BNB, вход старше 72-ч lookback myTrades).
/// Операторское разрешение: ручная цена входа (basis=manual, gross/net пересчитываются как
/// операторская оценка, не validated net R) либо явная архивация с заметкой (запись остаётся
/// в ledger, но исключается из e1_unresolved, активных предупреждений и статистики).
/// </summary>
public partial class UnresolvedOutcomeRow : ObservableObject
{
    public UnresolvedOutcomeRow(OutcomeLedgerRecord record)
    {
        Record = record;
    }

    public OutcomeLedgerRecord Record { get; }

    /// <summary>Ручная цена входа оператора (basis=manual). Пустое поле — не задана.</summary>
    [ObservableProperty]
    private string _manualEntryPrice = string.Empty;

    /// <summary>Заметка оператора: обязательна для архивации, optional для manual-entry.</summary>
    [ObservableProperty]
    private string _operatorNote = string.Empty;

    public string Symbol => Record.Symbol;
    public string LifecycleId => Record.LifecycleId;
    public string ShortLifecycle => LifecycleId.Length <= 12 ? LifecycleId : LifecycleId[..12] + "…";
    public decimal EntryQuantity => Record.EntryQuantity;
    public decimal ExitQuantity => Record.ExitQuantity;
    public decimal DustQuantity => Record.DustQuantity;
    public string ExitReason => Record.ExitReason;
    public DateTime? ExitTimeUtc => Record.ExitTimeUtc;
    public string UnresolvedReason => Record.UnresolvedReason;

    /// <summary>Разбор ручного ввода цены: положительное число в инвариантной или текущей культуре.</summary>
    public bool TryGetManualPrice(out decimal price)
    {
        price = 0m;
        var text = ManualEntryPrice?.Trim();
        if (string.IsNullOrEmpty(text)) return false;
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
            !decimal.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value))
            return false;
        if (value <= 0m) return false;
        price = value;
        return true;
    }
}
