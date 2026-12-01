# AITradingSystem

Экспериментальный торговый помощник на **.NET 8 / WPF** для Windows x64: Binance Spot / Demo, технические индикаторы, локальная GGUF-модель через LLamaSharp, риск-сайзинг, новости, биржевая защита OCO, реконсиляция и Telegram-уведомления.

> Проект не является финансовой рекомендацией и не гарантирует доходность. Перед любыми реальными ордерами проверяйте окружение, ключи, лимиты и режим торговли.

## Что это и как работает

Текущая архитектура — последовательный конвейер:

```text
Binance REST/WS → свечи/стакан → индикаторы → PreScore движка
→ EngineOnly signal → risk / sizing / filters / liquidity
→ ExecutionQueue → post-only или market entry → OCO SL/TP
→ PositionMonitor / user-data stream или polling recon → журнал исходов

LLM: Off / Shadow / VetoOnly / Explainer — вне детерминированного пути входа
```

Ключевые модули:

- `AITradingSystem.Services/Trading/TradingEngine.cs` — основной цикл, гейты, вход, пересмотр позиции.
- `AITradingSystem.Services/Analysis/SignalCalibrator.cs` — детерминированный `PreScore` и смешивание уверенности модели с prior движка.
- `AITradingSystem.Services/AI/QwenModel.cs` — локальный GGUF-инференс, retry/repair JSON, детектор дегенерата, KV-reuse.
- `AITradingSystem.Services/Trading/OrderExecutor.cs` — `LIMIT_MAKER` / market, ожидание филла, OCO, отмена остатка.
- `AITradingSystem.Services/Trading/PositionMonitor.cs` — независимый контур SL/TP/trailing.
- `AITradingSystem.Services/Trading/ReconciliationService.cs` — user-data stream, инвентаризация ордеров/позиций.
- `AITradingSystem.Core/RiskManagement/` — просадка, дневной лимит, портфельный риск, сайзинг, комиссии.

**Текущий runtime-baseline (логи 28–29.11.2026):** решения имеют `source=EngineOnly`, LLM настроена как `Shadow` и не применялась к принятому решению; два late-veto 29.11 опоздали относительно бюджета и не повлияли на исход. Это подтверждает отсутствие ожидания модели в наблюдаемом детерминированном пути, но не закрывает приёмку всех ролей и не измеряет пользу Shadow. Модель не должна самостоятельно открывать/закрывать позицию; защита не зависит от LLM. Новых bot entry fills в этом окне не было; external DASH был подхвачен в `Confirm` и закрыт одним MARKET sell, но E1 lifecycle/net outcome не замкнут. Подробности и открытые блокеры — в [MASTER-PLAN.md](docs/history/MASTER-PLAN.md).

## Важное о режимах торговли

В предоставленной конфигурации:

```json
"Binance": { "Environment": "Demo" },
"Trading": { "PaperTradingMode": false, "UseMarketEntry": false, "AllowShort": false }
```

Это означает **отправку реальных ордеров в Demo-окружение Binance**, а не бумажную симуляцию.

- **Demo / Testnet** — виртуальные средства соответствующего окружения, нужны его ключи.
- **Live** — реальные средства. Не переключайтесь без явного намерения торговать на реальные деньги.
- **Paper** — движок симулирует ордера; сервис аккаунта при этом может читать настроенное биржевое окружение.
- `UseMarketEntry=false` — вход через post-only `LIMIT_MAKER`; это не гарантия исполнения.
- `AllowShort=false` — SELL без открытой позиции трактуется как невозможный спотовый шорт.
- Чтение балансов и ордеров начинается независимо от кнопки запуска торговли и не отправляет ордера.
- Настройки сохраняются рядом с exe. После изменения списка пар, окружения, режима, ключей или GPU-бэкенда перезапустите приложение.

### Ручные / external позиции (Phase 1.7)

Спотовый остаток, купленный не ботом (ручная покупка, другой бот, вывод с другого счёта), больше не «невидим»:

- Детект идёт по символам реестра: `external = free + locked − объём бота − отпущенное оператором`. Stablecoin/quote-активы и benchmark-пары исключены; остаток ниже `minQty`/`minNotional`/`stepSize` помечается как dust и в ордера не идёт.
- `Trading:AdoptExternalPositions` — `Off` (только алерт), `Confirm` (дефолт: кандидат ждёт согласия оператора во вкладке «Торговля»), `Auto` (подхват сразу).
- Цена входа восстанавливается как VWAP по `myTrades` за `Trading:ExternalAdoptionLookbackHours` (дефолт 72 ч). История читается окнами ≤24 ч (`Trading:ExternalMyTradesWindowHours`, дефолт 23 ч) с дроблением насыщенного окна и дедупом трейдов — лимит биржи `-1127` больше не срывает реконструкцию. Только полностью дочитанная история, покрывающая объём, даёт `mytrades-vwap`; иначе mark-price с пометкой `mark-price-estimate`: **PnL от такой цены оценочный**, а outcome остаётся unresolved. В UI цену можно задать вручную (`basis=manual`).
- После терминального закрытия external-позиции тот же объём не подхватывается повторно из устаревшего баланса: решение хранится в `data/state/external_positions.json`, новый кандидат допускается только после подтверждения новой покупки биржевой историей (`EXTERNAL-READOPT-BLOCKED` / `EXTERNAL-READOPT-CONFIRMED`).
- Подхват ставит OCO **только на свободный объём**; внешние ордера по символу не отменяются. Если символ совпал с позицией бота, объёмы объединяются в один lifecycle `Source=Mixed` с раздельным учётом долей.
- Ручная докупка/продажа после подхвата применяется по balance-delta (`ExternalManualExit`), с уменьшением позиции и перестановкой защиты на остаток — без фантомов и без повторной продажи.
- `Trading:ExternalProtectionFailurePolicy=AlertNotSell` (дефолт): при отказе OCO бот **не продаёт** чужой актив, а алертит. `ClosePosition` — явный выбор общего fail-closed правила.
- **Kill-switch/ПАНИКА закрывает и подхваченные external-доли.** Кнопка `Release` забирает остаток оператору: защита бота снимается, продажи нет, kill-switch его не закроет. Решение пишется в `data/state/external_positions.json` и переживает рестарт.
- Неподхваченные остатки уже учитываются в exposure/correlation и в лимите `MaxOpenPositions`, но бот их не сопровождает.
- Согласие оператора привязано к конкретному объёму: перед подхватом баланс переспрашивается, и если остаток изменился — подхват отклоняется (`EXTERNAL-ADOPT-STALE`), нужно новое согласие. В `Confirm`/`Off` ручная докупка поверх позиции бота не становится долей бота автоматически — она остаётся кандидатом.
- Собственные входы бота запоминаются в `data/state/external_positions.json` (`BotOrderIds`) и исключаются из реконструкции VWAP ручного остатка даже после закрытия позиции. Отпущенный через `Release` объём уменьшается вслед за биржей, если оператор продал часть отпущенного (`EXTERNAL-RELEASE-CLAMP`).
- При ручной продаже Mixed-позиции PnL атрибутируется раздельно: external-часть от цены external-входа, bot-часть от цены входа бота до смешивания (`BotEntryPrice`).

> **Известное ограничение (Blocker 8, логи 28.11):** реконструкция VWAP через `myTrades` с lookback 72 ч отклоняется Binance (`-1127`, окно >24 ч), после чего используется `mark-price-estimate`. В наблюдаемом external DASH lifecycle E1 identity/outcome и replay отложенной evidence не замкнулись; после close тот же объём был повторно детектирован как external. Повторной продажи в логах нет, но validated net PnL нет. До исправления не считайте external PnL достоверным и не используйте этот сценарий как пройденную приёмку.

### Список символов

`Trading:Symbols=[]` в `appsettings.json` **не означает пустой список**, если рядом есть `symbols.json` с непустым реестром. В предоставленном репозитории `symbols.json` задаёт 12 пар, включая `USDCUSDT` и `FDUSDUSDT`. В логах 28–29.11 активны **7 пар**: `BTTCUSDT,DOGEUSDT,DASHUSDT,XRPUSDT,ENJUSDT,STRAXUSDT,BNBUSDT`. `FLRUSDT` исключён как `exchange_not_trading`; BTC/ETH используются как benchmark, USDC/FDUSD исключены из трендовых входов. Прежний baseline «5 пар, BTTC/STRAX отключены» к этим логам не относится. Фактический список всегда определяется эффективным конфигом и доступностью окружения.

## Быстрый старт

Требования:

- Windows x64;
- .NET 8 SDK;
- Visual Studio 2022 17.8+ с нагрузкой «Разработка классических приложений .NET» — необязательно, можно собирать через `dotnet`.

```powershell
dotnet restore AITradingSystem.sln
dotnet build AITradingSystem.sln --configuration Release
dotnet test AITradingSystem.Tests/AITradingSystem.Tests.csproj --configuration Release
dotnet run --project AITradingSystem.UI/AITradingSystem.UI.csproj --configuration Release
```

По умолчанию подключаются CPU + CUDA12 + Vulkan нативные бэкенды LLamaSharp. Для первой сборки без GPU-пакетов:

```powershell
dotnet build AITradingSystem.sln --configuration Release -p:LlamaGpuBackends=none
```

Подробная настройка: [docs/SETUP-WINDOWS.md](docs/SETUP-WINDOWS.md).

## Конфигурация

- `AITradingSystem.UI/appsettings.json` — риск, окружение, AI, новости, Telegram, логирование.
- `AITradingSystem.UI/symbols.json` — реестр торговых пар, лимиты позиций, отслеживаемые активы и котировки.
- Оба файла копируются в output. Личные значения лучше менять в копии рядом с exe, а не в исходном шаблоне.
- Модель и native-библиотеки не включены в репозиторий. На целевой машине настройте `AI:ModelPath` и раскладку библиотек LLamaSharp.
- Ключи шифруются на целевой машине Windows через `SecretEncryptor`. Не добавляйте открытые ключи, личные конфигурации, логи и модели в Git.

## Runtime-аудит: логи 28–29.11.2026

**Дата редакции:** 2026-11-30. Этот раздел заменяет прежний README-baseline 26.11; исторические аудиты 26–27.11 сохранены в [docs/history/MASTER-PLAN.md](docs/history/MASTER-PLAN.md).

Источники: предоставленные `trading-20261128/29.txt`, `trades-20261128/29.txt`, `exchange-20261128/29.txt`, `ai-native-20261128/29.txt`, `news-20261129.txt`. Время в логах — **+03:00**. E1 JSONL/state-файлы и отдельный `ai` inference-канал не предоставлены; точное соответствие бинарников checkout не подтверждено build hash.

### Что подтверждено

| Область | Факт |
|---|---|
| Режим | Binance Demo + REAL ORDERS, не бумажная симуляция |
| Окно | 28.11 15:54–23:59; 29.11 00:00–13:53; суммарно ~22 ч, но с рестартами, разрывами, сменой config hash и GPU/backend |
| Символы | 7 активных пар; причины исключений и config hash записаны при старте |
| Движок | EngineOnly/Shadow; новых bot entry fills нет; 29.11 пять BTTC candidates отклонены liquidity gate |
| Исполнение | 28.11 external DASH: Confirm-подхват, OCO и trailing replacement приняты; один MARKET close FILLED. 29.11 новых order/OCO POST нет |
| User-data | `410 POST /userDataStream` → явный `POLLING-FALLBACK` 20 с |
| Реконсиляция | 28.11: 159 `RECON-FAIL`, 12 `E1-EVIDENCE-DEFERRED`, replay не наблюдался; 29.11: `RECON-FAIL=0`. Summary `unresolved=0` сам по себе не закрывает E1/E0 |
| Данные | ENJ/STRAX/DASH stale-kline/quarantine/resubscribe churn; 28.11 `MONITOR-LAG` до ~15.4 с при пороге 2 с |
| Риск | Risk-state restored; equity/free/locked разделены; `valuation_complete=True`; ложной просадки 50% нет |
| Ошибки биржи | `-1127` при `myTrades` lookback >24 ч, `-2011` при отмене отсутствующих ног, `-1021` timestamp с последующим resync; явных `429/-1003` нет |
| PnL | Human OUTCOME по external DASH основан на `mark-price-estimate`; validated net outcome не восстановлен; изменение баланса не равно прибыли стратегии |

Счётчики — **сырые строки**, если не указано иное. `trading` и `trades` пересекаются и не суммируются. `repeats` нельзя использовать как независимые торговые наблюдения.

### P0/P1: external DASH lifecycle и E1 не замкнуты (Blocker 8)

28.11 external DASH `4.995` был подхвачен в `Confirm` с entry `35.07` и `basis=mark-price-estimate`, потому что `myTrades` с 72-часовым lookback отклонён Binance `-1127`. E1 присвоил double-prefixed external decision identity; attach/protection evidence откладывалась (`E1-EVIDENCE-DEFERRED`), reconcile сообщал unknown/mismatched decision и один раз падал по concurrent enumeration. OCO/trailing при этом работали на бирже.

23:32 Stop-Loss закрыл позицию единственным MARKET sell (`id=810032499`, exit `35.14`, fee `0.1755243`). Сразу после этого outcome отклонён как `quantity/risk/fee is invalid`, а тот же объём снова детектирован как external. Второй sell-order в exchange-логе отсутствует; это проблема terminal lifecycle/ledger/stale balance, а не доказанная повторная продажа. PnL `0.1741` из human-лога **не является validated net PnL**.

До новых smoke-tests/soak требуется: chunked `myTrades` ≤24 ч, каноническая external identity/recovery, валидация/repair outcome, drain отложенной evidence, потокобезопасный reconcile-снимок и запрет повторного adoption только что закрытого объёма. Детали — Blocker 8 и Phases 1.7/2.3/2.4 в MASTER-PLAN.

### P0/P1: recovery ENJ/STRAX/DASH всё ещё раскачивает WS

28.11: 194 `DATA-STALE`, 133 `DATA-QUARANTINE`, 649 `DATA-WS-RESUBSCRIBE`, 22 operator escalation; ENJ/STRAX/DASH — основные источники. 29.11: 47/31/168 и 3 escalation. Часто depth свежий, kline молчит. Сопровождение external DASH шло с `MONITOR-LAG` 5.0–15.4 с. Требуется per-symbol isolation, bounded retry/backoff, single-flight/cooldown общего reconnect и раздельная свежесть свечей/стакана. Это Phase 1.3 / P0.3a в плане.

### Что нельзя считать закрытым

- **Soak:** предоставленные логи не являются непрерывным ≥24 ч прогоном на замороженной версии; менялись config hash и GPU/backend, отсутствуют build hash, версия формул и resource heartbeat.
- **Entry/post-only:** новых bot входов не было; fill/cancel/partial/reject lifecycle не проверен.
- **SL/TP:** постановка/замена OCO подтверждена, но protective fill → terminal outcome → fees/net R не замкнуты; TP fill не наблюдался.
- **External/manual/kill-switch:** Confirm-подхват и OCO наблюдались, но E1 identity/outcome/replay и запрет re-adoption после close не приняты; kill-switch в окне не срабатывал.
- **Idempotency/restart:** risk-state restore виден; повторное применение terminal fills и external recovery после restart не проверены.
- **LLM:** EngineOnly подтверждён, но Off/VetoOnly/Explainer, prompt/response, KV-reuse и польза Shadow не измерены; отдельный `ai` inference-канал отсутствует.
- **429/liveness:** rate-limit шторм не наблюдался, но fault-injection, heartbeat/watchdog и soak остаются обязательными.
- **Статистическое преимущество:** нет достаточных валидных закрытых outcomes; прибыльность не доказана.

### AI/GPU и безопасность логов

28.11: RX590 GME через Vulkan, оффлоад **23/41**; позднее RTX 3060 стартовал с CPU-попытками, затем Vulkan **40/41**. 29.11: RTX 3060 Vulkan **40/41**, model buffer ~7961 MiB, KV Vulkan ~331.5 MiB. CUDA доступен на RTX, но CUDA-инференс в логах не подтверждён. `ai-native` содержит предупреждение о control-looking token `</s>` при загрузке; это не fatal само по себе, но требует отслеживания. Отдельного inference-канала нет, поэтому latency/prompt/KV-reuse/дегенерат не аудируются. NEWS-RESP 29.11 имел задержку ~18.4 с; задержку news и LLM нужно разделять.

Логи содержат inventory активов и account fingerprint. Перед публикацией/передачей наружу применяйте masking; не добавляйте ключи, личные конфиги, полные account dumps, логи и модели в Git.

### Следующий шаг

1. Закрыть **Blocker 8**: external `myTrades`/identity/outcome/evidence replay/re-adoption.
2. Закрыть **Phase 1.3 / P0.3a**: изоляция ENJ/STRAX/DASH recovery без раскачивания здорового рынка.
3. Добавить **run-шапку и телеметрию**: build/config/formula/gate versions, resource heartbeat, dedup шумных алертов, сбор E1 JSONL/state и `ai` inference-канала.
4. Повторить **замороженный soak ≥24 ч** с fault-injection, затем E1/E0 acceptance; только после этого оценивать edge и Live.

Активный план: [docs/history/MASTER-PLAN.md](docs/history/MASTER-PLAN.md). Исторический движок: [docs/history/PLAN-PROFIT-ENGINE.md](docs/history/PLAN-PROFIT-ENGINE.md).

## Структура репозитория

```text
AITradingSystem.sln / AITradingSystem.slnx
AITradingSystem.Common/      конфигурация, логирование, безопасность
AITradingSystem.Core/        индикаторы, модели, риск-менеджмент
AITradingSystem.Data/        Binance, новости, хранение состояния
AITradingSystem.Services/    AI, анализ, торговый движок, мониторинг
AITradingSystem.UI/          WPF-приложение
AITradingSystem.Tests/       xUnit-тесты
SecretEncryptor/             отдельная утилита шифрования ключей
tools/                       вспомогательные Python-скрипты и отчёты
docs/                        настройка и исторические планы/журналы
```

## Документация

- [Настройка Windows](docs/SETUP-WINDOWS.md)
- [Логирование: каналы, формат, настройки и просмотр](docs/LOGGING.md)
- [Индекс документации](docs/README.md)
- [Единый мастер-план и текущий baseline](docs/history/MASTER-PLAN.md)
- [Исторический план прибыльного движка](docs/history/PLAN-PROFIT-ENGINE.md)
- Исторические планы и журналы лежат в [docs/history/](docs/history/). Они сохранены как контекст разработки и не являются подтверждением текущего состояния сборки или торговой готовности.

## Статус проверки

При подготовке этой редакции выполнялись **чтение docs и предоставленных runtime-логов 2026-11-28/29 (+03:00)**. Изменены только `README.md` и `docs/history/MASTER-PLAN.md`; исходный код не менялся. Компиляция, сборки, тестовые прогоны, GPU-инференс и новые ордера **не выполнялись**. Частичные runtime-подтверждения не означают закрытия всех P0, прохождения soak или торговой готовности.

## Лицензия

Проект распространяется под **PolyForm Noncommercial License 1.0.0** — см. [LICENSE](LICENSE).

Разрешено некоммерческое использование: личное изучение, исследование, тестирование, хобби-проекты, использование некоммерческими организациями и т.п. **Коммерческое использование запрещено** без отдельного разрешения правообладателя.

Это source-available лицензия, а не OSI open-source: ограничение на коммерческое использование делает её несвободной в терминологии Open Source Initiative. Лицензия относится к исходному коду этого репозитория; сторонние NuGet-пакеты, нативные библиотеки и GGUF-модели имеют собственные лицензии.
