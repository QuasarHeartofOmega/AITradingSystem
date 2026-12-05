using System.Collections.ObjectModel;
using System.Windows;
using AITradingSystem.Core.Models.Trading;
using AITradingSystem.Data.Storage;
using AITradingSystem.Services.Trading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace AITradingSystem.UI.ViewModels;

public partial class TradingViewModel : ObservableObject
{
	private readonly PositionManager _positionManager;
	private readonly TradingEngine _engine;
	private readonly ITradeHistoryRepository _tradeHistory;
	private readonly ILogger<TradingViewModel> _logger;
	private readonly ExchangeAccountService _account;
	private readonly E1Runtime _e1;
	[ObservableProperty] private ObservableCollection<ExchangePosition> _exchangePositions = new();
	[ObservableProperty] private ObservableCollection<Order> _exchangeOpenOrders = new();
	[ObservableProperty] private string _accountStatusText = "Аккаунт ещё не опрошен";
	[ObservableProperty]
	[NotifyCanExecuteChangedFor(nameof(RefreshAccountCommand))]
	private bool _isRefreshingAccount;

	[ObservableProperty]
	private ObservableCollection<Position> _openPositions = new();

	[ObservableProperty]
	private ObservableCollection<TradeRecord> _tradeHistoryItems = new();

	[ObservableProperty]
	private string _lastSignalText = "Ожидание сигнала...";

	/// <summary>Реальная причина отсутствия входов: recovery/fail-closed, а не вечное «ожидание сигнала».</summary>
	[ObservableProperty]
	private string _executionStatusText = "Состояние исполнения ещё не сверено с биржей.";

	/// <summary>Phase 1.7: ручные/external остатки по символам реестра, ещё не подхваченные ботом.</summary>
	[ObservableProperty]
	private ObservableCollection<ExternalCandidateRow> _externalCandidates = new();

	/// <summary>Phase 1.7: сводка по external-остаткам и режиму подхвата.</summary>
	[ObservableProperty]
	private string _externalStatusText = "External-позиции: режим ещё не опрошен";

	/// <summary>P0.6: статус панического закрытия под кнопкой.</summary>
	[ObservableProperty]
	private string _panicStatusText = string.Empty;

	/// <summary>P0.3a шаг 5: изолированные (parked) символы — молчали дольше бюджета recovery.</summary>
	[ObservableProperty]
	private ObservableCollection<ParkedSymbolRow> _parkedSymbols = new();

	/// <summary>P0.3a шаг 5: пояснение изоляции и того, что делает кнопка возврата.</summary>
	[ObservableProperty]
	private string _parkedStatusText = "Изолированных пар нет: все стримы обслуживаются обычным recovery.";

	/// <summary>Blocker 9: незамкнутые E1 lifecycle — терминальный unresolved без биржевого входа.</summary>
	[ObservableProperty]
	private ObservableCollection<UnresolvedOutcomeRow> _unresolvedOutcomes = new();

	/// <summary>Blocker 9: пояснение e1_unresolved и операторских путей разрешения.</summary>
	[ObservableProperty]
	private string _unresolvedStatusText = "E1-unresolved: список ещё не опрошен.";

	public TradingViewModel(
		PositionManager positionManager,
		TradingEngine engine,
		ITradeHistoryRepository tradeHistory,
		ILogger<TradingViewModel> logger,
		ExchangeAccountService account,
		E1Runtime e1)
	{
		_positionManager = positionManager;
		_engine = engine;
		_tradeHistory = tradeHistory;
		_logger = logger;
		_account = account;
		_e1 = e1;
		UpdateAccount();
		RefreshExternalCandidates();
		RefreshParkedSymbols();
		_ = RefreshUnresolvedOutcomesAsync();

		// Загрузка начальных данных
		foreach (var pos in _positionManager.GetOpenPositions())
		{
			AddPosition(pos);
		}

		_ = LoadTradeHistoryAsync();
	}

	private async Task LoadTradeHistoryAsync()
	{
		try
		{
			var trades = await _tradeHistory.GetTradesAsync(100);
			Application.Current?.Dispatcher.Invoke(() =>
			{
				foreach (var trade in trades)
				{
					TradeHistoryItems.Add(trade);
				}
			});
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Не удалось загрузить историю сделок");
		}
	}

	public void UpdateExecutionStatus()
	{
		ExecutionStatusText = _engine.IsExecutionStateTrusted
			? "Состояние исполнения достоверно: входы разрешены только после остальных гейтов (данные/риск/сигнал)."
			: $"Входы заблокированы (recovery/fail-closed): {_engine.ExecutionStateBlockReason}. Защита/закрытие продолжают работать; см. RECON-*/EXEC-INTENT-*/E1-* в логе.";
	}

	public void AddSignal(TradingSignal signal)
	{
		LastSignalText = $"[{signal.Timestamp:HH:mm:ss}] {signal.Symbol}: {signal.Action} (Conf: {signal.Confidence:P0})\nReason: {signal.Reasoning}";
	}

	public void AddPosition(Position position)
	{
		// Защита от дублей (восстановленные позиции приходят событием при старте)
		if (OpenPositions.Any(p => p.Symbol == position.Symbol))
			return;

		OpenPositions.Add(position);
	}

	public void RemovePosition(string symbol)
	{
		var pos = OpenPositions.FirstOrDefault(p => p.Symbol == symbol);
		if (pos != null)
		{
			OpenPositions.Remove(pos);
		}
	}

	public void AddTradeRecord(TradeRecord trade)
	{
		TradeHistoryItems.Insert(0, trade);
		if (TradeHistoryItems.Count > 100)
		{
			TradeHistoryItems.RemoveAt(100);
		}
	}

	public void UpdateAccount()
	{
		ExchangePositions.Clear();
		foreach (var position in _account.ExchangePositions) ExchangePositions.Add(position);
		ExchangeOpenOrders.Clear();
		foreach (var order in _account.OpenOrders) ExchangeOpenOrders.Add(order);
		AccountStatusText = (_account.LastRefreshUtc.HasValue ? "Обновлено UTC " + _account.LastRefreshUtc.Value.ToString("HH:mm:ss") : "Ожидание аккаунта") +
			(string.IsNullOrEmpty(_account.LastError) ? string.Empty : " · " + _account.LastError);
	}

	/// <summary>
	/// P0.3a шаг 5: перечитать изолированные пары. Изоляция терминальна для эпизода:
	/// символ не вернётся сам ни по истечению карантина, ни по живому тику, ни после реконнекта.
	/// </summary>
	public void RefreshParkedSymbols()
	{
		ParkedSymbols.Clear();
		foreach (var snapshot in _engine.ParkedSymbols)
			ParkedSymbols.Add(new ParkedSymbolRow(snapshot));

		ParkedStatusText = ParkedSymbols.Count == 0
			? "Изолированных пар нет: все стримы обслуживаются обычным recovery."
			: $"Изолировано пар: {ParkedSymbols.Count}. Подписка снята, recovery остановлен, входы запрещены. " +
			  "«Вернуть» — команда оператора: подписка возвращается, серия карантинов обнуляется, " +
			  "но вход разрешится только после REST-прогрева и живых kline+depth. " +
			  "Здоровые пары изоляция не затрагивает.";
	}

	/// <summary>P0.3a шаг 5: команда оператора — вернуть изолированную пару в контур восстановления.</summary>
	[RelayCommand]
	private async Task ResumeParkedSymbolAsync(string? symbol)
	{
		if (string.IsNullOrWhiteSpace(symbol)) return;

		var confirm = MessageBox.Show(
			$"Вернуть {symbol} из изоляции в восстановление?\n\n" +
			"Подписка на kline/стакан будет возвращена, серия карантинов обнулится.\n" +
			"Входы останутся запрещены до REST-прогрева и живого подтверждения обоих стримов.\n" +
			"Если пара снова замолчит, эскалация начнётся заново и снова дойдёт до изоляции.",
			"Возврат изолированной пары", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
		if (confirm != MessageBoxResult.Yes) return;

		try
		{
			var ok = await _engine.ResumeParkedSymbolAsync(symbol);
			if (!ok)
				MessageBox.Show($"{symbol} не находится в изоляции.", "Возврат не требуется",
					MessageBoxButton.OK, MessageBoxImage.Information);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Ошибка возврата изолированной пары {Symbol}", symbol);
			MessageBox.Show($"Не удалось вернуть {symbol}: {ex.Message}", "Ошибка",
				MessageBoxButton.OK, MessageBoxImage.Error);
		}
		finally
		{
			RefreshParkedSymbols();
		}
	}

	/// <summary>
	/// Blocker 9: перечитать активные unresolved E1 lifecycle (вход старше lookback myTrades и т.п.).
	/// Это счётчик e1_unresolved из RECON-SUMMARY: критерий soak проверяет и его, а не только unresolved.
	/// </summary>
	public async Task RefreshUnresolvedOutcomesAsync()
	{
		try
		{
			var records = await _e1.GetActiveUnresolvedAsync();
			var manual = UnresolvedOutcomes.ToDictionary(r => r.LifecycleId, r => r.ManualEntryPrice, StringComparer.Ordinal);
			var notes = UnresolvedOutcomes.ToDictionary(r => r.LifecycleId, r => r.OperatorNote, StringComparer.Ordinal);
			var rows = records.Select(record =>
			{
				var row = new UnresolvedOutcomeRow(record);
				if (manual.TryGetValue(record.LifecycleId, out var m)) row.ManualEntryPrice = m;
				if (notes.TryGetValue(record.LifecycleId, out var n)) row.OperatorNote = n;
				return row;
			}).ToList();

			void Apply()
			{
				UnresolvedOutcomes.Clear();
				foreach (var row in rows) UnresolvedOutcomes.Add(row);
				UnresolvedStatusText = rows.Count == 0
					? "Незамкнутых E1 lifecycle нет (e1_unresolved=0)."
					: $"Незамкнутых E1 lifecycle: {rows.Count} — это e1_unresolved в RECON-SUMMARY. Вход не подтверждён биржевой историей. " +
					  "Разбор: ручная цена входа (операторская оценка, НЕ validated net R) или архивация с заметкой. " +
					  "Запись остаётся в ledger; автоматический reconcile решение оператора не откатывает.";
			}

			var dispatcher = Application.Current?.Dispatcher;
			if (dispatcher != null && !dispatcher.CheckAccess()) dispatcher.Invoke(Apply);
			else Apply();
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "Не удалось прочитать активные E1-unresolved lifecycle");
			UnresolvedStatusText = "Ошибка чтения E1-unresolved: " + ex.Message;
		}
	}

	/// <summary>Blocker 9: кнопка перечитывания списка незамкнутых lifecycle.</summary>
	[RelayCommand]
	private Task ReloadUnresolvedAsync() => RefreshUnresolvedOutcomesAsync();

	/// <summary>
	/// Blocker 9: операторское разрешение ручной ценой входа (basis=manual). Gross/net пересчитываются
	/// от ручной цены как операторская оценка; RealizedNetR не публикуется. Запись исключается из
	/// e1_unresolved и активных предупреждений, но остаётся Unresolved — это не биржевая evidence.
	/// </summary>
	[RelayCommand]
	private async Task ResolveUnresolvedManualAsync(UnresolvedOutcomeRow? row)
	{
		if (row == null) return;
		if (!row.TryGetManualPrice(out var price))
		{
			MessageBox.Show("Задайте положительную цену входа (число в колонке «Ручной вход»).",
				"Некорректный ввод", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		var confirm = MessageBox.Show(
			$"Разобрать {row.Symbol} (lifecycle {row.ShortLifecycle}) ручной ценой входа {price:0.##########}?\n\n" +
			$"Выход: {row.ExitQuantity:0.########}, dust: {row.DustQuantity:0.########}, причина: {row.ExitReason}.\n" +
			"Gross/net будут пересчитаны от этой цены как ОПЕРАТОРСКАЯ ОЦЕНКА; RealizedNetR не публикуется.\n" +
			"Запись исключается из e1_unresolved и активных предупреждений, но остаётся Unresolved\n" +
			"(ручная цена — не биржевая evidence и не validated net R). Решение сохраняется в ledger.",
			"Разбор E1: manual-entry", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
		if (confirm != MessageBoxResult.Yes) return;

		try
		{
			var note = string.IsNullOrWhiteSpace(row.OperatorNote) ? null : row.OperatorNote.Trim();
			var ok = await _e1.ResolveManualEntryAsync(row.LifecycleId, price, note);
			UnresolvedStatusText = ok
				? $"{row.Symbol}: lifecycle разобран оператором (manual-entry), исключён из e1_unresolved."
				: $"{row.Symbol}: разрешение не выполнено — запись изменилась или уже разобрана; обновите список.";
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Ошибка операторского разрешения E1 lifecycle {LifecycleId}", row.LifecycleId);
			MessageBox.Show($"Не удалось разобрать lifecycle: {ex.Message}", "Ошибка",
				MessageBoxButton.OK, MessageBoxImage.Error);
		}
		finally
		{
			await RefreshUnresolvedOutcomesAsync();
		}
	}

	/// <summary>
	/// Blocker 9: явная архивация терминального unresolved lifecycle (например legacy BNB, вход
	/// старше lookback и биржевая история недоступна). Запись остаётся в ledger (аудиторский след),
	/// но исключается из e1_unresolved, активных предупреждений и статистики. Требует заметку.
	/// </summary>
	[RelayCommand]
	private async Task ArchiveUnresolvedAsync(UnresolvedOutcomeRow? row)
	{
		if (row == null) return;
		var note = row.OperatorNote?.Trim();
		if (string.IsNullOrWhiteSpace(note))
		{
			MessageBox.Show("Архивация требует заметку оператора (колонка «Заметка»): почему вход не восстановить — " +
				"например «вход старше 72-ч lookback myTrades, биржевая история недоступна».",
				"Нужна заметка", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		var confirm = MessageBox.Show(
			$"Архивировать {row.Symbol} (lifecycle {row.ShortLifecycle})?\n\n" +
			$"Заметка: {note}\n\n" +
			"Запись остаётся в ledger (аудиторский след), но исключается из e1_unresolved,\n" +
			"активных предупреждений и статистики. Это НЕ валидация outcome: net PnL не публикуется.\n" +
			"Автоматический reconcile архивацию не откатывает.",
			"Архивация E1-unresolved", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
		if (confirm != MessageBoxResult.Yes) return;

		try
		{
			var ok = await _e1.ArchiveUnresolvedAsync(row.LifecycleId, note);
			UnresolvedStatusText = ok
				? $"{row.Symbol}: lifecycle архивирован (unresolved-archive), исключён из e1_unresolved."
				: $"{row.Symbol}: архивация не выполнена — запись изменилась или уже разобрана; обновите список.";
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Ошибка архивации E1 lifecycle {LifecycleId}", row.LifecycleId);
			MessageBox.Show($"Не удалось архивировать lifecycle: {ex.Message}", "Ошибка",
				MessageBoxButton.OK, MessageBoxImage.Error);
		}
		finally
		{
			await RefreshUnresolvedOutcomesAsync();
		}
	}

	/// <summary>Phase 1.7: перечитать кандидатов из движка (событие или обновление аккаунта).</summary>
	public void RefreshExternalCandidates()
	{
		var manual = ExternalCandidates.ToDictionary(r => r.Symbol, r => r.ManualEntryPrice, StringComparer.OrdinalIgnoreCase);
		ExternalCandidates.Clear();
		foreach (var candidate in _engine.ExternalCandidates.OrderBy(c => c.Symbol, StringComparer.OrdinalIgnoreCase))
		{
			var row = new ExternalCandidateRow(candidate);
			if (manual.TryGetValue(candidate.Symbol, out var typed)) row.ManualEntryPrice = typed;
			ExternalCandidates.Add(row);
		}
		var unadopted = _engine.UnadoptedExternalCount;
		ExternalStatusText = $"Режим подхвата: {_engine.ExternalAdoptionMode}. Не подхвачено остатков: {unadopted}." +
			(unadopted > 0
				? " Они уже учтены в exposure/MaxOpenPositions, но бот их не сопровождает и kill-switch их НЕ закроет."
				: " Неподхваченных external-остатков нет.") +
			" Подхват = согласие сопровождать и защищать объём; kill-switch закроет и подхваченную external-долю.";
	}

	/// <summary>Phase 1.7: согласие оператора на подхват (Confirm) с необязательной ручной ценой входа.</summary>
	[RelayCommand]
	private async Task AdoptExternalAsync(ExternalCandidateRow? row)
	{
		if (row == null) return;
		if (!row.TryGetEntryOverride(out var entryOverride))
		{
			MessageBox.Show("Цена входа должна быть положительным числом (или пустое поле — использовать предложенную).",
				"Некорректный ввод", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		var confirm = MessageBox.Show(
			$"Подхватить {row.Symbol}: {row.ExternalQuantity:0.########} (≈{row.NotionalQuote:0.##} USDT)?\n\n" +
			$"Предлагаемый вход: {row.ProposedEntryPrice:0.##########} ({row.EntryBasis})\n" +
			(entryOverride.HasValue ? $"Ручной вход оператора: {entryOverride.Value:0.##########}\n" : string.Empty) +
			$"SL/TP будут рассчитаны движком от ATR; OCO ставится только на свободный объём.\n" +
			$"{row.EntryWarning}\n\n" +
			"После подхвата позиция входит в риск-учёт, и kill-switch/ПАНИКА закроет и её.\n" +
			"Внешние ордера по символу не отменяются.",
			"Подхват external-позиции", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
		if (confirm != MessageBoxResult.Yes) return;

		try
		{
			var ok = await _engine.AdoptExternalPositionAsync(row.Symbol, entryOverride);
			ExternalStatusText = ok
				? $"{row.Symbol}: external-остаток подхвачен, защита ставится."
				: $"{row.Symbol}: подхват не выполнен (кандидат устарел, kill-switch или отказ защиты — см. лог).";
			RefreshExternalCandidates();
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Ошибка подхвата external-позиции {Symbol}", row.Symbol);
			MessageBox.Show($"Не удалось подхватить позицию: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	/// <summary>Phase 1.7: Release — оператор забирает остаток себе; бот снимает свою защиту и не продаёт.</summary>
	[RelayCommand]
	private async Task ReleaseExternalAsync(string? symbol)
	{
		if (string.IsNullOrWhiteSpace(symbol)) return;
		var confirm = MessageBox.Show(
			$"Отпустить {symbol}?\n\nБот снимет свою OCO-защиту (если стоит) и уберёт позицию из учёта БЕЗ продажи.\n" +
			"Остаток останется на бирже без сопровождения; kill-switch его не закроет.\n" +
			"Новые покупки сверх отпущенного объёма снова станут кандидатами.",
			"Release external-позиции", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
		if (confirm != MessageBoxResult.Yes) return;

		try
		{
			var ok = await _engine.ReleaseExternalPositionAsync(symbol);
			ExternalStatusText = ok
				? $"{symbol}: остаток отпущен оператору, защита бота снята, продажи не было."
				: $"{symbol}: Release не выполнен (не удалось снять защиту — позиция осталась под сопровождением).";
			RefreshExternalCandidates();
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Ошибка Release external-позиции {Symbol}", symbol);
			MessageBox.Show($"Не удалось отпустить позицию: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private bool CanRefreshAccount() => !IsRefreshingAccount;
	[RelayCommand(CanExecute = nameof(CanRefreshAccount))]
	private async Task RefreshAccountAsync()
	{
		IsRefreshingAccount = true;
		try { await _account.RefreshAsync(); UpdateAccount(); RefreshExternalCandidates(); }
		catch (Exception ex) { AccountStatusText = "Ошибка обновления: " + ex.Message; }
		finally { IsRefreshingAccount = false; }
	}

	[RelayCommand]
	private async Task ClosePositionAsync(Position? position)
	{
		if (position == null) return;

		try
		{
			_logger.LogInformation("Ручное закрытие позиции {Symbol}", position.Symbol);
			// Закрываем через движок: ордер + история + баланс + событие OnPositionClosed,
			// которое само удалит позицию из списка и добавит запись в историю.
			await _engine.ClosePositionManuallyAsync(position);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Ошибка ручного закрытия позиции {Symbol}", position.Symbol);
			MessageBox.Show($"Не удалось закрыть позицию: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	[RelayCommand]
	private async Task ResetKillSwitchAsync()
	{
		var confirm = MessageBox.Show(
			"Сбросить kill-switch и снова разрешить новые входы?\n\nУбедитесь, что причина пробития лимита разобрана, позиции закрыты, а лимит риска больше не пробит.",
			"Сброс kill-switch", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
		if (confirm != MessageBoxResult.Yes) return;
		var ok = await _engine.ResetKillSwitchAsync("UI manual reset");
		PanicStatusText = ok
			? "Kill-switch сброшен. Новые входы снова разрешены после Resume/Старт."
			: "Сброс kill-switch запрещён: остались позиции или лимит риска всё ещё пробит.";
	}

	/// <summary>
	/// P0.6: паническая кнопка — закрыть ВСЕ позиции бота и заблокировать новые входы.
	/// Двухшаговая: подтверждение в диалоге, затем kill-switch движка.
	/// </summary>
	[RelayCommand]
	private async Task PanicCloseAllAsync()
	{
		var confirm = MessageBox.Show(
			"ЗАКРЫТЬ ВСЕ ПОЗИЦИИ по рынку и заблокировать новые входы?\n\n" +
			"Действие отправит реальные MARKET-ордера в выбранном окружении.\n\n" +
			"Подхваченные external/Mixed-позиции (Source=External/Mixed) будут закрыты тоже.\n" +
			"Неподхваченные остатки и отпущенные через Release — НЕ закрываются.",
			"ПАНИКА — закрытие всех позиций", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
		if (confirm != MessageBoxResult.Yes) return;

		try
		{
			PanicStatusText = "Паника: закрываю все позиции...";
			var closed = await _engine.EngageKillSwitchAsync("ManualPanic");
			PanicStatusText = $"Kill-switch взведён: закрыто {closed} позиций. Новые входы заблокированы.";
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "Ошибка панического закрытия");
			PanicStatusText = "Ошибка панического закрытия: " + ex.Message;
		}
	}
}
