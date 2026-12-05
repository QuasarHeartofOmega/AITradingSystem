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

**Текущий runtime-baseline (логи 02–04.12.2026, `logs.zip`):** решения имеют `source=EngineOnly`, LLM настроена как `Shadow`; модель загружается (Vulkan, оффлоад 23/41 на RX590), но за всё окно **ноль инференсов** (`inference_samples=0`, канал `ai` без `AI-INFERENCE`) — кандидатов на вход не было, все prior ≤ 0.46 при пороге 0.55. Новых bot entry fills нет. External BTCUSDT подхвачен в `Confirm` с `basis=mytrades-vwap` (chunked `myTrades` сработал, `-1127` нет), защищён OCO/trailing; биржевой SL исполнился, пока приложение было офлайн, после рестарта fill применён один раз, повторный подхват того же объёма заблокирован. Это первое runtime-подтверждение фикса Blocker 8, но E1 JSONL не предоставлен. Телеметрия шага 15 (RUN-HEADER/RESOURCE-HEARTBEAT/dedup/park) подтверждена логами. Открыто: legacy BNB lifecycle навсегда unresolved и спамит `E1-OUTCOME-ENTRY-EVIDENCE` (~3000 строк), загрузка модели блокирует первый цикл (~2.5 мин, `LOOP-HEARTBEAT-MISSING`), `MEMORY-GROWTH` ложно срабатывает на прогреве. Подробности и открытые блокеры — в [MASTER-PLAN.md](docs/history/MASTER-PLAN.md).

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

> **Статус Blocker 8 (логи 02–04.12):** chunked `myTrades` ≤24 ч подтверждён runtime — external BTCUSDT 0.00832 подхвачен с `basis=mytrades-vwap`, каноническая identity `external:{lifecycle}` без double prefix, `-1127` в логах нет. Биржевой SL закрыл позицию, пока приложение было офлайн; после рестарта `EXCHANGE-FILL-APPLIED` применён один раз без повторного MARKET, `EXTERNAL-TERMINAL-CLOSE` заблокировал повторный детект того же объёма. Human OUTCOME: pnl −16.69 USDT (−3.23 %), fee 0.4848; E1 JSONL для сверки ledger-статуса не предоставлен. **Остаток (Blocker 9):** legacy BNB lifecycle (`7e5d3ba8…`, вход старше lookback) остаётся unresolved навсегда и повторяет `E1-OUTCOME-ENTRY-EVIDENCE` на каждом круге recon (~3000 строк за окно); `RECON-SUMMARY unresolved=0` его не показывает. Нужны ручной разбор/архивация таких записей и отдельный счётчик E1-unresolved.

### Список символов

`Trading:Symbols=[]` в `appsettings.json` **не означает пустой список**, если рядом есть `symbols.json` с непустым реестром. В предоставленном репозитории `symbols.json` задаёт 12 пар, включая `USDCUSDT` и `FDUSDUSDT`. В логах 02–04.12 активны **7 пар**: `BTTCUSDT,DOGEUSDT,DASHUSDT,XRPUSDT,ENJUSDT,STRAXUSDT,BNBUSDT`. `FLRUSDT` исключён как `exchange_not_trading`; BTC/ETH используются как benchmark, USDC/FDUSD исключены из трендовых входов. Прежний baseline «5 пар, BTTC/STRAX отключены» к этим логам не относится. Фактический список всегда определяется эффективным конфигом и доступностью окружения.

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

## Runtime-аудит: логи 02–04.12.2026 (`logs.zip`)

**Дата редакции:** 2026-12-05. Этот раздел заменяет прежний README-baseline 28–29.11; исторические аудиты 26–29.11 сохранены в [docs/history/MASTER-PLAN.md](docs/history/MASTER-PLAN.md).

Источники: `logs.zip` из репозитория — `trading/trades/exchange/ai/ai-native/news-20261202/03/04.log` (18 файлов, ~25 МБ). Время в логах — **+03:00**. E1 JSONL/state-файлы не предоставлены; соответствие бинарников checkout подтверждается только шапкой `build=f524c06e1d3ac6c2` (`1.0.0+3a1bf6bee…`).

### Что подтверждено

| Область | Факт |
|---|---|
| Режим | Binance Demo + REAL ORDERS, не бумажная симуляция; `ai_role=Shadow`, `allow_short=false`, `market_entry=false` |
| Окно | 3 прогона: 02.12 19:47 → 03.12 01:53 (~6.1 ч); 03.12 21:31–22:46 (~1.3 ч); 04.12 00:17–09:37 (~9.3 ч). Суммарно ~16.7 ч, максимум непрерывно ~9.3 ч — **не ≥24 ч soak** |
| Заморозка | build/config hash (`f524c06e1d3ac6c2` / `41fad39b8927728c`), `formulas=indicators=2`, GPU/backend (RX590 Vulkan 23/41) одинаковы во всех прогонах |
| Телеметрия | `RUN-HEADER` во всех каналах, `RESOURCE-HEARTBEAT` 60 с, dedup `repeats/escalation`, алерты `MEMORY-GROWTH`/`LOOP-HEARTBEAT-MISSING` сработали — шаг 15 подтверждён runtime |
| Символы | 7 активных пар; `FLRUSDT` снова `exchange_not_trading`; причины исключений в `SYMBOL-UNIVERSE` |
| Движок | EngineOnly; все `ENGINE-SIGNAL action=Hold` (max prior 0.46 < 0.55); новых bot entry fills и кандидатов нет |
| LLM | Модель загружена (Qwen3-14B Q4_K_M, ctx 4096, KV F16, 23/41 слоёв), но `inference_samples=0`, `AI-INFERENCE=0` за всё окно — Shadow ни разу не вызывался |
| External | BTCUSDT 0.00832: Confirm-подхват `basis=mytrades-vwap`, каноническая `external:{lifecycle}` identity, OCO + trailing приняты; `-1127` нет |
| Защита офлайн | Биржевой SL (order `88071860322`, exit 58274.24) исполнился, пока приложение было выключено; после рестарта `EXCHANGE-FILL-APPLIED` один раз, без повторного MARKET; `EXTERNAL-TERMINAL-CLOSE` заблокировал re-adoption |
| User-data | `410 POST /userDataStream` каждый старт → polling fallback; recon каждые 20 с |
| Реконсиляция | `RECON-FAIL`: 0/0/1 (04.12 `-1021`); `LedgerConflict`/concurrent enumeration/`E1-EVIDENCE-DEFERRED` не наблюдались |
| Данные | ENJ/STRAX/DASH stale-kline churn продолжается; park/resume/budget работают (см. ниже) |
| Риск | equity 10003.47 → 9992.79 → 9994.64 (Demo); `valuation_complete=True`; BTC SL −16.69 USDT реализован 03.12 |
| Ошибки биржи | `-1021` ×2 (04.12 04:58) с resync и восстановлением за ~1 мин; `exchangeInfo` HTTP-FAILED attempts=4 на старте 04.12; `429/-1003/-1127/-2010/-2011` нет |

Счётчики — **сырые строки**, если не указано иное. `trading` и `trades` пересекаются и не суммируются. `repeats` нельзя использовать как независимые торговые наблюдения.

### Счётчики по дням (trading, сырые строки)

| Класс | 02.12 | 03.12 | 04.12 |
|---|---:|---:|---:|
| DECISION (PRE-SCORE/ENGINE-SIGNAL/др.) | 865 | 708 | 1905 |
| E1-OUTCOME-ENTRY-EVIDENCE | 759 | 565 | 1677 |
| DATA-STALE / QUARANTINE / RESUBSCRIBE | 120 / 70 / 349 | 67 / 31 / 157 | 132 / 70 / 318 |
| DATA-WS-RECONNECT / BUDGET-EXHAUSTED | 24 / 33 | 19 / 17 | 38 / 33 |
| QUARANTINE-ESCALATED / PARKED / RESUMED | 10 / 2 / 1 | 4 / 0 / 0 | 7 / 2 / 0 |
| MEMORY-GROWTH / WIDE-SPREAD / EXTERNAL-DUST | 28 / 11 / 10 | 39 / 13 / 9 | 53 / 24 / 15 |
| RECON-FAIL | 0 | 0 | 1 |
| WRN всего / ERR всего | 1914 / 12 | 1170 / 4 | 2879 / 10 |

### Blocker 8: фикс подтверждён runtime, остаток — legacy unresolved (Blocker 9)

External BTCUSDT — первый сквозной сценарий с достоверным входом: chunked `myTrades` дал `mytrades-vwap` без `-1127`, identity каноническая, OCO/trailing приняты, биржевой SL сработал офлайн, fill применён один раз после рестарта, повторный подхват заблокирован. Human OUTCOME: pnl −16.69 (−3.23 %), fee 0.4848. E1 JSONL не предоставлен — ledger-статус (Closed, fees, net R) не сверен.

**Blocker 9 (новый):** legacy BNB lifecycle `7e5d3ba8…` (entry_qty 1.923, exit_qty 1.921, вход старше 72-ч lookback) не может быть подтверждён историей и остаётся `Unresolved` навсегда. `E1-OUTCOME-ENTRY-EVIDENCE` повторяется на каждом круге recon — 3001 сырая строка за окно, доминирующий источник WRN-спама. Входы он не блокирует (позиция уже закрыта — так задумано), но `RECON-SUMMARY unresolved=0` его не видит: soak-критерий «unresolved=0» вводит в заблуждение. Нужны: однократный алерт на lifecycle, ручной разбор (`basis=manual`) или архивация, отдельный счётчик E1-unresolved в summary/отчёте soak.

### P0.3a: park/resume/budget подтверждены, причина молчания kline — нет

`DATA-QUARANTINE-ESCALATED` несёт `quarantined_total_s`/`next=park-after-2-more`; `DATA-SYMBOL-PARKED`: ENJ 02.12 21:09, STRAX 02.12 23:16, STRAX 04.12 01:26, ENJ 04.12 06:34; операторский `DATA-SYMBOL-RESUMED` ENJ 02.12 21:19 с `entries_allowed=False` до live-подтверждения; бюджет reconnect 6/6 исчерпывается в карантин, а не в разрыв сокета. Но ENJ/STRAX/DASH молчат все три дня: kline silent при свежем depth, `DATA-RECOVERY-REJECTED stale-history`. Гипотеза для проверки: на неликвидных Demo-парах 15m-свеча легитимно не обновляется без сделок, и порог свежести 30 с карантинит здоровые «тихие» пары — нужна проверка REST-пробой и политика свежести по ожидаемой частоте обновлений, а не только по возрасту тика.

### Телеметрия: что сработало и что шумит

- **MEMORY-GROWTH — ложные срабатывания на прогреве:** 634.6 МБ/ч (02.12), 28692.3 МБ/ч (03.12, артефакт окна после рестарта), 254.8 МБ/ч при working set 248 МБ (04.12) — все эпизоды во время загрузки модели. Стационарный тренд 7.3 и −35.2 МБ/ч при WS ~6.2–6.4 ГБ (17 слоёв на CPU) — утечки не видно. Нужен сброс baseline после загрузки модели/исключение прогрева.
- **LOOP-HEARTBEAT-MISSING 04.12 00:20:** engine-start 00:17:39, загрузка модели 00:18:48–00:20:05 (77 с; 03.12 — 78 с) блокирует первую итерацию цикла; алерт сработал штатно, цикл восстановился сам. Загрузку модели нужно увести из первого цикла или дать watchdog warmup-grace. `loop_max_ms` 14228 (04.12) / 6929 (03.12) — фаза не атрибутирована.
- **`-1021` дважды за 9 с:** resync в 04:58:14 (`offset_ms=-20`), но запрос в 04:58:23 снова «1000ms ahead» → `RECON-FAIL` → `EXECUTION-STATE-BLOCKED` ~1 мин. Проверить, что все request-пути используют свежий offset, и делать resync+retry до фейла recon.
- **News-канал пуст:** только RUN-HEADER, ноль news-активности за 3 дня при `cv=True` — живость news-пайплайна не подтверждена.
- **Dedup работает:** `WIDE-SPREAD` (BTTC до 3.28 %), `EXTERNAL-DUST`, `DATA-STREAM-DIAG` идут с `repeats/escalation`; E1-алерты не подавляются by design — отсюда спам Blocker 9.

### Что нельзя считать закрытым

- **Soak:** ~16.7 ч суммарно в 3 прогонах с паузами (03.12 01:53→21:31 офлайн ~19.6 ч); версия заморожена, но непрерывности ≥24 ч нет.
- **Entry/post-only:** bot-входов не было; fill/cancel/partial/reject lifecycle не проверен.
- **SL/TP:** биржевой SL → terminal fill → однократное применение подтверждены на external BTC; TP fill не наблюдался; E1 net R не сверен с JSONL.
- **LLM:** Shadow загружен, но ни одного инференса; Off/VetoOnly/Explainer, prompt/response, KV-reuse, дегенерат и польза Shadow не измерены. Предупреждение llama.cpp ≥ b9892 (fix #24812, RX590) и control-looking token `</s>` при загрузке сохраняются.
- **Kill-switch/429/fault-injection:** в окне не срабатывали; обязательны отдельными сессиями.
- **Статистическое преимущество:** валидных закрытых bot-outcomes нет; прибыльность не доказана.

### Безопасность логов

Логи содержат inventory активов и account fingerprint. Перед публикацией/передачей наружу применяйте masking; не добавляйте ключи, личные конфиги, полные account dumps, логи и модели в Git.

### Следующий шаг

1. Закрыть **Blocker 9**: однократный алерт + ручной разбор/архивация legacy unresolved lifecycle; E1-unresolved в `RECON-SUMMARY`/отчёте soak.
2. Убрать артефакты прогрева: warmup-grace для `LOOP-HEARTBEAT-MISSING`/`MEMORY-GROWTH`, фоновая загрузка модели, resync+retry на `-1021`.
3. Проверить причину молчания kline ENJ/STRAX/DASH (REST-проба, политика свежести для тихих пар).
4. Повторить **непрерывный soak ≥24 ч** на замороженной версии с fault-injection и сбором E1 JSONL (`tools/collect_soak.py`), затем E1/E0 acceptance; только после этого оценивать edge и Live.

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

При подготовке этой редакции выполнялись **чтение docs и анализ runtime-логов `logs.zip` 2026-12-02/04 (+03:00)**: подсчёт событий по классам, проверка непрерывности по `RESOURCE-HEARTBEAT`, сверка build/config hash, разбор external BTC/BNB lifecycle, park/resume и инцидента `-1021`; точечное чтение кода (`E1Runtime`, `ReconciliationService`) для объяснения freeze/unresolved-семантики. Изменены только `README.md` и `docs/history/MASTER-PLAN.md`; исходный код не менялся. Компиляция, сборки, тестовые прогоны, GPU-инференс и новые ордера **не выполнялись**. Частичные runtime-подтверждения не означают закрытия всех P0, прохождения soak или торговой готовности.

## Лицензия

Проект распространяется под **PolyForm Noncommercial License 1.0.0** — см. [LICENSE](LICENSE).

Разрешено некоммерческое использование: личное изучение, исследование, тестирование, хобби-проекты, использование некоммерческими организациями и т.п. **Коммерческое использование запрещено** без отдельного разрешения правообладателя.

Это source-available лицензия, а не OSI open-source: ограничение на коммерческое использование делает её несвободной в терминологии Open Source Initiative. Лицензия относится к исходному коду этого репозитория; сторонние NuGet-пакеты, нативные библиотеки и GGUF-модели имеют собственные лицензии.
