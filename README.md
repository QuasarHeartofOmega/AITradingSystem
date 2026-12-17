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

**Текущий runtime-baseline (логи 06–07.12.2026, `logs.7z`):** первый непрерывный soak — **42.8 ч без рестартов** на замороженной версии (build `96e88ef5da6854e7`, RX590/Vulkan 23/41). **Впервые состоялись bot-входы**: 10 `ENGINE-ENTRY` → 3 fill (DOGE/BNB/XRP), OCO/trailing, биржевые SL DOGE/BNB применены к позиции **один раз** (`EXCHANGE-FILL-APPLIED` без повторного MARKET) — путь P0.9/1.5 впервые подтверждён runtime на собственных позициях. Фиксы шага 17 подтверждены: фоновая загрузка модели (5.4 с, цикл не блокируется), `LOOP-HEARTBEAT-MISSING=0`, `-1021=0`, однократный E1-алерт, счётчик `e1_unresolved` в `RECON-SUMMARY`, news-liveness жив, quiet-probe отличает «тихую живую пару» от мёртвого стрима (parked=0). **Приёмка soak не пройдена**: конец окна `unresolved=1 e1_unresolved=3 entries_allowed=False`. Открыты **Blocker 10** (собственные `e1-` entry-ордера распознаны recon как external → фантомные lifecycle → входы заблокированы на 5.2 ч до конца окна) и **Blocker 11-кандидат** (ступень памяти +3.4 ГБ на первом инференсе, шумный `MEMORY-GROWTH`). Shadow: 6/6 инференсов отменены по бюджету — польза модели по-прежнему нулевая. Подробности и открытые блокеры — в [MASTER-PLAN.md](docs/history/MASTER-PLAN.md).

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

> **Статус Blocker 8/9/10 (логи 06–07.12):** фикс Blocker 8 (chunked `myTrades`, каноническая identity, однократное применение биржевого fill, запрет re-adoption) подтверждён runtime ещё на external BTCUSDT 02–04.12. Фиксы Blocker 9 подтверждены новым окном: `E1-OUTCOME-ENTRY-EVIDENCE` однократен (2 строки за 42.8 ч вместо 3001 за 16.7 ч), `e1_unresolved` виден в `RECON-SUMMARY`, legacy BNB-запись разобрана до окна. **Новая регрессия — Blocker 10:** распознавание «свой/чужой» сломано для собственного E1 entry-пути — префикс `e1-` отсутствует в `ReconciliationService.BotClientIdPrefixes`, поэтому все три собственных resting LIMIT_MAKER-входа классифицированы как `EXTERNAL-ORDER`, а orphan-adopt подхватил собственную позицию XRP. Реальных external-покупок в окне 06–07.12 не было — external-путь не упражнялся; fault-injection-приёмка Phase 1.7 остаётся открытой.

### Список символов

`Trading:Symbols=[]` в `appsettings.json` **не означает пустой список**, если рядом есть `symbols.json` с непустым реестром. В предоставленном репозитории `symbols.json` задаёт 12 пар, включая `USDCUSDT` и `FDUSDUSDT`. В логах 06–07.12 активны **7 пар**: `BTTCUSDT,DOGEUSDT,DASHUSDT,XRPUSDT,ENJUSDT,STRAXUSDT,BNBUSDT`. `FLRUSDT` исключён как `exchange_not_trading`; BTC/ETH используются как benchmark, USDC/FDUSD исключены из трендовых входов. Молчание kline у ENJ/STRAX/DASH больше не карантинит здоровые «тихие» пары: REST-проба (`DATA-KLINE-PROBE`, 1410 проверок за окно) подтверждает вердикт `quiet-no-trades` — свеча не меняется, потому что на неликвидной Demo-паре нет сделок; park/эскалации за окно — ноль. Фактический список всегда определяется эффективным конфигом и доступностью окружения.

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

## Runtime-аудит: логи 06–07.12.2026 (`logs.7z`)

**Дата редакции:** 2026-12-17. Этот раздел заменяет прежний README-baseline 02–04.12; исторические аудиты 26.11–04.12 сохранены в [docs/history/MASTER-PLAN.md](docs/history/MASTER-PLAN.md) (§1a/§1b).

Источники: `logs.7z` — `trading/trades/exchange/ai/ai-native/news-20261206/07.log` (11 файлов). Время в логах — **+03:00**. E1 JSONL и `data/state` не предоставлены (`tools/collect_soak.py` не использован); соответствие бинарников checkout подтверждается только шапкой `build=96e88ef5da6854e7` (`1.0.0+653ed008…`).

### Что подтверждено

| Область | Факт |
|---|---|
| Режим | Binance Demo + REAL ORDERS, не бумажная симуляция; `ai_role=Shadow`, `allow_short=false`, `market_entry=false` |
| Окно | Один непрерывный прогон 06.12 02:12 → 07.12 21:02 (**42.84 ч**, pid 16020), максимальный разрыв 60 с, рестартов нет, два пересечения 00:00 UTC — **критерий ≥24 ч выполнен впервые**; цель 48–72 ч не достигнута |
| Заморозка | build/config hash (`96e88ef5da6854e7` / `8a04d5432206dc9d`), `formulas=indicators=2`, RX590 GME/Vulkan 23/41, ctx 4096 — постоянны |
| Входы | **Первые bot-входы**: 10 `ENGINE-ENTRY` → 3 fill (DOGE/BNB/XRP 07.12 08:01–08:22); STRAX ×6 решений без fill; `ORDER-FILL-TIMEOUT` ×1 (первая попытка XRP) |
| Защита | Биржевые SL DOGE/BNB → однократный `EXCHANGE-FILL-APPLIED`, без повторного MARKET, dust-остатки отделены — путь P0.9/1.5 подтверждён на собственных позициях |
| Символы | 7 активных пар; quiet-probe `quiet-no-trades` работает: `PARKED=0`, `QUARANTINE-ESCALATED=0`, `MONITOR-LAG=0` |
| Фиксы шага 17 | Фоновая загрузка модели 5.4 с, `MEMORY-BASELINE-RESET`, `LOOP-HEARTBEAT-MISSING=0`, `-1021=0`, однократный E1-алерт, `e1_unresolved` в summary, news-liveness `alive=True` |
| User-data | `410 POST /userDataStream` ×2 (было 410 за 3 ч 26.11) → polling fallback; recon каждые 20 с |
| Реконсиляция | `RECON-FAIL=0`, `E1-EVIDENCE-DEFERRED=0`; **но** конец окна `unresolved=1 e1_unresolved=3 entries_allowed=False` — Blocker 10 |
| Ошибки биржи | `429/-1003/-1021/-1127/-2010/-2011` — ноль за окно; weight ≤ ~1500/6000 |
| Отклонения от протокола | `soak_mode=false` (ротация 50 МБ/30 вместо soak-бюджета), запуск из `bin\Debug`, E1 JSONL/state не собраны, плановый fault-injection не проводился |

Счётчики — **сырые строки trading**, если не указано иное. `trading` и `trades` пересекаются и не суммируются. `repeats` нельзя использовать как независимые торговые наблюдения.

### Счётчики (trading, сырые строки за 42.8 ч)

| Класс | Значение |
|---|---:|
| DECISION / PRE-SCORE / HOLD (OUTCOME) | 7465 / 3965 / 3958 |
| ENGINE-ENTRY → fills / ORDER-FILL-TIMEOUT | 10 → 3 / 1 |
| E1-OUTCOME-ENTRY-EVIDENCE | 2 |
| DATA-STALE / QUARANTINE / WS-RESUBSCRIBE | 534 / 30 / 450 |
| WS-DOWN / WS-UP / RECONNECT / BUDGET-EXHAUSTED | 47 / 47 / 45 / 1 |
| DATA-KLINE-PROBE / PARKED / QUARANTINE-ESCALATED | 1410 / 0 / 0 |
| MEMORY-GROWTH | 494 |
| WIDE-SPREAD | 858 |
| EXECUTION-STATE-BLOCKED / E1-OUTCOME-ESTIMATE | 1506 / 750 |
| RECON-FAIL / MONITOR-LAG / LOOP-HEARTBEAT-MISSING | 0 / 0 / 0 |
| LOOP-STALL | 2 |
| AI-INFERENCE / inference_samples | 6 / 0 |
| WRN всего / ERR всего | 6522 / 11 |

### Первые bot-lifecycle (07.12)

| Symbol | Entry | Exit | Итог |
|---|---|---|---|
| DOGE 18078 @0.04966 | 08:01:24, OCO + trailing | Биржевой SL 08:51, 18061 @0.04964971 | pnl −17.94, fee 17.76; однократный fill applied, остаток 0.115 dust |
| BNB 2.363 @464.72 | 08:15:48 | Биржевой SL 08:43, 2.361 @461.04088522 | pnl −9.68, fee 0.99; однократный fill applied, остаток 0.00022775 dust |
| XRP 1401 @0.7838 | 08:22:05 (вторая попытка), OCO 1399.5 | 09:11 `NoExchangeProtection`; 15:48 операторский Manual IOC 1399.5 @0.7883 | pnl +3.79, fee 2.50, остаток 0.099 < minQty; **E1 unresolved** (Blocker 10) |

Human OUTCOME не является validated net R: E1 JSONL для сверки fees/net R не предоставлен. TP-ветка, kill-switch, 429, рестарт с открытой позицией не упражнялись.

### Blocker 10: собственные ордера распознаны как external → фантомные lifecycle и вечный entry-freeze

Все три собственных resting LIMIT_MAKER-входа классифицированы recon как `EXTERNAL-ORDER … поставлен не ботом`: DOGE `e1-6c086440…` (08:01:00 — через 19 с после `ACCEPTED id=2580172892`), BNB `e1-4f807d1b…` (08:15:40), XRP `e1-ba22beb4…` (08:17:00–40). `e1_unresolved` растёт 0→1→2→3 ровно в эти минуты — три фантомных external lifecycle, которые не замыкаются собственными fills.

Причина, согласующаяся с кодом: `ReconciliationService.BotClientIdPrefixes = { mkt-, ent-, cls-, oco-, sl-, tp- }` (`ReconciliationService.cs:160`) **не содержит `e1-`**, который E1 entry-path использует для clientOrderId; соседний `EntryPrefixes` (`:161`) — тоже. У XRP дополнительно: `EXEC-INTENT-NOT-FOUND` (08:16:43) по ордеру, который ещё жил на бирже; после fill второй попытки — `RECON-ADOPT` собственной позиции (08:22:06.070, qty=1401 — полный fill вместо sellable 1399.599) через 3 мс после записи `PROTECTION` движком, с немедленной отменой/перестановкой OCO; 09:11 — `NoExchangeProtection`.

Операторский Manual close 15:48 закрыл 1399.5, но outcome попал в lifecycle `5cf534fb…` без биржевого entry-evidence: `dust=1399.4873` при реальном остатке 0.099 — **расчёт dust неверен**. Итог: `EXECUTION-STATE-BLOCKED` (`e1:entry-evidence-gap` + `unknown-order-or-position-state:1`) с 15:48 до конца окна — **входы заблокированы 5.2 ч**; dedup эскалирует до repeats=552, но сам блок не разрешается. Первый `execution-state` блок появился ещё в 08:43:36, сразу после SL BNB.

Требования к фиксу (п. 12 ближайшего порядка): единый источник распознавания собственных ордеров (префиксы включая `e1-` + intent-журнал + `BotOrderIds`), bounded retry для `EXEC-INTENT-NOT-FOUND`, guard гонки orphan-adopt во время entry/OCO-wiring (объём — sellable), замыкание фантомных lifecycle, исправление расчёта dust, операторский путь снятия entry-freeze. Детали — Blocker 10 в мастер-плане.

### Blocker 11 (кандидат): ступень памяти на первом инференсе

Working set 5581 МБ (06.12 21:20) → **8967 МБ (21:30)** — ступень **+3.4 ГБ точно на первом Shadow-инференсе** (21:24, 48.6 с, cancelled); далее плато 8.9–9.5 ГБ, последние ~20 ч ≈ +15 МБ/ч. GC heap +318 МБ, private +496 МБ — рост вне управляемой кучи (KV/compute-буферы llama.cpp?). Это **не монотонная утечка**, но ступень не атрибутирована и не заложена в бюджет машины; 494 алерта `MEMORY-GROWTH` (пиковые оконные тренды до 169 МБ/ч при пороге 150) не отличают разовую ступень от утечки и не дедуплицируются. Нужны: атрибуция аллокаций, baseline-reset после первого инференса, dedup/эскалация алерта.

### Shadow/LLM: цена уплачена, польза нулевая

6/6 инференсов `cancelled`, `generation_ms=0`: STRAX ×3 (48.6 / 11.1 / 10.7 с), DOGE/BNB/XRP по одному (~10.7–10.9 с). Бюджет ~10 с не покрывает генерацию 14B Q4 на RX590 — verdict не получен ни разу. `inference_samples=0` → перцентили p50/p90/p99 в heartbeat нулевые, алерт `INFERENCE-P90-HIGH` слеп. Ресурсная цена уплачена полностью (baseline ~6.3 ГБ + ступень 3.4 ГБ). Решение по роли (бюджет ≥ фактической генерации / модель меньше / периодический shadow-прогон / Off по дефолт) — п. 15 порядка. Предупреждение llama.cpp ≥ b9892 (fix #24812, RX590) сохраняется.

### Что нельзя считать закрытым

- **Soak-приёмка (п. 11): FAIL** — `unresolved=1` и `e1_unresolved=3` на конце окна, память не плоская (ступень), Shadow-польза 0, fees/net R по JSONL не сверены. Непрерывность ≥24 ч и заморозка — выполнены; цель 48–72 ч, плановый fault-injection 2–4 ч и полные артефакты (`tools/collect_soak.py`, `SoakMode=true`) — нет.
- **Entry/post-only:** первые maker-fill состоялись, но partial fill, post-only reject (`-2010`), cancel race не наблюдались; метрики `time_to_fill`/`fill_ratio`/`cancel_rate` не собираются; причины 6 STRAX-входов без fill не разобраны.
- **SL/TP:** биржевой SL → однократное применение подтверждено на собственных позициях; TP fill не наблюдался; E1 net R не сверен с JSONL.
- **External-путь:** реальных external-покупок в окне не было; сценарии Blocker 8 (lookback >24 ч, stale balance, concurrent reconcile) не упражнялись.
- **LLM:** Off/VetoOnly/Explainer, prompt/response, KV-reuse, дегенерат и польза Shadow не измерены; отменённые инференсы невидимы для телеметрии.
- **Kill-switch/429/рестарт с позицией/дрейф часов:** в окне не срабатывали; обязательны отдельными fault-injection сессиями.
- **Статистическое преимущество:** 3 закрытых lifecycle (2 SL-минуса, 1 manual-плюс) — недостаточная выборка; прибыльность не доказана.

### Безопасность логов

Логи содержат inventory активов и account fingerprint. Перед публикацией/передачей наружу применяйте masking; не добавляйте ключи, личные конфиги, полные account dumps, логи и модели в Git.

### Следующий шаг

1. **Фиксы Blocker 10/11 (п. 12 порядка):** единое распознавание собственных ордеров (`e1-` в обоих массивах префиксов + intent-журнал + `BotOrderIds`), гонки `EXEC-INTENT-NOT-FOUND`/orphan-adopt, замыкание фантомных lifecycle, расчёт dust, снятие вечного entry-freeze; атрибуция ступени памяти + baseline-reset/dedup `MEMORY-GROWTH`; телеметрия отменённых инференсов. Регрессионные юнит-тесты.
2. **Повторный soak 48–72 ч** на замороженной версии: `SoakMode=true`, артефакты строго `tools/collect_soak.py` (E1 JSONL/`data/state` обязательны), плановый fault-injection 2–4 ч (сценарии Blocker 8/10: resting own entry дольше интервала recon, external Confirm adopt, рестарт с позицией, дрейф часов ±2 с, гонка OCO, dust, 429, ручное вмешательство).
3. **Анализ soak → E1/E0 acceptance:** `unresolved=0` **и** `e1_unresolved=0`, один terminal outcome, validated fees/net R по JSONL, память плоская после первого инференса. Только затем formal close Phase 2/3.
4. **Решение по Shadow** (цена/польза) и далее статистика/EdgeGate; Live запрещён до закрытого E0 и подтверждённого edge.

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

При подготовке этой редакции выполнялись **чтение docs и сверка runtime-логов `logs.7z` 2026-12-06/07 (+03:00)** с аудитом шага 18 мастер-плана: непрерывность по timestamp trading-канала, счётчики по классам, хронология Blocker 10 (EXTERNAL-ORDER/RECON-ADOPT/EXEC-INTENT-NOT-FOUND/entry-freeze), однократность `EXCHANGE-FILL-APPLIED`, ступень памяти по `RESOURCE-HEARTBEAT`, 6/6 отменённых инференсов, quiet-probe/news-liveness; точечное чтение кода (`ReconciliationService.cs:160–161`). Все ключевые счётчики шага 18 подтверждены; исправлен один — `MEMORY-GROWTH` 494, а не 988 (988 — ошибочная сумма trading+trades, trades зеркалит алерты байт-в-байт). Изменены только `README.md` и `docs/history/MASTER-PLAN.md` (счётчик + примечания); исходный код не менялся. Компиляция, сборки, тестовые прогоны, GPU-инференс и новые ордера **не выполнялись**. Частичные runtime-подтверждения не означают закрытия всех P0, прохождения soak-приёмки или торговой готовности.

## Лицензия

Проект распространяется под **PolyForm Noncommercial License 1.0.0** — см. [LICENSE](LICENSE).

Разрешено некоммерческое использование: личное изучение, исследование, тестирование, хобби-проекты, использование некоммерческими организациями и т.п. **Коммерческое использование запрещено** без отдельного разрешения правообладателя.

Это source-available лицензия, а не OSI open-source: ограничение на коммерческое использование делает её несвободной в терминологии Open Source Initiative. Лицензия относится к исходному коду этого репозитория; сторонние NuGet-пакеты, нативные библиотеки и GGUF-модели имеют собственные лицензии.
