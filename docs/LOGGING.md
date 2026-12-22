# Логирование AITradingSystem

Документ описывает текущий контракт вывода после аудита `docs/history/LOGGING-PLAN.md`.
Исторические логи и старый формат `ИТОГ`/`AI BACKEND` относятся к прежнему baseline и не являются примерами текущего формата.

## Карта каналов

| Канал | Файл | Содержимое |
|---|---|---|
| `system` | `trading-*.log` | Жизненный цикл приложения, инфраструктура, ошибки без явного канала. Общий лог также принимает недиагностические события других каналов, если они не исключены настройкой. |
| `trade` | `trades-*.log` | Решения, финальные исходы, ордера, позиции, риск, kill-switch, реконсиляция, роль LLM. |
| `exchange` | `exchange-*.log` | REST/WS Binance: запросы, ответы, сводки тел, вес лимитов, ошибки API, баланс. |
| `ai` | `ai-*.log` | `AI-INFERENCE` (одна строка на запрос, всегда), PROMPT / THINKING / RESPONSE / GENERATION / PARSED-SIGNAL, загрузка модели и ошибки инференса. |
| `ai-native` | `ai-native-*.log` | Сырой вывод llama.cpp/ggml. Только этот файл; не попадает в консоль и общий лог. |
| `news` | `news-*.log` | Новостные запросы, ответы, пропуски провайдеров и контекст для модели. |

`SeparateChannelFiles=false` оставляет общий `trading-*.log` и `trades-*.log`; отдельные диагностические файлы не создаются.
В этом режиме `ExcludeDiagnosticsFromMainLog` не применяется к общему логу, иначе диагностика потерялась бы полностью.
`ai-native` остаётся тихим каналом и не выводится в консоль/общий лог.

## Формат строки

Все файловые приёмники используют `UnifiedLogFormatter`:

```text
yyyy-MM-dd HH:mm:ss.fff zzz [LVL] [канал] Источник: EVENT-CODE key=value — расшифровка
```

- Время с таймзоной во всех файлах; консоль использует короткое время без даты/зоны и без источника.
- Уровень: `VRB`, `DBG`, `INF`, `WRN`, `ERR`, `FTL`.
- Источник печатается только при наличии `SourceContext`; пустого поля и двойных пробелов нет.
- Числа рендерятся в инвариантной культуре: десятичная точка, независимо от локали Windows.
- Многострочные блоки и исключения получают отступ 4 пробела.
- Поля — `snake_case`; код события — `UPPER-KEBAB`. Русская расшифровка идёт после `—`.
- Повторы подавляются по ключу состояния; при возврате после паузы добавляется `repeats=N`.

Примеры:

```text
2026-11-26 14:16:47.338 +03:00 [INF] [trade] OUTCOME symbol=BTCUSDT verdict=ОТКАЗ stage=market-data repeats=12 — awaiting-live-tick
2026-11-26 14:16:48.001 +03:00 [DBG] [exchange] HTTP-RESP GET /api/v3/klines?symbol=BTCUSDT&interval=1m status=200 elapsed_ms=84 weight=31/6000 candles=500 last_close=97123.45 closed=true
2026-11-26 14:16:49.120 +03:00 [INF] [ai] AI-SIGNAL symbol=BTCUSDT action=Hold confidence=0.50 elapsed_ms=47250 meta=model=qwen.gguf, backend=Vulkan, prompt_tokens=1200, generated_tokens=96 — мнение модели, не ордер. reason=...
```

## Уровни

| Уровень | Назначение |
|---|---|
| `Verbose` | GET-запросы биржи до ответа; глубокая трассировка. |
| `Debug` | Диагностика каналов: HTTP-ответы, промпты/ответы/счётчики AI, нативный llama.cpp, новостные блоки. |
| `Information` | Штатные решения, ожидания, открытия/закрытия, сигналы модели, сводки риска и реконсиляции. |
| `Warning` | Реальные отказы и деградации: потеря защиты, устаревшие данные, ошибки API/сети, поздний veto, неудачная реконсиляция. |
| `Error` | Ошибки исполнения/инференса/сопровождения, требующие разбора. |
| `Fatal` | Kill-switch и состояния, требующие немедленного вмешательства оператора. |

Ожидаемый прогрев, ожидание живого тика, cooldown и штатный отказ входа — не `Warning`.
Уровень файла канала задаётся `DiagnosticsLevel` для `ai`/`exchange`/`news`/`ai-native`;
`trades` использует максимум из `MinimumLevel` и `Information`.

## Настройки

Секция `Logging` в `AITradingSystem.UI/appsettings.json` и значения по умолчанию `LoggingConfig` совпадают:

| Ключ | По умолчанию | Смысл |
|---|---:|---|
| `MinimumLevel` | `Information` | Уровень общего лога и консоли. |
| `DiagnosticsLevel` | `Debug` | Уровень диагностических файлов каналов. |
| `LogPath` | `logs` | Каталог относительно папки запуска. |
| `WriteToConsole` / `WriteToFile` | `true` | Приёмники. |
| `SeparateChannelFiles` | `true` | Отдельные файлы каналов. |
| `ExcludeDiagnosticsFromMainLog` | `true` | Не дублировать диагностику в общий лог при включённом разделении. |
| `HttpBodyMode` | `Summary` | `Summary` — выжимка; `Full` — тело с обрезкой; `Off` — только размер. |
| `LogHttpBodies` | `true` | Совместимость: `false` принудительно даёт режим `Off`. |
| `LogHttpTraffic` | `true` | REST-запросы/ответы биржи. |
| `LogPrompts` / `LogAiResponses` / `LogThinking` | `true` | Блоки AI-канала. |
| `LogNativeAiOutput` | `true` | Отдельный нативный лог llama.cpp/ggml. |
| `LogNews` | `true` | Новостной канал. |
| `MaxTextLength` | `8000` | Обрезка одного текстового блока; `0` — без обрезки. |
| `MaskSecrets` | `true` | Маскирование подписей, ключей, токенов и listenKey в URL/JSON/заголовках/блоках. |
| `StateHeartbeatSeconds` | `300` | Повтор неизменившегося состояния со счётчиком `repeats`; `0` — только изменения; `-1` — без подавления. |
| `MaxFileSizeMb` | `50` | Размерный предел одного файла (кроме `exchange`). |
| `RetainedFileCount` | `30` | Число хранимых файлов на приёмник, включая суточные и размерные роли. |
| `ExchangeMaxFileSizeMb` | `100` | Отдельный бюджет канала `exchange`: при `LogHttpTraffic` он растёт быстрее всех. |
| `ExchangeRetainedFileCount` | `30` | Число файлов `exchange`. |
| `SoakMode` | `false` | Поднимает ротацию до soak-минимума: файл ≥100 МБ / ≥48 файлов, `exchange` ≥200 МБ / ≥60 файлов. Большие значения оператора сохраняются. |
| `AlertEscalationBaseSeconds` | `60` | Первый интервал повтора неизменившегося шумного алерта. |
| `AlertEscalationMaxSeconds` | `3600` | Потолок интервала повтора (дальше — раз в час). |

Телеметрия ресурсов живёт в секции `Trading` (значения по умолчанию `TradingConfig`):

| Ключ | По умолчанию | Смысл |
|---|---:|---|
| `ResourceHeartbeatSeconds` | `60` | Период `RESOURCE-HEARTBEAT`; `0` — выключить. |
| `LoopHeartbeatStallSeconds` | `180` | Порог простоя итераций цикла при работающем движке → `LOOP-HEARTBEAT-MISSING`. |
| `MemoryGrowthAlertMbPerHour` | `150` | Порог тренда working set → `MEMORY-GROWTH`; `0` — не алертить. |
| `InferenceP90AlertMs` | `0` | Порог p90 latency инференса → `INFERENCE-P90-HIGH`; `0` — только метрика. |

`AI:NativeLogLevel` отдельно управляет порогом перехвата нативного вывода llama.cpp (`Off|Error|Warn|Info|Debug`).
`Logging:LogNativeAiOutput=false` отключает запись уже перехваченных строк в `ai-native`.

### Приватность и объём

- Полные тела `/account`, `/ticker/price`, `/klines` по умолчанию не пишутся; вместо них — сводка.
- Промпты, ответы и thinking могут содержать чувствительный контекст. Для публичного обмена логами отключите соответствующие флаги или проверьте файлы вручную.
- Маскирование снижает риск утечки, но не заменяет проверку логов перед публикацией.
- `Full` и `MaxTextLength=0` предназначены только для локальной глубокой отладки.
- Оценка эффекта аудита (~48 МБ/час → ~1–2 МБ/час) является расчётной целью; новый runtime-замер не выполнялся.

## Шапка прогона (RUN-HEADER)

Шаг 7 (Phases 2.6 / 3.1 / 10). Каждый канал начинается строкой `RUN-HEADER`, чтобы отдельно
собранный файл был атрибутируем без сопоставления с другими файлами:

```text
RUN-HEADER stage=engine-start build=<16 hex> build_version=<...> pid=<...> process_start_utc=<...>
  run_id=<...> config_hash=<...> environment=Demo mode=Demo account=<fingerprint> ledger_source=Demo
  formulas=indicators=2 gates=e1=1,risk=1,liquidity=1,portfolio=1,symbol-policy=1,external=1,indicators=2
  candle_close_source=exchange-x-flag,clock-fallback symbols_active=DOGEUSDT,... ai_role=Shadow
  ai_backend=Vulkan gpu=<summary> soak_mode=false ...
```

- `stage=boot` пишется при инициализации логгера (до загрузки модели и до расчёта effective universe),
  `stage=engine-start` — на старте движка, когда известны активные пары, роль LLM и версии гейтов.
- `build` — SHA-256 фактически загруженных сборок (`BuildInfo`), а не git-commit. Он же пишется
  в каждую запись E1 (`build_hash`); несовпадение между прогонами означает «версия менялась».
- `formulas`/`gates` — версии формул индикаторов и контрактов; бакеты решений с разными версиями
  несравнимы. `config_hash` — хэш эффективного конфига (тот же, что в `SYMBOL-UNIVERSE`).
- Повторная идентичная шапка подавляется; смена эффективной конфигурации даёт новую шапку.

## Телеметрия ресурсов и живости цикла

`RESOURCE-HEARTBEAT` (канал `system`, период `Trading:ResourceHeartbeatSeconds`) содержит:
`working_set_mb`, `private_mb`, `gc_heap_mb`, `ws_baseline_mb`, `ws_trend_mb_per_h`,
`handles`, `threads`, `gc_gen0/1/2`, `vram_total_mb`, `vram_free_mb`, `engine_running`,
`loop_iterations`, `loop_age_s`, `loop_last_ms`, `loop_max_ms`, `inference_samples`,
`inference_p50_ms`, `inference_p90_ms`, `inference_p99_ms`, `inference_max_ms`,
`execution_queue_depth`, `build`.

Тренд памяти — наклон линейной регрессии по окну 30 минут (минимум 10 минут данных),
в МБ/час: разовый пик GC не считается утечкой. Алерты:

| Код | Условие | Уровень |
|---|---|---|
| `LOOP-HEARTBEAT-MISSING` | движок `Running`, но итераций цикла нет дольше `LoopHeartbeatStallSeconds` | `ERR` |
| `MEMORY-GROWTH` | тренд working set выше `MemoryGrowthAlertMbPerHour` | `WRN` |
| `INFERENCE-P90-HIGH` | p90 инференса выше `InferenceP90AlertMs` (≥5 отсчётов) | `WRN` |

Алерты дедуплицируются с эскалацией и уходят в Telegram один раз на ступень. Автоматического
перезапуска по метрике нет — контролируемый restart остаётся отдельной задачей Phase 10.

## Dedup шумных алертов

Повторяющееся состояние больше не печатается каждые `StateHeartbeatSeconds` одинаковой строкой.
Для «залипших» алертов интервал повтора растёт экспоненциально: `base·2^k` с потолком
`AlertEscalationMaxSeconds`; в строке видны `repeats=N` (сколько подавлено) и `escalation=K`.
Изменение состояния печатается немедленно и сбрасывает эскалацию.

Под это правило попадают: `EXTERNAL-DUST`, `DATA-STREAM-DIAG`, `OUTCOME … stage=execution-state`
(а также `data`/`liquidity`), алерты heartbeat и `TradeLog.Warn/Error` с `gateKey`.

Dedup сравнивает **структурное состояние**, а не тикающие числа: возраст сообщений, цена и
счётчики секунд нормализуются, иначе каждый тик делал бы повтор «новым событием».
Полный машинный след каждого решения остаётся в E1 ledger — там ничего не подавляется.

## Сбор артефактов soak

```powershell
python tools/collect_soak.py --runtime "C:/path/to/runtime" --out soak-20261202.zip
```

В архив входят: все каналы логов (**включая `ai-*.log` и `ai-native-*.log`**),
`data/ledger/<env>-<source>/<account>/{decisions,fills,outcomes}.jsonl`, `data/state/*.json`,
`data/trades.json`, маскированные `appsettings.json`/`symbols.json` и `manifest.json`
(RUN-HEADER, окно времени, счётчики событий по классам, размеры каналов, число строк E1).

Скрипт предупреждает, если в наборе нет `ai`-канала, E1 JSONL, `RUN-HEADER` или
`RESOURCE-HEARTBEAT` — именно эти пробелы делали логи 28–29.11 непригодными как soak.
Маскирование включено по умолчанию; `--no-mask` только для локального разбора.

## Словарь основных кодов

### Trade / system

| Код | Значение |
|---|---|
| `LOGGER-START` / `LOGGER-STOP` | Инициализация/завершение логгера. |
| `OUTCOME` | Финал по символу: куплено/продано/закрыто/пауза/отказ с причиной. |
| `DECISION` | Промежуточное решение контура: калибровка, капы, коррекции. |
| `ORDER` | Этап ордера: SUBMIT / ACCEPTED / FILLED / CANCELED / CANCELED-OCO. |
| `BALANCE` / `RISK-SNAPSHOT` | Баланс и риск-снимок. |
| `SYMBOL-UNIVERSE` | Активные символы и причины исключений. |
| `KILL-SWITCH-*` | Аварийная блокировка, закрытие, сброс/отказ сброса, восстановление. |
| `LLM-ROLE`, `LLM-VETO-*` | Роль модели и результат veto-контура. |
| `DATA-STALE`, `DATA-REST-RELOAD`, `DATA-LIVE-CONFIRMED`, `DATA-QUARANTINE*`, `DATA-WS-*` | Здоровье рыночных данных. P0.3a шаг 2: `DATA-LIVE-CONFIRMED` и досрочное снятие карантина требуют kline И depth, наблюдаемые после начала ожидания/постановки карантина; причина `awaiting-live-tick:{kline\|book\|both}` указывает, какого типа сообщений не хватает. P0.3a шаг 4: в `DATA-LIVE-CONFIRMED` и `DATA-QUARANTINE-LIFTED` пишется итоговый `entries_allowed` (WS подключён + свежесть обоих стримов), а не промежуточный fresh-book флаг. |
| `DATA-STREAM-DIAG` | P0.3a: per-stream факты молчащего символа — счётчики kline/depth, возраст последнего сообщения, пустые payload, состояние и ack подписки, прогрев свечей. Пишется перед каждой эскалацией recovery. |
| `DATA-QUARANTINE-ESCALATED` | P0.3a шаг 3: операторский алерт — символ получил ≥3 карантинов подряд без live-подтверждения; длительность карантина растёт экспоненциально (`MarketDataQuarantineSeconds` × 2^streak до `MarketDataQuarantineMaxSeconds`). Серия сбрасывается только live-подтверждением обоих стримов. P0.3a шаг 5: добавлены `quarantined_total_s` (сумма карантина эпизода) и `next=park-after-N-more` — сколько циклов осталось до терминальной изоляции. |
| `DATA-SYMBOL-PARKED` | P0.3a шаг 5 (Error, один раз на эпизод): серия карантинов достигла `MarketDataQuarantineParkStreak` (дефолт 5). Подписка на kline/depth символа снята (в т.ч. из URL-набора, чтобы реконнект не вернул её), recovery-цикл остановлен, `entries_allowed=false`. Возврат возможен **только** командой оператора; поля `streak`, `quarantined_total_s`, причина с `silent-{kline\|depth\|both}`. |
| `DATA-SYMBOL-RESUMED` | P0.3a шаг 5: оператор вернул изолированную пару (`ResumeParkedSymbolAsync`, кнопка «Вернуть» во вкладке «Торговля»). Подписка возвращается, серия обнуляется, `parked_s` — сколько символ пробыл в изоляции. `entries_allowed=false`: вход разрешится только после REST-прогрева и живых kline+depth. |
| `DATA-RECONNECT-BUDGET-EXHAUSTED` | P0.3a шаг 5: скользящий бюджет принудительных реконнектов общего сокета исчерпан (`MarketDataReconnectMaxPerHour`, дефолт 6/час; 0 = реконнект запрещён). Общий сокет не рвётся, эскалация идёт в карантин/изоляцию символа; поля `used/limit`, `retry_after`. здоровые пары не платят за молчащую пару collateral-разрывом. |
| `DATA-SYMBOL-UNSUBSCRIBE-FAILED`, `DATA-SYMBOL-SUBSCRIBE-FAILED` | P0.3a шаг 5: контрольный кадр UNSUBSCRIBE/SUBSCRIBE по изолируемой/возвращаемой паре не прошёл. Изоляция состояния при этом сохраняется: символ уже исключён из recovery и входов, а URL-набор обновляется и при закрытом сокете. |
| `RECON-START`, `RECON-SUMMARY`, `RECON-FAIL`, `RECON-FINDING`, `RECON-ADOPT`, `RECON-CANCEL` | Реконсиляция. |
| `RECON-SKIP-ACTIVE-ENTRY`, `RECON-EXPIRE-ENTRY` | Защита активного входа от преждевременной отмены. |
| `EXECUTION-MODE`, `EXECUTION-STATE-BLOCKED`, `USER-DATA-*` | Режим исполнения и user-data stream. |
| `PROTECTION-FILL-APPLIED`, `EXCHANGE-FILL-APPLIED` | Применение филла без повторного MARKET. |
| `EXTERNAL-POSITION-DETECTED` | Phase 1.7: найден external/ручной остаток по символу реестра. Пишется объём, notional, предложенный вход, `basis` и режим (`Off` — только алерт, `Confirm` — ждёт согласия, `Auto` — подхватывается). Троттлинг 5 мин на символ. |
| `EXTERNAL-DUST` | Phase 1.7: external-остаток ниже `minQty`/`minNotional`/`stepSize` или без цены — виден как остаток, но подхват/ордер запрещены. |
| `EXTERNAL-ADOPTED` | Phase 1.7: остаток подхвачен (оператором в `Confirm` или автоматически в `Auto`); указаны `lifecycle`, `source`, объём, цена входа и `basis`. |
| `EXTERNAL-BALANCE-DELTA` | Phase 1.7: биржевой total изменился сверх изменения доли бота — ручная докупка/продажа; `observed`/`exchange`/`delta`. |
| `EXTERNAL-MANUAL-EXIT` | Phase 1.7: ручная продажа применена к позиции (`ExternalManualExit`), без повторного sell-order; partial пишет остаток и разделение external/bot. |
| `EXTERNAL-PROTECTION-FAILED` | Phase 1.7: OCO для external/Mixed-позиции не встала, политика `AlertNotSell` — автоматической продажи чужого актива нет, нужен оператор. |
| `PROTECTION-QUARANTINE` | Phase 8.3: OCO не поставлена, режим Quarantine — входы по символу на паузе (`ProtectionQuarantineMinutes`), локальный SL активен, нужен оператор. |
| `PROTECTION-ESCALATION` | Phase 8.3: последовательные отказы защиты достигли порога (`ProtectionFailureEscalationAttempts`) в LocalOnly — алерт оператору без автопродажи. |
| `PROTECTION-MISSING` | Phase 8.3: позиция без биржевого стопа дольше `UnprotectedAlertSeconds` — метрики `unprotected_seconds`/`protection_missing`. |
| `TRAILING-GATE` | Phase 8.3: трейлинг отложен до подтверждённой OCO/полного входа (причина в детали). |
| `STOP-GAP-BUFFER` | Phase 8.3: лимитный буфер стоп-ноги расширен до требования гэп-политики. |
| `STOP-GAP` / `STOP-GAP-REJECT` | Phase 8.3: stop-limit небезопасен на гэпе (буфер > 5% / рынок за лимитом) — защита не ставится, эскалация. |
| `EXTERNAL-RELEASED` | Phase 1.7: оператор забрал остаток себе (Release) — защита бота снята, продажи не было, kill-switch остаток не закроет. |
| `EXTERNAL-KILLSWITCH` | Phase 1.7: при взведении kill-switch — сколько external-долей закрывается вместе с ботом (`adopted_external`) и сколько остаётся у оператора (`unadopted`). |
| `EXTERNAL-RECON-FAIL` | Phase 1.7: круг external-реконсиляции упал; входы по символу это не разблокирует, остаток остаётся непареным. |
| `EXTERNAL-ADOPT-STALE` | Phase 1.7: согласие оператора относилось к устаревшему снимку баланса (объём изменился/кандидат исчез) — подхват отклонён, нужно новое согласие. |
| `EXTERNAL-ADOPT-FAILED` | Phase 1.7: Auto-подхват не выполнен (kill-switch, отказ защиты, устаревший снимок); кандидат остаётся видимым. |
| `EXTERNAL-RELEASE-CLAMP` | Phase 1.7: отпущенный через Release объём уменьшен вслед за биржевым total (оператор продал часть отпущенного). |

### Exchange

| Код | Значение |
|---|---|
| `HTTP-REQ` / `HTTP-RESP` | Запрос/ответ REST; ответ содержит статус, latency, вес и сводку тела. |
| `BINANCE-API-ERROR` | Ошибка API с кодом и телом. |
| `HTTP-RETRY` | Повтор запроса. |
| `RATE-THROTTLE` | Ожидание бюджета веса/бана. |
| `TIME-SYNC` / `TIME-SYNC-FAIL` | Синхронизация времени. |
| `ACCOUNT-BALANCE` | Доступный баланс quote-актива. |
| `WS`, `WS-PARSE-ERROR` | WebSocket-события и ошибки разбора. |
| `WS-SUBSCRIBE-SENT`, `WS-SUBSCRIBE-ACK`, `WS-SUBSCRIBE-ERROR` | P0.3a: контрольные кадры SUBSCRIBE/UNSUBSCRIBE с id, подтверждением сервера и latency. Подтверждение подписки не равно живому потоку данных. |
| `BINANCE-ENV` | REST/stream URL окружения. |
| `SYMBOL-NOT-FOUND`, `KLINES-SKIPPED` | Проблемы справочника/свечей. |
| `RUN-HEADER` | Шапка прогона: build/config hash, версии формул/гейтов, universe, backend, режим. |
| `RESOURCE-HEARTBEAT` | Память/handles/threads/VRAM, перцентили инференса, живость цикла. |
| `LOOP-HEARTBEAT-MISSING` | Движок работает, итераций цикла нет — зависание контура. |
| `MEMORY-GROWTH` / `INFERENCE-P90-HIGH` | Тренд памяти / хвост latency выше порога soak. |

### AI / AI-native

| Код | Значение |
|---|---|
| `AI-INFERENCE` | Одна строка на инференс: роль, исход, `elapsed_ms`, `queue_wait_ms`, попытки, backend, ctx. Пишется всегда, даже при выключенных телах промптов/ответов. |
| `AI-PROMPT` | Промпт с метаданными модели, роли, контекста и бюджета токенов. |
| `AI-RESPONSE` | Сырой ответ до парсинга. |
| `AI-THINKING` | Блок рассуждений. |
| `AI-GENERATION` | Счётчики токенов, reuse KV, бюджеты, таймаут. |
| `AI-SIGNAL` | Разобранное мнение модели; ещё не ордер. |
| `AI-PARSE-FAIL` / `AI-RETRY` | Невалидный вывод и повтор/repair. |
| `AI-BACKEND` / `AI-KV` | Загрузка модели и состояние KV. |
| `AI-ERROR` / `AI-EXHAUSTED` | Ошибка инференса / исчерпаны попытки. |
| `LLAMA` | Нативная строка llama.cpp/ggml в канале `ai-native`. |

### News

| Код | Значение |
|---|---|
| `NEWS-REQ` / `NEWS-RESP` | Запрос/ответ провайдера. |
| `NEWS-SKIP` | Провайдер пропущен. |
| `NEWS-ERROR` | Ошибка провайдера. |
| `NEWS-CONTEXT` | Итоговый новостной контекст для модели. |

## Просмотр логов

```powershell
python tools/watch_logs.py --channel trades --grep OUTCOME
python tools/watch_logs.py --channel ai --grep AI-PROMPT --lines 20
python tools/watch_logs.py --channel exchange --grep HTTP-RESP
python tools/watch_logs.py --channel ai-native --grep LLAMA
python tools/watch_logs.py --channel trading --dir AITradingSystem.UI/bin/Debug/net8.0-windows/logs
```

Скрипт понимает многострочные блоки: `--grep` фильтрует событие целиком вместе с продолжением,
`--lines` считает события, а не строки. Поддерживаются суточная и размерная ротация, `--once`, `--no-color` и `NO_COLOR`.

## Диагностика проблем

- **Нет `ai-*.log` с промптами:** проверьте `DiagnosticsLevel=Debug`, `LogPrompts=true`, `SeparateChannelFiles=true` и роль AI не `Off`.
- **`ai-*.log` содержит только загрузку модели:** инференсов не было (роль `Off`/нет запросов) либо тела выключены; `AI-INFERENCE` пишется независимо от `LogPrompts`/`LogAiResponses` — если нет и его, модель не вызывалась.
- **Нет HTTP-тел:** это штатный `Summary`; для глубокой отладки временно задайте `HttpBodyMode=Full`.
- **Мало строк `OUTCOME`/`RECON-SUMMARY`:** работает подавление повторов; ищите `repeats=` или задайте `StateHeartbeatSeconds=-1` локально.
- **Нативный лог не виден в `ai`:** так и задумано; смотрите `ai-native-*.log` и `AI:NativeLogLevel`.
- **События разных файлов не совпадают по времени:** все файловые строки содержат дату и таймзону; сравнивайте с учётом смещения.

## Статус проверки

Контракт внесён в код и документацию. Компиляция, тестовые прогоны, GPU-инференс и новые ордера в среде подготовки не выполнялись.
Runtime-приёмка объёма логов и поведения на Demo остаётся отдельным шагом.

---

## Ожидаемое плато памяти и бюджет working set (Blocker 11)

Ступень памяти на первом инференсе — **разовая аллокация**, а не утечка. Она раскладывается
на три измеренные фазы (`NATIVE-ALLOC-PHASE`, `MEMORY-PLATEAU`):

| Фаза | Что аллоцируется | Ориентир для Qwen2.5 q4, ctx 4096, batch 512 |
|---|---|---|
| `phase=weights` | веса модели (mmap/копии в VRAM) | 1.5B ≈ 0.9–1.1 ГБ; 3B ≈ 1.8–2.0 ГБ |
| `phase=context` | KV-кэш + compute-буферы контекста | KV(4096, F16) ≈ 0.3–0.6 ГБ; compute ≈ 0.1–0.3 ГБ (FA меньше) |
| первый инференс | граф вычисления/арены llama.cpp, Vulkan staging | остаток плато; в логах 06–07.12 наблюдалось +3.4 ГБ |

Ожидаемое плато = веса + KV(ctx, тип) + compute(batch, ctx, FA) — считается из GGUF-метаданных
(`QwenModel.PublishMemoryExpectation`) и сверяется с фактом (`MEMORY-ATTRIBUTION`:
`expected_step_mb`, `observed_step_mb`, `unattributed_mb`, `coverage_pct`).

**Бюджет целевой машины (RX590 8 ГБ / 32 ГБ RAM):** после прогрева и первого инференса
working set должен выйти на плато и остаться плоским. Ориентир — до ~10 ГБ WS при полном
оффлоаде 3B и ctx 4096; превышение бюджета машины или монотонный тренд после плато
(`MEMORY-GROWTH` выше порога МБ/час, дедуп по структурному состоянию) — повод разбирать утечку.
`MEMORY-BASELINE-RESET` выполняется после прогрева и после первого инференса, поэтому
разовые ступени не попадают в тренд.
