using AITradingSystem.Services.Analysis;

namespace AITradingSystem.UI.ViewModels;

/// <summary>
/// P0.3a шаг 5: строка списка изолированных (parked) пар.
/// Символ молчал после исчерпанного бюджета recovery: подписка снята, recovery остановлен,
/// входы запрещены. Возврат — только явной командой оператора, и он не разрешает вход сам по себе.
/// </summary>
public sealed class ParkedSymbolRow
{
    public ParkedSymbolRow(SymbolIsolationSnapshot snapshot)
    {
        Snapshot = snapshot;
    }

    public SymbolIsolationSnapshot Snapshot { get; }

    public string Symbol => Snapshot.Symbol;
    public int Streak => Snapshot.Streak;
    public string Reason => Snapshot.ParkReason ?? "persistent-silence";
    public DateTime? ParkedSinceUtc => Snapshot.ParkedSinceUtc;
    public double QuarantinedMinutes => Snapshot.QuarantinedSeconds / 60d;
    public double ParkedMinutes => ParkedSinceUtc.HasValue
        ? Math.Max(0d, (DateTime.UtcNow - ParkedSinceUtc.Value).TotalMinutes)
        : 0d;
}
