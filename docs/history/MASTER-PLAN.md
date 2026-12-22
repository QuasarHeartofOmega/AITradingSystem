# AITradingSystem — единый мастер-план

**Дата консолидации:** 2026-11-27  
**Последнее обновление:** 2026-12-22 — шаг 27: **Phase 8.3 закрыта в коде** (защита капитала), коммиты `2dbf957`…`1262a1e` (политика+тесты, конфиг/RiskManager, исполнитель, монитор, движок, OCO-гейт статистики). `ProtectionSafetyPolicy`: минимальная ширина стопа `max(k·ATR, k·tick, %·price)` — ATR=0 на прогреве больше не вырождает стоп в цену входа (фикс DASH 27.11), `WidenInitialStop`, `ClampTrailingStop` (только улучшение и не ближе мин. волатильностной дистанции), шлюз трейлинга `EvaluateTrailGate` (только после подтверждённой OCO/полного входа; живая OCO = подтверждение и после рестарта), эскалация отказов `EscalateProtectionFailure` (EmergencyClose/Quarantine/LocalOnly, external AlertNotSell сохранён). Гэп через stop-limit подключён в `PlaceProtectionAsync`: адаптивный лимитный буфер (`STOP-GAP-BUFFER`), отказ `STOP-GAP`/`STOP-GAP-REJECT` при недостижимости/гэпе — `StopGapPolicy` (коммит `eabe57a`) теперь в работе. Отказ OCO → режим: EmergencyClose (закрытие один раз), Quarantine (пауза входов символа через `ExecutionCostTracker.PauseSymbol` + алерт `PROTECTION-QUARANTINE` + E1-аудит), LocalOnly→`PROTECTION-ESCALATION` после порога; вечный `PROTECTION-LOCAL-ONLY`/`TRAILING-REPLACE-FAIL` цикл устранён, провал cancel/replace эскалируется в том же цикле + E1 `trailing-replace-restore-failed`. `UnprotectedExposureTracker` + метрики `protection_missing`/`unprotected_seconds` (итог/макс. серия/длиннейшая) + алерт `PROTECTION-MISSING` по `UnprotectedAlertSeconds`. **OCO-гейт статистики:** `TradeRecord.ProtectionConfirmed` (bool?), фильтр `!= true` в `ConfidenceExpectancyAnalyzer` и `ScoringCalibrationAnalyzer` (`UnconfirmedProtectionTrades`), лог `CONFIDENCE-TUNE` «без защиты N». Crash-safe восстановление entry/protection покрыто существующими `ExecutionQueue` write-ahead + `ResolveRestoredIntentAsync` + recon Protection/Trailing + `EnsureProtection` из positions.json. Тесты `ProtectionSafetyPolicyTests`/`UnprotectedExposureTrackerTests`. Конфиг: `ProtectionFailureMode=EmergencyClose`, `ProtectionFailureEscalationAttempts=3`, `ProtectionQuarantineMinutes=30`, `StopMinDistanceAtrMultiplier=1.0`, `StopMinDistanceTicks=5`, `StopMinDistancePercent=0.2`, `TrailingRequiresProtection=true`, `UnprotectedAlertSeconds=60`. **Phase 8 закрыта в коде целиком (8.1/8.2/8.3/8.4).** Сборка/тесты/runtime/ордера **не выполнялись**; `[accept]` — Demo/soak (`unprotected_seconds`, fault-injection LLM/UI/сеть/процесс, п. 13).  
**Предыдущее обновление:** 2026-12-22 — шаг 26: **Phase 8.2 закрыта в коде** (adverse selection и slippage), коммиты `27c2aad`/`c71ba57`/`cf48de1`. Таблица издержек по бакетам `size×depth×vol×spread` (`ExecutionCostBucket/Table`): `fill_probability` по submitted intents, ожидаемое проскальзывание и adverse selection в R, сжатие малых бакетов к глобальной оценке. Формулы плана реализованы буквально: `slippage_vs_arrival = side_sign·(fill − arrival_mid)/risk`, `adverse_selection = side_sign·(mid_after − fill)/risk`. `ExecutionCostTracker` на каждом maker-fill запоминает arrival mid/цену/риск и на горизонтах **1/5/15 минут** берёт mid (`EXEC-COST-SAMPLE`); серия из 5 филлов хуже −0.25R ставит символ на паузу 30 мин (`EXEC-COST-PAUSE`). Исполнитель перед постановкой считает бакет по notional/глубине стакана/спреду/волатильности, пишет `EXEC-COST` и **не берёт вход**, если ожидаемые издержки выше `Trading:MaxExecutionCostR=0.35` или символ на паузе — издержки исполнения, а не только комиссия, влияют на решение. Тесты `ExecutionCostModelTests`. Полная интеграция в EV/EdgeGate приходит с Phase 4/5 (BucketTable), остаток Phase 8 — 8.3 защита. Сборка/тесты/runtime/ордера **не выполнялись**.  
**Предыдущее обновление:** 2026-12-22 — шаг 25: **Phase 8.1 закрыта в коде** (post-only lifecycle), коммиты `76747db`/`5511a39`/`7aeeebf`. `PostOnlyPolicy`: цена maker строго внутри спреда с учётом tick (BUY ≤ ask−tick, SELL ≥ bid+tick), пересечение лечится `MAKER-REPRICE`, а не exception-отказом; коридор спреда/дрейфа в bps блокирует вход (`MakerMaxSpreadBps=25`, `MakerMaxDriftBps=35`) — WIDE-SPREAD больше не просто логируется; resting-ордер отменяется при уходе цены/спреда за коридор по свежему стакану из WebSocket (`ORDER-CORRIDOR-CANCEL`), а не только по таймауту. `-2010` остаётся штатным исходом post-only и попадает в `post_only_reject_rate`. Метрики считаются **по submitted intents**: `PostOnlySubmitted/Filled/Cancelled/Expired`, `fill_ratio` по объёму, `time_to_fill` p50/p90 (окно 512). Paper моделирует очередь (`PaperMakerQueueModel`, `PAPER-MAKER-QUEUE`): доля исполнения падает с расстоянием от touch и растёт со временем, рынок сквозь цену = полный fill. Тесты `PostOnlyPolicyTests`. Остаток Phase 8 — 8.2 (adverse selection/slippage), 8.3 (защита) и Demo smoke-test как `[accept]`. Сборка/тесты/runtime/ордера **не выполнялись**.  
**Предыдущее обновление:** 2026-12-22 — шаг 24: **Phase 8.4 закрыта в коде целиком** (anti-chase, маржинальная зона, расхождение объёма), коммиты `31ee8e4`/`<этот>`. `EntryQualityPolicy` считает расстояние цены до EMA20/EMA50 **в ATR и в сторону сделки**, позицию в диапазоне, флаг перерастяжения, расхождение OBV с направлением и маржинальную зону `prior − threshold < MarginalPriorDelta`. Движок на каждом pre-score пишет `ENTRY-QUALITY` (факты + режим + причина), кладёт факты в `EngineScore.Facts` и признаки бакета (`entry_overextended`, `entry_volume_divergence`, `entry_marginal_prior`, `dist_ema20_atr`) — материал для Phase 4. Режим входа: `skip` при перерастяжении (`AntiChaseBlockEnabled`), `maker-only` на откате при расхождении объёма, догоняющий market после перерастяжения запрещён; при нулевом ATR вход не блокируется. `MarketAnalyzer.GetRawSnapshot` отдаёт сырой снимок под тем же шлюзом готовности. Тесты `EntryQualityPolicyTests` (сценарий DASH 27.11, short-симметрия, откат, OBV, маржинальная зона, нулевой ATR). Сборка/тесты/runtime/ордера **не выполнялись**; `[accept]` — отчёт «вход на излёте импульса» на выборке сделок. Следующие шаги Phase 8 — 8.1 post-only lifecycle и 8.3 защита.  
**Предыдущее обновление:** 2026-12-22 — шаг 23: **Phase 7 + 7.1 внесены в код целиком** (исполнимый шаг 15 порядка), коммиты `b1571c7`/`<этот>`. Бюджет veto больше не берётся из ожидания: `LlmRolePolicy.RecommendBudgetSeconds` приводит его к фактической генерации (p90/max окна инференсов, **включая отменённые**, запас `BudgetSafetyFactor`, потолок `BudgetMaxSeconds`), пишет `AI-BUDGET-AUTOTUNE`. Роль решается по факту (`AI-ROLE-POLICY`): слабое железо (legacy AMD) без измеренной пользы → `WeakHardwareRole=Off` (модель не грузится за нулевую пользу), систематические отмены → пересмотр, `avoided_R ≤ false_veto_cost_R` на ≥30 парных наблюдениях → Explainer. `ShadowUtilityLedger` ведёт парный учёт engine vs engine+model: `AI-VETO-LATE-AUDIT` (опоздавший veto не теряется молча), исключение Hold и liquidity/data-отказов из пользы, `avoided_R`/`false_veto_cost_R`, отчёт `AI-UTILITY-REPORT` с latency отменённых и измеренным плато памяти (Blocker 11). Периодический shadow-прогон на последней закрытой свече **вне entry-пути** (`ShadowProbeMinutes`) решает проблему «кандидатов нет сутками». Run-шапка `AI-RUN-HEADER`: роль/бюджет/ctx/thinking/backend/offload/модель/build. Тесты `LlmRolePolicyTests`. Сборка/тесты/runtime/ордера **не выполнялись**; `[accept]` — замер на железе.  
**Предыдущее обновление:** 2026-12-22 — шаг 22: **Blocker 11 закрыт в коде целиком** — фазовая инструментация нативных аллокаций, коммиты `3c97cc9`/`<этот>`. `NativeMemoryProbe` снимает working set/private/GC на границах аллокаций: до весов → после весов → после создания контекста (`KvManagedExecutor`), пишет `NATIVE-ALLOC-PHASE` по каждой фазе и публикует факт в `AiInferenceTelemetry.MeasuredLoadPhases`. На первом инференсе `MEMORY-PLATEAU` раскладывает всё плато на измеренные составляющие: `weights_ws_mb + context_ws_mb + inference_step_mb = plateau_total_mb` (плюс private-дельты, ctx/gpu_layers/kv). Вместе с `MEMORY-ATTRIBUTION` (ожидание KV+compute из GGUF vs наблюдаемый шаг, `unattributed_mb`, `coverage_pct`) ступень памяти теперь атрибутирована и ожиданием, и измерением; остаток «непонятно откуда» стал явной величиной. Ожидаемое плато и бюджет WS целевой машины задокументированы в `docs/LOGGING.md`. Тесты `NativeMemoryPhaseTests` добавлены. **Blocker 11 переведён в `[code]` целиком; `[accept]` — повторный soak.** Сборка/тесты/runtime/ордера **не выполнялись**. Следующий исполнимый шаг — повторный soak 48–72 ч с fault-injection (порядок, п. 13).  
**Предыдущее обновление:** 2026-12-22 — шаг 21: **атрибуция ступени памяти по ожиданию из GGUF (остаток Blocker 11)**, коммиты `6f08a8b`/`<этот>`. `QwenModel.PublishMemoryExpectation` вызывается во всех путях планирования загрузки (полный/частичный оффлоад, урезание ctx, CPU-фолбэк) и публикует веса + KV(ctx, тип) + compute(batch, ctx, FA) в `AiInferenceTelemetry`. На первом инференсе `ResourceHeartbeatService` сверяет наблюдаемый шаг working set с ожиданием и пишет `MEMORY-ATTRIBUTION`: `expected_step_mb` (KV+compute — веса резидентны уже после прогрева), `observed_step_mb`, `unattributed_mb`, `coverage_pct`, плюс разбивка весов/KV/compute и параметры ctx/batch/kv_type/fa. Неатрибутированный остаток явно помечен как нативные арены llama.cpp / Vulkan staging — это и есть цель прямой нативной инструментации, которая остаётся `[todo]`. Добавлены тесты `MemoryAttributionTests`. Сборка/тесты/runtime/ордера **не выполнялись**. Следующий исполнимый шаг — повторный soak 48–72 ч с fault-injection (порядок, п. 13).  
**Предыдущее обновление:** 2026-12-22 — шаг 20: **авто-замыкание фантомных external lifecycle (остаток Blocker 10)**, коммиты `79832ff`/`e716430`/`<этот>`. `PhantomLifecyclePolicy` (Core): lifecycle считается фантомом, только если он уже не жив и ВСЯ его биржевая evidence (entry+exit) принадлежит боту — по префиксу (`e1-`/`ent-`/`mkt-`/`cls-`/`oco-`/`sl-`/`tp-`), durable журналу намерений или `BotOrderIds`, включая обёртку `external:{orderId}`. `E1Runtime.ReclassifyOwnOrderPhantomsAsync` вызывается из recon после `PruneEntryEvidenceGaps`: запись получает `AutoResolution=own-order-reclassified` (новое поле outcome-леджера, пишется только непустым — payload hash старых строк не меняется), снимается entry-evidence-gap и алерт-состояние, `e1_unresolved` пересчитывается, пишется `E1-PHANTOM-RECLASSIFIED`. Настоящие external/manual lifecycle не трогаются — операторский путь manual-entry/archive сохранён; смешанная evidence фантомом не считается. Добавлены регрессионные тесты `PhantomLifecycleTests`. **Остаток Blocker 11 `[todo]`:** нативная инструментация KV/compute-аллокаций llama.cpp (атрибуция ступени пока по working set/private/GC, не по нативным аренам). Сборка/тесты/runtime/ордера **не выполнялись**. Следующий исполнимый шаг — повторный soak 48–72 ч с fault-injection (порядок, п. 13).  
**Предыдущее обновление:** 2026-12-22 — шаг 19: **Blocker 10 + Blocker 11 внесены в код** (исполнимый шаг 12 порядка), тремя коммитами `c157bc4`/`20c0d4f`/`6ae0049`. **Blocker 10:** единый источник распознавания своих ордеров `BotOrderIdentity` (Core) — префиксы включая `e1-`, durable журнал намерений/активных входов и `BotOrderIds` (провайдер из external-леджера подключён в `TradingEngine.Configure`); `ReconciliationService` и `ExternalPositionService` больше не расходятся (recon терял `e1-`, external матчил любой id на `e1` без дефиса). Гонка `EXEC-INTENT-NOT-FOUND`: bounded retry (`ReconciliationIntentConfirmAttempts/RetryMs`) + submit-grace (`ReconciliationIntentSubmitGraceSeconds`, `EXEC-INTENT-SUBMIT-PENDING`) вместо мгновенного «намерение потеряно», то же для `listClientOrderId`. Orphan-adopt: guard по **символу** (`EntrySubmitPolicy.IsEntryInFlight`, `ReconciliationEntryAdoptGuardSeconds`, `RECON-ADOPT-GUARDED`) — вторая попытка входа с новым ключом и недавний terminal больше не приводят к подхвату своей позиции во время entry/OCO-wiring; объём подхвата = **sellable** по free-балансу (`RECON-ADOPT-SELLABLE`), подхват из открытого ордера сохраняет `E1DecisionId/E1EntryIntentId`. Dust: в dust-review уходит фактический остаток (`OrderExecutor.ResolveDustResidualAsync`, `DUST-RESIDUAL-RESOLVED`), E1 держит инвариант `0 ≤ dust ≤ entry − exit` (`DustPolicy.ResolveDustQuantity`, `E1-DUST-CLAMPED`). Вечный entry-freeze: `E1Runtime.PruneEntryEvidenceGaps` + вызов из recon — gap живёт только для живых позиций (`E1-ENTRY-GAP-PRUNED`), операторский путь manual-entry/archive сохранён. **Blocker 11:** `AiInferenceTelemetry` (Common) считает total/succeeded/cancelled/failed, p50/p90/max **отменённых** инференсов, queue_max и момент первого инференса (источник — всегда пишущийся `AiLog.Inference`); `RESOURCE-HEARTBEAT` получил `inference_total/cancelled/cancelled_p90_ms/queue_max_ms/first_inference_age_s`; первый инференс даёт `MEMORY-STEP-ATTRIBUTION` (ws/GC/private до и после, `step_mb`, ожидаемое плато весов+KV+compute/staging) и `MEMORY-BASELINE-RESET reason=first-inference-complete`; `MEMORY-GROWTH` дедуплицируется по структурному состоянию (фаза + ступень порога), а не по строке с точными цифрами — причина 988 алертов за 42.8 ч устранена. Добавлены регрессионные тесты `Blocker10Blocker11Tests` (resting own `e1-` ≠ `EXTERNAL-ORDER`, распознавание по журналу/`BotOrderIds`, точность префикса, инвариант dust, submit-grace, guard adopt, структурный payload алерта, учёт cancelled). **Остаток шага `[todo]`:** нативная инструментация KV/compute-аллокаций llama.cpp (атрибуция ступени пока по working set/private/GC, не по нативным аренам) и авто-замыкание уже созданных фантомных external lifecycle (сейчас — операторский UI). Сборка/тесты/runtime/ордера **не выполнялись**. Следующий исполнимый шаг — повторный soak 48–72 ч с fault-injection (порядок, п. 13).  
**Предыдущее обновление:** 2026-12-17 — шаг 18: **анализ `logs.7z` 06–07.12.2026 — первый непрерывный soak и разбор порядка пп. 10–11**. Один прогон **42.8 ч без рестартов** (06.12 02:12 → 07.12 21:02 +03, максимальный разрыв 60 с, два пересечения 00:00 UTC), версия заморожена (build `96e88ef5da6854e7`, config `8a04d5432206dc9d`, `formulas=indicators=2`, RX590/Vulkan 23/41, ctx 4096). **Впервые состоялись bot-входы**: 10 `ENGINE-ENTRY` → 3 fill (DOGE/BNB/XRP 07.12 08:01–08:22), OCO/trailing, биржевые SL DOGE/BNB → однократный `EXCHANGE-FILL-APPLIED` без повторного MARKET — путь P0.9/1.5 впервые подтверждён runtime на собственных позициях. Фиксы шага 17 подтверждены: фоновая загрузка модели 5.4 с, `LOOP-HEARTBEAT-MISSING=0`, `-1021=0`, однократный E1-алерт (2 строки вместо 3001), `e1_unresolved` в RECON-SUMMARY, legacy BNB `7e5d3ba8…` отсутствует, news-liveness жив, quiet-probe `quiet-no-trades` работает (parked=0). **Приёмка п. 11 не пройдена**: конец окна `unresolved=1 e1_unresolved=3 entries_allowed=False`. **Новый Blocker 10:** префикс `e1-` отсутствует в `ReconciliationService.BotClientIdPrefixes` → собственные resting LIMIT_MAKER-входы классифицированы как `EXTERNAL-ORDER` (все три пары) → фантомные external lifecycle; у XRP дополнительно гонка `EXEC-INTENT-NOT-FOUND` и `RECON-ADOPT` собственной позиции через 3 мс после постановки OCO; ручной разбор 15:48 попал в lifecycle без entry-evidence (`dust=1399.4873` при реальном остатке 0.099 — расчёт неверен) → `EXECUTION-STATE-BLOCKED` на 5.2 ч до конца окна. **Blocker 11 (кандидат):** ступень working set +3.4 ГБ точно на первом Shadow-инференсе (5.6→9.0 ГБ, 06.12 21:24), затем плато 8.9–9.5 ГБ; 988 `MEMORY-GROWTH` не отличают ступень от утечки. Shadow: 6/6 `AI-INFERENCE cancelled` (бюджет ~10.7–11.1 с, первый 48.6 с), `inference_samples=0` — польза по-прежнему нулевая, телеметрия перцентилей слепа. Артефакты неполные: E1 JSONL/`data/state` не предоставлены, `soak_mode=false`; fault-injection только спонтанный. Добавлен runtime-аудит Часть II.1c; обновлены Blocker 2/9, Phases 1.7/2.3/2.4/2.6/3.1/7.1/8.1/10 и ближайший порядок. Это правка плана по логам; код не изменялся, сборка/тесты/runtime/ордера **не выполнялись**. Следующий исполнимый шаг — фиксы Blocker 10/11 (порядок, п. 12).  
**Предыдущее обновление:** 2026-12-06 — шаг 17: **Blocker 9 + warmup-фиксы в коде** (исполнимый шаг 9 порядка). Двумя коммитами: `0512263` внёс однократный терминальный E1-алерт (`AlertEntryEvidenceOnce` — один раз на изменение состояния entry/exit/dust/reason/basis), операторское разрешение/архивацию в E1Runtime/ledger (`manual-entry` с пересчётом gross/net как операторской оценки без публикации net R; `unresolved-archive` с обязательной заметкой; автоматический reconcile решение оператора не откатывает), счётчик `e1_unresolved` в `RECON-SUMMARY` рядом с `unresolved`, фоновую загрузку модели после старта цикла (`MODEL-LOAD-START/COMPLETE/FAILED`, warmup-grace `Trading:ModelWarmupGraceSeconds` подавляет ложные `LOOP-HEARTBEAT-MISSING`/`MEMORY-GROWTH`), сброс memory-baseline после прогрева (`MEMORY-BASELINE-RESET`), `-1021` resync с того же хоста + немедленный retry (`TIME-SYNC-RESYNC/RETRY`), news-liveness (`NEWS-POLL`/`NEWS-LIVENESS`, `News:LivenessHeartbeatSeconds`, старт с процесса). Шаг 17 добавил недостающее: **операторский UI** во вкладке «Торговля» (список незамкнутых E1 lifecycle, «Разобрать (manual)»/«Архив» с подтверждением — путь разбора legacy BNB), **REST-пробу причины kline-молчания и политику свежести тихих пар** (Phase 1.3: `DATA-KLINE-PROBE` quiet-no-trades/stream-dead/probe-failed, `GetLastAggTradeTimeAsync` + последняя REST-свеча vs локальная; quiet-grace/cooldown/жёсткий потолок — версионируемый конфиг `Trading:KlineQuietProbe*`; тихие живые пары не доходят до quarantine/park, мёртвый стрим и потолок молчания — обычная эскалация), **критерий soak `e1_unresolved`** в `tools/collect_soak.py` (последний RECON-SUMMARY + активные unresolved из outcomes.jsonl), регрессионные контракты в `MarketDataIntegrityTests`/`E1LedgerTests`. Разбор самой legacy-записи BNB `7e5d3ba8…` остаётся операторским действием (путь в UI готов). Сборка/тесты/runtime/ордера **не выполнялись**; следующий исполнимый шаг — непрерывный soak ≥24 ч (порядок, п. 10). Прежняя редакция: шаг 16 — **анализ `logs.zip` 02–04.12.2026** — первой попытки повторного soak после шага 15. Версия заморожена (build `f524c06e1d3ac6c2`, config `41fad39b8927728c`, `formulas=indicators=2`, RX590/Vulkan 23/41 во всех прогонах), но непрерывности ≥24 ч нет: 3 прогона ~6.1 + ~1.3 + ~9.3 ч ≈ 16.7 ч суммарно, пауза 03.12 01:53→21:31. **Runtime подтверждены:** телеметрия шага 15 (`RUN-HEADER`/`RESOURCE-HEARTBEAT`/dedup/алерты), парк/резюм/бюджет P0.3a (4 `DATA-SYMBOL-PARKED`, операторский resume, budget 6/6 без разрыва сокета), фикс Blocker 8 на external BTCUSDT (`mytrades-vwap` без `-1127`, каноническая identity, OCO/trailing, биржевой SL офлайн → однократный `EXCHANGE-FILL-APPLIED` после рестарта → `EXTERNAL-TERMINAL-CLOSE` блокирует re-adoption). **Новый Blocker 9:** legacy BNB lifecycle навсегда unresolved (вход старше lookback), `E1-OUTCOME-ENTRY-EVIDENCE` ×3001 за окно, `RECON-SUMMARY unresolved=0` его не видит. **Артефакты прогрева:** загрузка модели (77–78 с) блокирует первый цикл → `LOOP-HEARTBEAT-MISSING`; `MEMORY-GROWTH` ложно срабатывает на загрузке (стационарный тренд 7.3/−35.2 МБ/ч — утечки не видно); `-1021` ×2 за 9 с несмотря на resync; news-канал пуст 3 дня. Bot-входов и LLM-инференсов ноль (`inference_samples=0`) — E0 entry path и Shadow-utility не измерены. Добавлен runtime-аудит Часть II.1b; обновлены Blocker 2/8, Phases 1.3/2.6/3.1/7/10 и ближайший порядок. Это правка плана по логам; код не изменялся, сборка/тесты/runtime/ордера не выполнялись.  
**Предыдущее обновление:** 2026-12-02 — шаг 15: **шаг 7 плана (Phases 2.6 + 3.1 + 10) внесён в код**. Стартовая шапка прогона `RUN-HEADER` пишется во все каналы (`BuildInfo`: build hash сборок + informational version, config hash, `formulas=indicators=2`, версии гейтов включая `external`, effective universe, GPU/backend, режим, ledger partition, soak-бюджет); build hash заменён вместо литерала `unknown` во всех записях E1. Телеметрия `RESOURCE-HEARTBEAT` (working set/private/GC heap/handles/threads/VRAM, тренд working set МБ/час по окну 30 мин, перцентили инференса p50/p90/p99/max по окну 512, живость цикла `loop_iterations/loop_age_s`) + алерты `LOOP-HEARTBEAT-MISSING`, `MEMORY-GROWTH`, `INFERENCE-P90-HIGH` с Telegram; автоперезапуска по метрике нет. Dedup шумных алертов с экспоненциальной эскалацией (`LogGate.PassAlert`, `repeats`/`escalation`) для `EXTERNAL-DUST`, `DATA-STREAM-DIAG`, `OUTCOME stage=execution-state/data/liquidity` — сравнение по структурному состоянию, E1 не подавляется. Отдельный `ai` inference-канал: `AI-INFERENCE` (Information, всегда, независимо от `LogPrompts`/`LogAiResponses`) с ролью, исходом, elapsed/queue_wait/попытками/backend. Ротация под soak: раздельный бюджет `exchange`, `SoakMode` (≥100 МБ/48 файлов, exchange ≥200 МБ/60), новые ключи `Logging:ExchangeMaxFileSizeMb/ExchangeRetainedFileCount/SoakMode/AlertEscalationBaseSeconds/AlertEscalationMaxSeconds` и `Trading:ResourceHeartbeatSeconds/LoopHeartbeatStallSeconds/MemoryGrowthAlertMbPerHour/InferenceP90AlertMs`. Сбор артефактов: `tools/collect_soak.py` (все каналы + E1 JSONL + `data/state` + manifest с RUN-HEADER и счётчиками, masking по умолчанию). Юнит-тесты `RunTelemetryTests.cs` добавлены, **не запускались**: сборка/тесты/runtime/ордера в этом шаге не выполнялись. Следующий шаг — повторный soak на замороженной версии; runtime-приёмка шапки/телеметрии/dedup остаётся `[accept]`.  
**Предыдущее обновление:** 2026-12-02 — шаг 13: **Blocker 8 закрыт в коде** (Phases 1.7 + 2.3/2.4). Chunked `myTrades` окнами ≤24 ч с дроблением насыщенного окна и дедупом по trade id (`MyTradesHistoryReader`, `-1127` больше не превращает lookback в mark-price молча); каноническая external identity без double prefix (`ExternalIdentity`) + собственная decision-запись external lifecycle; entry-evidence подхваченного объёма пишется в E1 как реальные биржевые покупки (`RecordExternalEntryAsync`, `ExternalEntryAllocation`); outcome repair: наблюдаемый exit без подтверждённого входа фиксируется как `Unresolved` + `EntryEvidenceIncomplete`, а не роняет reconcile (`Outcome quantity/risk/fee is invalid`); initial risk валиден только при стопе на убыточной стороне входа; догон evidence с bounded attempts и dead-letter (`E1-EVIDENCE-REPLAYED` / `E1-EVIDENCE-ABANDONED`); потокобезопасный снимок защиты (`Position.SnapshotProtection`) вместо перечисления живого списка; durable запрет повторного подхвата после terminal close (`ExternalTerminalCloseRecord`, `EXTERNAL-READOPT-BLOCKED`) со сверкой биржевой истории. Новые ключи config: `ExternalMyTradesWindowHours=23`, `ExternalMyTradesMaxRequests=48`, `ExternalReadoptVerifyCooldownSeconds=60`. Юнит-тесты `Blocker8ExternalLifecycleTests.cs` добавлены, **не запускались**: сборка/тесты/runtime/ордера в этом шаге не выполнялись. Fault-injection и Demo-сверка external DASH 28.11 остаются `[accept]`.  
**Предыдущее обновление:** 2026-11-30 — шаг 12: анализ предоставленных логов 2026-11-28/29 (`trading/trades/exchange/ai-native/news`). Добавлен runtime-аудит Часть II.1a и Blocker 8: external DASH adoption использует mark-price-estimate после отказа `myTrades` `-1127` (lookback 72 ч > лимита 24 ч), double-prefixed external decision identity, 12 `E1-EVIDENCE-DEFERRED`, 156 `RECON-FAIL` unknown/mismatched decision, concurrent enumeration в `E1Runtime.ReconcileAsync`, invalid outcome после единственного MARKET close и повторный детект того же external-объёма. Повторной продажи в логах нет; validated net PnL нет. WS-recovery всё ещё churn (ENJ/STRAX/DASH), soak не пройден: ~22 ч суммарно с рестартами, сменой config hash и GPU/backend, без build hash/версии формул/телеметрии памяти. Новых bot entry fills нет; 29.11 пять BTTC candidates отклонены liquidity gate. Обновлены Phases 1.7/2.3/2.4/2.6/3.1/7/10 и ближайший порядок. Это правка плана по логам; код не изменялся, сборка/тесты/runtime не выполнялись.  
**Предыдущее обновление:** 2026-11-28 — шаг 11: Phase 1.7 закрыта в коде поверх pre-finish коммита `740251e`: durable `BotOrderIds` (собственные входы бота не загрязняют VWAP ручного остатка), перепроверка баланса перед операторским Adopt (отказ по устаревшему снимку, `EXTERNAL-ADOPT-STALE`), ручная докупка поверх бот-позиции в Confirm/Off остаётся кандидатом без автоподхвата, Release-baseline уменьшается вслед за биржей (`EXTERNAL-RELEASE-CLAMP`), раздельная атрибуция PnL Mixed при ручной продаже (`BotEntryPrice`), case-insensitive восстановление леджера, обновление списка кандидатов по событию аккаунта, новые юнит-тесты. Сборка/тесты не выполнялись (правка кода без прогона); fault-injection приёмка 1.7 остаётся в `[accept]` и включена в soak Phase 3.1. Предыдущий шаг 10: Phase 1.6 закрыта в коде: ADX на RMA Уайлдера + фикс равенства +DM==−DM, SMA-затравка EMA (конвенция TA-Lib), RSI плоского рынка → 50, Supertrend без транзиентной нулевой полосы, scale-free OBV.Trend, закрытие свечи по биржевому флагу «x» (`OHLCV.ClosedByExchange`, часы — fallback), пороги ADX 20/25 перенесены в `ScoringWeightsConfig`, версия формул `indicators=2` пишется в E1 GateVersions. Сборка/тесты не выполнялись (правка кода без прогона); эталонные юнит-тесты TA-Lib/TradingView и разметка старых бакетов остаются в `[accept]`. Цикл «1.6 фикс → soak 24–72 ч → анализ → коррекция»: следующий этап — soak. Предыдущий шаг 9: P0.9 принят заказчиком («будем считать закрытым»), Phase 1.7 разблокирована; порядок работ перестроен в цикл «1.6 фикс → soak 24–72 ч → анализ → коррекция». Предыдущий шаг 8: внесены корректировки заказчика: Phase 1.6 (корректность формул индикаторов), Phase 1.7 (управляемый подхват ручных/external позиций, Blocker 7), протокол сбора логов и soak в Phases 2/3, предусловия и расширение калибровки P2.6 (Phase 4.3), измерение цены/пользы Shadow (Phase 7). Это правка плана; код по новым пунктам не изменялся, сборка/тесты/runtime не выполнялись. Предыдущий шаг 7: Phase 1.5 «защита в глубину» закрыта в коде (fail-safe evidence, один terminal close на lifecycle, баланс-контроль принудительного MARKET, external-identity, алерт oversell).  
**Область:** все планы/трекеры/журналы из `docs/history/`, плюс связанные операционные документы `docs/SETUP-WINDOWS.md`, `docs/LOGGING.md`, `docs/E1-LEDGER.md`.  
**Статус документа:** это единый читаемый план и сводка состояния. Сам факт консолидации не является сборкой, тестом, runtime-приёмкой или доказательством торговой готовности.

---

## 0. Как читать этот документ

Этот файл заменяет несколько параллельных очередей одним планом:

1. **Часть I — предыдущие планы:** что уже внесено в код/документацию или подтверждено логами. Это baseline, а не отдельная активная очередь.
2. **Часть II — текущий baseline и блокеры:** что мешает считать систему наблюдаемой, исполняемой и статистически проверяемой.
3. **Часть III — единый активный план:** один порядок работ от ближайших safety-блокеров до Live ramp-up.
4. **Часть IV — сквозные критерии готовности, метрики и правила ведения.**

Исходные документы сохранены в `docs/history/` как источник деталей. Если старая очередь противоречит этому мастер-плану, приоритет имеет **Часть III**.

### Легенда статусов

| Метка | Значение |
|---|---|
| `[code]` | Файловая правка внесена; сборка/тесты/runtime не подтверждены в этом проходе |
| `[runtime]` | Подтверждено предоставленным runtime-логом или явной приёмкой |
| `[partial]` | Есть код/частичное подтверждение, но критерий блока не закрыт |
| `[todo]` | Не сделано или не подключено |
| `[accept]` | Требуется внешняя Demo/Windows/GPU/Binance-приёмка |

### Главное правило

Сначала сделать систему **наблюдаемой и исполняемой**, затем **статистически проверяемой**, и только потом масштабировать капитал. Не переходить к Live и не ослаблять risk/confidence gates ради увеличения числа сделок.

---

## 1. Карта исходных документов

| Источник | Роль | Куда перенесено в мастер-плане |
|---|---|---|
| `docs/history/plan.md` | Исторический план A/B/C/D: GPU/native, confidence, account/UI, symbols | Часть I, блоки A–D |
| `docs/history/changes.md` | Журнал изменений, включая P0.8 transport/liveness | Часть I, блок H; Часть III, Phase 1/10 |
| `docs/history/ACTION-PLAN.md` | Понятные итоговые строки решений, TP-FIX, релевантность новостей | Часть I, блок E |
| `docs/history/SECUPD.md` | Трекер P0/P1/P2: капитал, деньги/данные, сигнал/HOLD | Часть I, блоки F–G; P2.6 перенесён в Phase 4 |
| `docs/history/trdupd.md` | Qwen3/Vulkan/KV: повторы, think-бюджет, деградация, ускорение | Часть I, блок B; native DLL acceptance в Phase 10 |
| `docs/history/LOGGING-PLAN.md` | Аудит и реформа логирования | Часть I, блок I; runtime-приёмка логов в Phase 10 |
| `docs/history/PLAN-PROFIT-ENGINE.md` | Полный план проверяемого торгового движка E0–E9 | Части II–III, Phases 1–11 |
| `docs/history/PLAN-PROFIT-ENGINE-ext.md` | Активная редакция по логам 2026-11-26: P0.9/P0.3a/E1 | Часть II; Phases 1–3 |
| `docs/E1-LEDGER.md` | Контракт E1 ledger + runtime wiring | Phase 2 |
| `docs/LOGGING.md` | Операционная карта каналов/формата/настроек логов | Phase 10, операционные правила |
| `docs/SETUP-WINDOWS.md` | Сборка/запуск/ключи/GPU/native | Phase 10, операционные правила |
| `docs/README.md` | Индекс документации | Обновлён: мастер-план указан как основной сводный документ |

В `docs/README.md` исторически упоминались `PLAN-10-10-LIVE-PROFIT.md` и `PLAN-ML-LLM-INTEGRATION.md`, но в текущем checkout эти файлы отсутствуют. Их темы покрыты здесь как E9/Live ramp-up и E5/LLM-роли; отдельные невыполненные обещания из отсутствующих файлов не переносятся как подтверждённый baseline.

---

# Часть I. Предыдущие планы: единый baseline

## A. GPU / native / загрузка модели

Источник: `plan.md`, `changes.md`, `trdupd.md`.

| Блок | Статус | Что сделано | Что остаётся проверять |
|---|---|---|---|
| A1–A3: `GgmlNative`, `GgufInspector`, `NativeStaging` | `[code]` | Нативные экспорты, GGUF-инспектор, плоский стейджинг, CUDA-runtime проверки, отклонение GPU без offload | Реальный offload на целевой машине |
| A4: `LlamaNativeLoader` | `[code]` | Строгий набор DLL, staged-резолвер, освобождение пробных хэндлов, диагностика каталога | Смена бэкенда без перезапуска на Windows |
| A5: `QwenModel` | `[code]` | Конвейер стейдж→проба→GGUF→AutoFit→OOM-ретраи→проверка offload; CPU fallback | Фактический CPU/GPU fallback и latency |
| A6–A7: `GpuProbe`, `AIConfig` | `[code]` | VRAM/probe/legacy AMD, AutoFit, VRAM reserve, CPU fallback, FlashAttention, native log level | RX590/RTX3060 acceptance |
| Qwen3/Vulkan/KV пакет | `[code]` | `DegenerateOutputDetector`, `KvManagedExecutor`, жёсткий think-бюджет, KV-reuse, сэмплеры Qwen3, эскалация KV→reset→reload→CPU | Нет `????`/циклов, think ≤ бюджета, KV reuse, latency |
| Native DLL обновление | `[todo]`/`[accept]` | Документировано: llama.cpp ≥ b9892 для Vulkan/RX590 issue #24812 | Оператор обновляет DLL и подтверждает по логам |

**Вывод:** файловая база GPU/native внесена, но это не доказательство успешной сборки, GPU-инференса или отсутствия Vulkan-деградации.

## B. Confidence / сигнал / HOLD

Источник: `plan.md`, `SECUPD.md`, `ACTION-PLAN.md`.

| Блок | Статус | Что сделано | Остаток |
|---|---|---|---|
| B8: `PromptBuilder` | `[code]` | Исправлен компиляционный блокер, нейтральные факты, tick-точность, роль LLM | Runtime-трасса промптов/ответов |
| B9: `SignalCalibrator` | `[code]` | PreScore/Calibrate, ModelOnly/Blend/EngineOverride, отказ инференса → HOLD | Калибровка на достоверных outcomes |
| B10: сырые индикаторы | `[code]` | `rsi_raw/adx_raw/atr_abs/...`, volume SMA20 | Проверка `ema_align`/feature coverage |
| B11: `TradingEngine` | `[code]` | DI, явный symbol, tick-aware context, activeSymbols, SYMBOL-CAP | Интеграция с E1 decision journal |
| P2.1: диагностика signal funnel | `[code]`/analysis | Диагностика по логам, выявлены структурные причины низкого prior | Использовать как вход для P2.6/E2 |
| Фикс `volume_ratio` | `[code]` | Объём из последней закрытой свечи, не из WS-тика | Runtime coverage |
| P2.2: убрать двойной штраф | `[code]` | Независимая рубрика модели, нейтральные факты | Проверка на новых логах |
| P2.3: Blend 0.7/0.3 | `[code]` | `AI:BlendModelWeight`, валидация | Не заменяет edge gate |
| P2.5: Hold→Prior | `[code]` | Сильный согласованный prior может пересматриваться; guards сохранены | Измерять avoided/false veto cost |
| P2.4: MinConfidence из данных | `[code]` | Expectancy после издержек в R, recommendation-only tuner, offline tool | Пересчитать только на E1 net outcomes |
| P2.6: валидация весов скоринга | `[todo]` | Единственный незакрытый пункт старой SECUPD-очереди | Перенесён в Phase 4/E2 |

**Вывод:** старая проблема «ничего не покупает» диагностирована и частично исправлена на уровне сигнала, но частоту входов нельзя увеличивать вручную. Сначала E1/E2/E3.

## C. Биржевой аккаунт / UI / режимы

Источник: `plan.md`, `changes.md`, `SETUP-WINDOWS.md`.

| Блок | Статус | Что сделано |
|---|---|---|
| C12–C14: account service / REST / balances | `[code]` | Read-only опрос, free/locked, open orders, WS+REST цены, equity/partial |
| C15–C18: Dashboard/Trading/Main UI | `[code]` | Раздельные панели бота и биржи, режим/ключи, Dispatcher, ручное обновление |
| C19: DI/preflight | `[code]` | SignalCalibrator/ExchangeAccountService, GPU/config preflight |
| C20: appsettings | `[code]` | Demo REAL ORDERS по умолчанию; Paper отдельно; Live отдельно |
| Режимы | `[runtime]`/`[code]` | Demo + `PaperTradingMode=false` = ордера на Demo, не бумажная симуляция |

**Остаток:** DPAPI-ключи, реальные балансы Demo, UI-поведение и сохранение настроек проверяются только на целевой Windows-машине.

## D. Символы / реестр / новости

Источник: `plan.md`, `ACTION-PLAN.md`, `PLAN-PROFIT-ENGINE.md`.

| Блок | Статус | Что сделано |
|---|---|---|
| D21–D26: symbols registry | `[code]` | `symbols.json`, лимиты, BASE/QUOTE, tick/step, PriceDecimals, settings UI |
| Symbol policy | `[code]` | Stable/benchmark/unavailable исключаются из трендовых входов; active universe/config hash |
| News relevance | `[code]` | `AllowGeneralNewsFallback=false`, crypto-relevant GENERAL bucket, absence-of-news honesty |
| NewsSymbolMapper | `[code]` | Словари/синонимы, ambiguous tickers, исправления компиляции |

**Остаток:** direction mismatch, UI persistence, event catalog и depeg-контур относятся к Phase 6/E4.

## E. Понятность торговых решений

Источник: `ACTION-PLAN.md`.

| Блок | Статус | Что сделано |
|---|---|---|
| TP-FIX | `[code]` | `TryFixSignalTakeProfit`, `AutoFixSignalTakeProfit`, net R/R правило |
| Единый финал `ИТОГ` | `[code]` | AI proposal ≠ ордер; ОТКАЗ/ПАУЗА/КУПЛЕНО/ПРОДАНО/ЗАКРЫТО/HOLD |
| News relevance | `[code]` | См. блок D |

**Вывод:** human-readable логи улучшены, но они не заменяют machine-readable E1 ledger.

## F. SECUPD P0 — защита капитала

Источник: `SECUPD.md`.

| Пункт | Статус | Суть |
|---|---|---|
| P0.1 биржевые стоп-ордера OCO | `[code]` | OCO SL/TP, замена trailing |
| P0.2 независимый мониторинг | `[code]` | Tick/WS контур сопровождения позиций |
| P0.3 очередь исполнения | `[code]` | Приоритеты, durable execution intent, clientOrderId idempotency, retry/backoff |
| P0.4 персист DrawdownTracker | `[code]` | `risk_state.json`, peak/day start/max drawdown, restore |
| P0.5 recon + user-data | `[code]` | listenKey/user-data WS, polling fallback, adoption/cancel, partial fills |
| P0.6 kill-switch | `[code]` | Auto/manual, persist/reset, UI/DI |
| P0.7 защита от случайного Live | `[code]` | Двухшаговый Live, отдельные Live-ключи, баннер REAL MONEY |

**Важно:** эти `[code]`-статусы не закрывают runtime-приёмку. Новый baseline PLAN-PROFIT-ext показал, что terminal protective fill может не применяться к локальной позиции; это Phase 1/P0.9.

## G. SECUPD P1 — деньги и данные

Источник: `SECUPD.md`.

| Пункт | Статус | Суть |
|---|---|---|
| P1.1 paper slippage | `[code]` | Проход по стакану, partial fill, avg price, IOC-cap |
| P1.2 комиссии в R/R/BE | `[code]` | Net R/R, TP, sizing, breakeven, NetPnL |
| P1.3 tick/step/dust | `[code]` | DustPolicy, cancel audit, OCO tail metrics |
| P1.4 WS integrity | `[code]` | REST reload, gap detection, warmup, fail-closed freshness |
| P1.5 liquidity filter | `[code]` | Spread/depth/volume gates, per-symbol thresholds |
| P1.6 429/-1003 weight budget | `[code]` | Used-weight, soft limit для polling, ban handling |
| P1.7 portfolio risk | `[code]` | Exposure/correlation/daily loss/loss-streak, restore from history |
| P1.8 clock drift | `[code]` | ClockDriftMonitor, metrics/alerts |

**Остаток:** runtime fault-injection, Demo acceptance, deposit/withdrawal accounting и связь с E1 net outcomes.

## H. Transport / liveness / P0.8

Источник: `changes.md`, `PLAN-PROFIT-ENGINE.md`, `PLAN-PROFIT-ENGINE-ext.md`.

| Блок | Статус | Что сделано | Остаток |
|---|---|---|---|
| Жёсткий дедлайн REST-попытки | `[code]` | `WithHardDeadlineAsync`, транзиентный timeout, retry/backoff | Fault-injection |
| MainLoop не умирает от timeout | `[code]` | Выход только по реальной отмене | Soak |
| Phase budgets | `[code]` | `LOOP-PHASE-TIMEOUT`, `LOOP-STALL`, recovery lock budget | Watchdog/heartbeat acceptance |
| Orphan HTTP/handler hygiene | `[todo]` | Учёт abandoned requests, oldest orphan, ConnectTimeout/PooledConnectionLifetime | Phase 10 |
| LOOP-HEARTBEAT/watchdog | `[todo]`/`[accept]` | Отсутствие итераций не должно маскироваться polling-таймером | Phase 10 |

## I. Логирование

Источник: `LOGGING-PLAN.md`, `docs/LOGGING.md`.

| Блок | Статус | Что сделано |
|---|---|---|
| Единый формат/каналы | `[code]` | Unified formatter, channel routing, masking, invariant culture |
| Устранение дублей | `[code]` | Одно событие — одна запись; trades не копирует trading |
| Exchange summary | `[code]` | Compact summaries вместо полных account/ticker/klines тел |
| Noise/levels | `[code]` | LogGate, heartbeat, expected states → Debug |
| AI channel | `[code]` | PROMPT/THINKING/RESPONSE/SIGNAL отдельно от ai-native |
| Docs/settings/tools | `[code]` | `docs/LOGGING.md`, defaults, `watch_logs.py` |

**Остаток:** Demo-замер объёма, отсутствие WRN-спама, masking, rotation, `SeparateChannelFiles=false` acceptance.

## J. PLAN-PROFIT P0: код внесён, runtime не закрыт

Источник: `PLAN-PROFIT-ENGINE.md`, `PLAN-PROFIT-ENGINE-ext.md`.

| Блок | Статус | Суть |
|---|---|---|
| P0.1 equity/free/locked | `[partial]` | Snapshots/restore есть; deposit/withdrawal и рестарт после убытка не подтверждены |
| P0.2 kill-switch | `[partial]` | Код есть; persist/reset runtime не подтверждён |
| P0.3 data recovery | `[partial]` | REST≠live, quarantine/reconnect код есть; ENJ/DASH loops не закрыты |
| P0.4 user-data/recon | `[partial]` | Polling fallback есть; terminal protective fill defect открыт |
| P0.4a active entry protection | `[partial]` | ActiveEntryRegistry/grace/deadline есть; гонка с recon не проверена |
| P0.5 LLM off critical path | `[partial]` | EngineOnly/Shadow подтверждён логами; Off/VetoOnly/late-veto не проверены |
| P0.6 symbol universe | `[partial]` | Active universe/exclusions подтверждены; direction/UI persistence не проверены |
| P0.6a prompt roles | `[partial]` | Код ролей есть; inference-трасса не подтверждена |
| P0.8 transport/liveness | `[partial]` | Hard deadlines есть; orphan/watchdog/soak не подтверждены |
| P0.9 exit lifecycle | `[code]`/`[accept]` | Durable pending identity, terminal resolver, dust-review, metrics; Demo acceptance обязательна |
| P0.3a quarantine isolation | `[code]`/`[accept]` | Per-stream diagnostics, dual freshness, backoff/single-flight, метрики (шаги 1–4) + терминальная изоляция (park), бюджет общего reconnect, операторский возврат (шаг 5, 2026-12-02); Demo acceptance обязательна |

## K. E1 шаг 1: ledger contracts/storage

Источник: `docs/E1-LEDGER.md`, текущая правка.

| Блок | Статус | Что сделано |
|---|---|---|
| `DecisionLedgerRecord` / `FillLedgerRecord` / `OutcomeLedgerRecord` | `[code]` | Machine-readable контракты, source/environment/account, fee valuation, point-in-time features |
| `IE1Ledger` / `JsonE1Ledger` | `[code]` | JSONL, durable flush, idempotency, immutable final outcomes, fail-closed corruption |
| `E1LedgerTests` | `[code]` | Регрессионные контракты добавлены, не запускались |
| Runtime producers | `[code]` | Decision/entry/protection/exit/outcome подключены к `E1Runtime`; рестарт/polling recovery добавлен |
| Demo acceptance | `[accept]` | Restart/polling/fees/net R не подтверждены |

---

# Часть II. Текущий baseline и блокеры

Источник: `PLAN-PROFIT-ENGINE-ext.md`, логи 2026-11-26 17:28–20:22 (+03:00).  
Источник обновления: логи 2026-11-27 15:48–22:02 (+03:00) (`trading/exchange/trades/news`), `trades.json`, `positions.json`, `execution_journal.json`, `risk_state_*.json`.  
Источник шага 12: предоставленные логи 2026-11-28/29 (`trading/trades/exchange/ai-native/news`, +03:00). E1 JSONL/state-файлы и отдельный `ai` inference-канал не предоставлены; точное соответствие бинарников checkout не подтверждено build hash.  
Источник шага 16: `logs.zip` 2026-12-02/04 (`trading/trades/exchange/ai/ai-native/news`, 18 файлов, +03:00). E1 JSONL/state-файлы снова не предоставлены; build/config hash зафиксированы шапкой и постоянны во всех прогонах.

## 1. Что подтверждено

Текущий baseline по логам 02–04.12 (детали и счётчики — §1b; исторический baseline 28–29.11 — §1a):

- Demo + REAL ORDERS; build/config/GPU заморожены; 3 прогона ≈16.7 ч суммарно, максимум непрерывно ~9.3 ч — soak-критерий ≥24 ч не выполнен.
- EngineOnly/Shadow: все `ENGINE-SIGNAL action=Hold` (max prior 0.46 < 0.55), bot-входов нет; модель загружена, но `AI-INFERENCE=0`, `inference_samples=0` — Shadow ни разу не вызывался, utility не измерена.
- External BTCUSDT: Confirm-подхват `mytrades-vwap`, каноническая identity, OCO/trailing, биржевой SL офлайн → однократное применение fill после рестарта → запрет re-adoption. Первый runtime-подтверждённый сквозной сценарий Blocker 8; E1 JSONL для сверки net R не предоставлен.
- P0.3a park/resume/reconnect-budget подтверждены; ENJ/STRAX/DASH по-прежнему молчат по kline при свежем depth — первопричина не установлена.
- Телеметрия шага 15 работает: `RUN-HEADER`, `RESOURCE-HEARTBEAT`, dedup `repeats/escalation`, алерты; выявлены артефакты прогрева (модель блокирует первый цикл, MEMORY-GROWTH на загрузке) и Blocker 9 (вечный unresolved legacy lifecycle).
- User-data `410` → polling fallback каждый старт; `RECON-FAIL` 0/0/1 (`-1021` 04.12, восстановление ~1 мин); `429/-1003/-1127/-2010/-2011` не наблюдались.

Исторический baseline по логам 28–29.11 (шаг 12):

- Demo-окружение, REAL ORDERS, не Paper; user-data stream `410` → explicit `POLLING-FALLBACK` 20 с.
- EngineOnly/Shadow: LLM не применялся к принятому решению; 29.11 два late-veto BTTC (~15.9/10.1 с) не повлияли на исход, кандидаты уже отклонены liquidity gate.
- Active universe: **7 пар** BTTC/DOGE/DASH/XRP/ENJ/STRAX/BNB; BTC/ETH benchmark, USDC/FDUSD stablecoin, FLR `exchange_not_trading` исключены. Прежний baseline «5 пар, BTTC/STRAX отключены» к этим логам не относится.
- OCO submit/accept и trailing replacement для external DASH подтверждены REST-ответами 28.11; новых bot entry fills 28–29.11 нет.
- Risk-state restore, equity/free/locked и `valuation_complete=True` наблюдались; ложной просадки 50% нет. Изменение equity/daily PnL не является net outcome стратегии.
- REST-прогрев отделён от live confirmation, но per-symbol recovery всё ещё вызывает quarantine/resubscribe/reconnect churn.
- `[code]`-фиксы Phases 1.5–1.7 присутствуют в поведении частично (external Confirm, OCO, fail-safe evidence), но E1 identity/outcome/replay и soak-приёмка не закрыты.

## 1a. Runtime-аудит 2026-11-28/29 (шаг 12)

**Окно и валидность soak.** `trading-20261128`: 15:54:21–23:59:50, 7 стартов логгера, рестарты и разрывы; `trading-20261129`: 00:00:39–13:53:52, рестарт 12:13. Суммарно ~22 ч, но **не непрерывный ≥24 ч soak на замороженной версии**: менялись config hash (`e6a281f6…` → `01281bd1…`) и GPU/backend (RX590/Vulkan 23/41 → RTX3060 CPU-попытки → RTX3060/Vulkan 40/41). `build_hash`, `indicators=`/GateVersions и heartbeat working-set/private-bytes/handles в логах не найдены. Отдельного `ai` inference-канала нет; `ai-native` содержит только загрузку/буферы llama.cpp.

**Счётчики — сырые строки `trading`, repeats не разворачивались; `trading` и `trades` не суммируются.**

| Класс | 28.11 | 29.11 | Вывод |
|---|---:|---:|---|
| PRE-SCORE / ENGINE-SIGNAL | 695 / 628 | 212 / 183 | Сигналы есть, достоверных новых входов нет |
| OUTCOME | 3397 | 1694 | 28: market-data 1684, execution-state 1016, HOLD 695, КУПЛЕНО 1 (external), ЗАКРЫТО 1; 29: market-data 1482, HOLD 207, liquidity 5 |
| RECON-FAIL | 159 | 0 | 28: 156 unknown/mismatched decision, 1 `-1021`, 1 concurrent enumeration, 1 invalid outcome |
| E1-EVIDENCE-DEFERRED / REPLAYED | 12 / 0 | 0 / 0 | Отложенная evidence не догнала факты в наблюдаемом окне |
| DATA-STALE / QUARANTINE / RESUBSCRIBE | 194 / 133 / 649 | 47 / 31 / 168 | ENJ/STRAX/DASH; escalation 22 / 3 |
| MONITOR-LAG | 104 (5.0–15.4 с) | 0 | Сопровождение DASH шло с лагом > порога 2 с |
| ENGINE-ENTRY / liquidity reject | 0 / 0 | 5 / 5 | BTTC candidates отклонены: avg volume 798/835 < 15000 quote |
| LLM-VETO-LATE | 0 | 2 | Shadow, >10 с, не применён; utility не измерена |
| HTTP non-200 (exchange) | 400×8, 410×5 | 400×2, 410×1 | `-1127`×5, `-2011`×2, `-1021`×1 на 28; `-1021`×2 на 29; 429/-1003 не наблюдался |

**Инцидент external DASH 28.11 (Blocker 8).** 21:06 `myTrades` lookback 72 ч отклонён `-1127`; adoption `Confirm` qty=4.995 entry=35.07 `basis=mark-price-estimate`. E1 присвоил `decision=external:external:<lifecycle>`; attach/protection writes отложены (`E1-EVIDENCE-DEFERRED`), reconcile падал по unknown/mismatched decision. OCO и 6 trailing replacements при этом приняты биржей. 21:40 — `InvalidOperationException: Collection was modified` в `E1Runtime.ReconcileAsync`. После рестартов созданы recovery-связки, но 23:32 Stop-Loss закрыл позицию единственным MARKET sell (id `810032499`, exit 35.14, fee 0.1755243); сразу `LedgerConflictException: Outcome quantity/risk/fee is invalid`, затем повторный `EXTERNAL-POSITION-DETECTED` того же qty с entry 35.14. Human PnL 0.1741 основан на оценочном entry и **не является validated net PnL**. Второй sell-order в exchange-логе отсутствует; повторный детект трактуется как stale balance/identity-проблема, а не доказанная фантомная продажа.

**Что остаётся открытым.** Исправить chunking `myTrades` ≤24 ч, каноническую external identity и durable recovery, валидацию/repair outcome при estimated entry и trailing stop выше entry, потокобезопасный снимок при reconcile, drain отложенной evidence, защиту от повторного adoption только что закрытого объёма. Закрыть per-stream isolation/backoff, build/formula/resource-телеметрию, затем повторить замороженный soak с fault-injection. E0/E1/soak/Shadow-utility не закрываются этим аудитом. Большая часть этого списка закрыта в коде шагом 13 и подтверждена runtime шагом 16 (§1b).

## 1b. Runtime-аудит 2026-12-02/04 (шаг 16, `logs.zip`)

**Окно и валидность soak.** Три прогона на одной замороженной версии (build `f524c06e1d3ac6c2` = `1.0.0+3a1bf6bee…`, config `41fad39b8927728c`, `formulas=indicators=2`, `candle_close_source=exchange-x-flag,clock-fallback`, RX590 GME/Vulkan 23/41, ctx 4096, KV F16):

| Прогон | Окно (+03:00) | Длительность | run_id |
|---|---|---|---|
| 1 | 02.12 19:47 → 03.12 01:53 | ~6.1 ч | `dfd3799d…` |
| 2 | 03.12 21:31 → 22:46 | ~1.3 ч | `dc2e75f7…` |
| 3 | 04.12 00:17 → 09:37 | ~9.3 ч | `85a7c25f…` |

Суммарно ≈16.7 ч; пауза 03.12 01:53→21:31 (~19.6 ч офлайн). Непрерывность проверена по `RESOURCE-HEARTBEAT` (максимальный разрыв внутри прогонов 60 с). **Критерий «≥24 ч непрерывно» не выполнен**, но заморозка версии/конфига/backend — выполнена впервые. E1 JSONL/state не предоставлены; `ai` inference-канал есть, но пуст по существу (ноль `AI-INFERENCE`).

**Счётчики — сырые строки `trading`; `trading`/`trades` не суммируются; repeats не разворачивались.**

| Класс | 02.12 | 03.12 | 04.12 | Вывод |
|---|---:|---:|---:|---|
| DECISION | 865 | 708 | 1905 | Все Hold; max prior 0.46 < 0.55; кандидатов на вход нет |
| E1-OUTCOME-ENTRY-EVIDENCE | 759 | 565 | 1677 | Один legacy BNB lifecycle на каждом круге recon — Blocker 9 |
| DATA-STALE / QUARANTINE / RESUBSCRIBE | 120 / 70 / 349 | 67 / 31 / 157 | 132 / 70 / 318 | ENJ/STRAX/DASH; churn не устранён, но изолирован |
| DATA-WS-RECONNECT / BUDGET-EXHAUSTED | 24 / 33 | 19 / 17 | 38 / 33 | Бюджет 6/6 уводит в карантин, не в разрыв сокета |
| QUARANTINE-ESCALATED / PARKED / RESUMED | 10 / 2 / 1 | 4 / 0 / 0 | 7 / 2 / 0 | Park: ENJ 02.12 21:09, STRAX 02.12 23:16, STRAX 04.12 01:26, ENJ 04.12 06:34; resume ENJ 02.12 21:19 |
| MEMORY-GROWTH | 28 | 39 | 53 | Все эпизоды — прогрев/загрузка модели; стационарный тренд 7.3 / −35.2 МБ/ч |
| WIDE-SPREAD / EXTERNAL-DUST | 11 / 10 | 13 / 9 | 24 / 15 | BTTC до 3.28 %; dedup repeats/escalation работает |
| RECON-FAIL | 0 | 0 | 1 | 04.12 04:58 `-1021`; восстановление за ~1 мин |
| WRN / ERR всего | 1914 / 12 | 1170 / 4 | 2879 / 10 | Доминируют Blocker 9 и data-churn |
| AI-INFERENCE / ENGINE-ENTRY / LLM-VETO | 0 | 0 | 0 | Shadow не вызывался; bot-входов нет |
| MONITOR-LAG / LOOP-STALL / E1-EVIDENCE-DEFERRED | 0 | 0 | 0 | Регрессий шага 12 не наблюдается |

**External BTCUSDT — фикс Blocker 8 подтверждён runtime.** 02.12 19:51 Confirm-подхват 0.00832 BTC, entry 60221.90 `basis=mytrades-vwap` (chunked `myTrades` сработал; `-1127` в логах нет), каноническая decision-запись `external:8853e524…` (`E1-EXTERNAL-DECISION`), OCO SL 57813.02/57639.58 TP 65401.35/65205.14 (`listId=4869583`) и trailing replace на 58277.96 (`OCO#4869584`) приняты биржей. Пока приложение было офлайн, биржевой SL исполнился (order `88071860322`, exit 58274.24). После рестарта 03.12 21:32: `EXCHANGE-FILL-APPLIED` один раз, без повторного MARKET; `EXTERNAL-TERMINAL-CLOSE` блокирует повторный детект того же объёма до подтверждения новой покупки историей. Human OUTCOME: pnl −16.6894 USDT (−3.23 %), fee 0.4848. Это первый external-вход с достоверной ценой входа из истории; **ledger-статус/net R по E1 JSONL не сверен** (файлы не предоставлены). Trailing-стоп остался ниже входа — прибыль не зафиксирована, но это рыночный исход, не дефект.

**Blocker 9 (новый): вечный unresolved legacy lifecycle.** BNB `7e5d3ba8…` (entry_qty 1.923, exit_qty 1.921, dust 1.92109417 — цифры внутреннего учёта требуют разбора) закрыт до окна логов; вход старше 72-ч lookback и не может быть подтверждён `myTrades`. Поведение по коду: `RecordEntryEvidenceGapAsync` пишет `Unresolved` + `EntryEvidenceIncomplete`, а `TrackEntryEvidence` замораживает входы только пока позиция жива — закрытый historical lifecycle входы не блокирует (это задумано и корректно). Но: (1) `E1-OUTCOME-ENTRY-EVIDENCE` повторяется на каждом обновлении outcome — 3001 сырая строка, E1-алерты не дедуплицируются by design; (2) `RECON-SUMMARY unresolved=0` считает только unknown order/position state и не отражает E1-unresolved — критерий soak «unresolved=0» проходит при фактически незамкнутом lifecycle; (3) пути операторского разрешения (manual entry price / архивация) нет — запись будет спамить вечно. Human OUTCOME BNB 02.12 (qty 0.00046358, pnl −1.0241, fee 1.0230) — legacy-оценка, не validated net PnL.

**P0.3a подтверждён, первопричина молчания — нет.** Эскалации несут `quarantined_total_s`/`next=park-after-2-more`; park однократен на эпизод; операторский resume ENJ 02.12 21:19 (`parked_s=571`, `entries_allowed=False` до live-подтверждения) сработал из UI. ENJ/STRAX/DASH молчат по kline все три дня при свежем depth (`DATA-STREAM-DIAG`: kline_last_age 44–126+ с, depth_last_age 0.5–13 с); 03.12 22:44 `DATA-RECOVERY-REJECTED stale-history` — REST тоже не приносит новых свечей. Гипотеза: на неликвидных Demo-парах kline-стрим легитимно молчит без сделок, порог 30 с карантинит здоровые тихие пары. Требуется REST-проба «свеча не менялась, потому что не было сделок» vs «стрим мёртв» и политика свежести по ожидаемой частоте обновлений.

**Артефакты прогрева и телеметрии.** (1) Загрузка модели 77–78 с (03.12 21:32:30→21:33:48; 04.12 00:18:48→00:20:05) выполняется до первой итерации цикла: `LOOP-HEARTBEAT-MISSING` 04.12 00:20:12 при engine-start 00:17:39 — watchdog сработал штатно, цикл восстановился сам; `loop_max_ms` 14228/6929 не атрибутирован фазе. (2) `MEMORY-GROWTH` 634.6 / 28692.3 / 254.8 МБ/ч — все эпизоды во время загрузки модели или сразу после рестарта (окно регрессии ловит скачок baseline); стационарный WS ~6.2–6.4 ГБ (17 слоёв CPU + native), тренд 7.3 и −35.2 МБ/ч — утечки не видно. (3) `-1021` 04.12 04:58:14 и 04:58:23: между ними `TIME-SYNC offset_ms=-20`, но второй запрос всё равно «1000ms ahead» → `RECON-FAIL` → `EXECUTION-STATE-BLOCKED`; восстановление к 04:59. Проверить единый источник offset для всех request-путей и resync+retry до фейла recon. (4) `exchangeInfo` HTTP-FAILED attempts=4 на старте 04.12 00:14 (транзиент, следующий старт успешен). (5) News-канал содержит только RUN-HEADER — ноль активности за 3 дня при `cv=True`; живость news-пайплайна не подтверждена. (6) Предупреждение «llama.cpp ≥ b9892 (#24812)» и control-looking token `</s>` при загрузке сохраняются во всех прогонах.

**Итог шага 16.** Заморозка и телеметрия состоялись; Blocker 8 и P0.3a получили первое runtime-подтверждение; soak по непрерывности не пройден; entry path, Shadow-utility, TP, kill-switch, 429/fault-injection не упражнялись. Новые задачи: Blocker 9, warmup-артефакты, `-1021` retry, news-liveness, причина kline-молчания.

## 1c. Runtime-аудит 2026-12-06/07 (шаг 18, `logs.7z`)

**Окно и валидность soak.** Один непрерывный прогон: 06.12 02:12:10 → 07.12 21:02:20 (+03:00), **42.84 ч**, pid 16020, run_id `7d407103…`. Непрерывность проверена по timestamp всего канала `trading`: максимальный разрыв **60 с**, разрывов >120 с нет, рестартов нет (единственный `RUN-HEADER stage=boot`). Пересечений 00:00 UTC — два. Заморозка: build `96e88ef5da6854e7` (`1.0.0+653ed008…`), config `8a04d5432206dc9d`, `formulas=indicators=2`, Demo/REAL ORDERS, RX590 GME/Vulkan 23/41, ctx 4096. **Критерий «≥24 ч непрерывно» выполнен впервые**; цель 48–72 ч не достигнута. Отклонения от протокола: `soak_mode=false` (ротация 50 МБ/30 файлов вместо soak-бюджета), запуск из `bin\Debug`; **E1 JSONL и `data/state` не предоставлены** — `tools/collect_soak.py` не использован, сверка fees/net R по ledger и external BTC 02–03.12 по JSONL из этого архива невозможна.

**Счётчики — сырые строки `trading` за 42.8 ч; `trading`/`trades` не суммируются; repeats не разворачивались.**

| Класс | Значение | Вывод |
|---|---:|---|
| DECISION / PRE-SCORE / HOLD | 7465 / 3965 / 3958 | Впервые появились кандидаты и входы |
| ENGINE-ENTRY → fills | 10 → 3 | DOGE/BNB/XRP исполнены; STRAX ×6 без fill; `ORDER-FILL-TIMEOUT` ×1 (первая попытка XRP) |
| E1-OUTCOME-ENTRY-EVIDENCE | 2 | Однократный алерт на изменение состояния (фикс Blocker 9 ✓); оба — XRP 15:48 |
| DATA-STALE / QUARANTINE / WS-RESUBSCRIBE | 534 / 30 / 450 | Churn на час ниже, чем 02–04.12; WS-DOWN/UP 47/47, RECONNECT 45, budget-exhausted 1 |
| DATA-KLINE-PROBE / PARKED / QUARANTINE-ESCALATED | 1410 / 0 / 0 | Quiet-политика шага 17 работает: тихие живые пары не карантинятся |
| MEMORY-GROWTH | 988 | Ступень +3.4 ГБ на первом инференсе + плато; см. Blocker 11 |
| WIDE-SPREAD | 858 | BTTC до 3.5 %; dedup repeats/escalation работает |
| EXECUTION-STATE-BLOCKED / E1-OUTCOME-ESTIMATE | 1506 / 750 | С 07.12 15:48 до конца окна — Blocker 10 |
| RECON-FAIL / MONITOR-LAG / LOOP-HEARTBEAT-MISSING | 0 / 0 / 0 | Регрессий шагов 12/16 нет |
| LOOP-STALL | 2 | 07.12 08:01:10 и 08:17:12 — обход символов >30 с во время entry-циклов; `loop_max_ms=85519` не атрибутирован фазе |
| WRN / ERR всего | 6522 / 11 | Доминируют Blocker 10 (execution-state) и MEMORY-GROWTH |
| AI-INFERENCE / inference_samples | 6 / 0 | Все cancelled; перцентили p50/p90/p99 слепы |
| 429 / -1003 / -1021 / -1127 | 0 | Weight ≤ ~1500/6000; `userDataStream` 410 только ×2 (было 410 за 3 ч 26.11) |

**Первые bot-lifecycle — путь P0.9/1.5 подтверждён на собственных позициях.**

| Symbol | Entry 07.12 | Exit | Итог |
|---|---|---|---|
| DOGE 18078 @0.04966 | 08:01:24, fee 16.885 DOGE, sellable 18061.115, OCO + trailing | Биржевой SL 08:51, 18061 @0.04964971 | pnl −17.94, fee 17.76; однократный `EXCHANGE-FILL-APPLIED`, остаток 0.115 dust, повторного MARKET нет |
| BNB 2.363 @464.72 | 08:15:48 | Биржевой SL 08:43, 2.361 @461.04088522 | pnl −9.68, fee 0.99; однократный fill applied, остаток 0.00022775 dust |
| XRP 1401 @0.7838 | 08:22:05, fee 1.401 XRP, sellable 1399.599, OCO 1399.5 (хвост 0.099) | 09:11 `NoExchangeProtection`; 15:48 операторский Manual IOC 1399.5 @0.7883 | pnl +3.79, fee 2.50, остаток 0.099 < minQty; **E1 unresolved** (Blocker 10) |

Human OUTCOME не является validated net R; E1 JSONL для сверки нет. TP-ветка, kill-switch, 429, рестарт с позицией не упражнялись.

**Blocker 10 (новый): собственные ордера распознаны как external.** Хронология: DOGE entry принят биржей 08:00:41 (`ACCEPTED id=2580172892`), но recon 08:01:00/08:01:20 классифицирует resting-ордер `e1-6c086440…` как `EXTERNAL-ORDER … поставлен не ботом`; то же для BNB `e1-4f807d1b…` (08:15:40) и XRP `e1-ba22beb4…` (08:17:00–08:17:40). `e1_unresolved` растёт 0→1→2→3 ровно в эти минуты — три фантомных external lifecycle. Причина, согласующаяся с кодом: `ReconciliationService.BotClientIdPrefixes = { mkt-, ent-, cls-, oco-, sl-, tp- }` (`ReconciliationService.cs:160`) **не содержит `e1-`**, который E1 entry-path использует для clientOrderId. У XRP первая попытка (08:16:42) получила `EXEC-INTENT-NOT-FOUND: exchange does not know origClientOrderId` (08:16:43, `ExecutionQueue.cs:207`) пока ордер ещё жил на бирже; вторая попытка 08:22:02 исполнилась за 3 с, и recon 08:22:06.070 сделал `RECON-ADOPT … подхвачена сиротская позиция qty=1401` (полный fill вместо sellable 1399.599) через 3 мс после записи `PROTECTION` движком, сразу отменил и переставил OCO. В 09:11:31 — `CLOSE-TRIGGER NoExchangeProtection`. Операторский Manual close 15:48:26 закрыл 1399.5, но outcome попал в lifecycle `5cf534fb…` без биржевого entry-evidence: `E1-OUTCOME-ENTRY-EVIDENCE entry_qty=1401 exit_qty=1399.5 dust=1399.4873` (**dust ≈ exit — расчёт неверен**, реальный остаток 0.099; ср. legacy-цифры Blocker 9), `EXECUTION-STATE-BLOCKED e1:entry-evidence-gap` + `unknown-order-or-position-state:1`. С 15:48 до конца окна (**5.2 ч**) все входы заблокированы (`OUTCOME stage=execution-state` до repeats=552, escalation=10 — dedup работает, блок не разрешается). Первый `execution-state` блок появился ещё в 08:43:36 (`unknown-order-or-position-state:1`, сразу после SL BNB).

**Память — Blocker 11 (кандидат).** Профиль working set: 6286.7 МБ на старте (модель загружена фоном за 5.4 с), 6533 (06.12 06:13), 5427 (14:13), 5581 (21:20) → **8967 (21:30)** — ступень **+3.4 ГБ точно на первом Shadow-инференсе** (21:24:08→21:24:56, 48.6 с, cancelled); далее плато 8.9–9.5 ГБ, последние ~20 ч ≈ +15 МБ/ч. GC heap 410.6→728.8 МБ, private 7017.8→7513.8 МБ — рост вне управляемой кучи (KV/compute-буферы llama.cpp на первом инференсе?). Это **не монотонная утечка**, но ступень не атрибутирована и не заложена в бюджет; 988 алертов `MEMORY-GROWTH` (пиковые оконные тренды до 169 МБ/ч при пороге 150) не отличают ступень/флуктуацию от утечки и не дедуплицируются.

**Shadow/LLM.** 6/6 инференсов `cancelled`, `generation_ms=0`: STRAX ×3 (48.6 / 11.1 / 10.7 с), DOGE/BNB/XRP по одному (~10.7–10.9 с) — бюджет ~10 с не покрывает генерацию 14B Q4 на RX590; verdict не получен ни разу. `inference_samples=0` → p50/p90/p99/max в heartbeat нулевые, алерт `INFERENCE-P90-HIGH` слеп (Phase 2.6/7.1). Цена Shadow уплачена полностью (baseline ~6.3 ГБ + ступень 3.4 ГБ), польза нулевая.

**Фиксы шага 17 — runtime-подтверждение.** Фоновая загрузка модели (`MODEL-LOAD-START/COMPLETE`, elapsed 5.4 с на тёплом кэше), `MEMORY-BASELINE-RESET`, `LOOP-HEARTBEAT-MISSING=0`; `-1021`/`-1127`/`RECON-FAIL` = 0; news-liveness `alive=True providers_available=1` (NEWS-REQ/NEWS-POLL присутствуют); E1-алерт однократен; `e1_unresolved` виден в RECON-SUMMARY; legacy BNB `7e5d3ba8…` в логах отсутствует (`e1_unresolved` стартовал с 0 — разбор до окна); quiet-probe: ENJ `last_trade_age_s=502`, REST-свеча совпадает с локальной → `quiet-no-trades` без quarantine/park. Операторский UI разбора (manual-entry/archive) в окне напрямую не упражнялся.

**Fault-injection.** Только спонтанный: ручное закрытие ✓, dust ✓ (external DOGE 1 монета; XRP хвост 0.099), биржевые SL ✓, quiet-kline ✓, OCO trailing churn ✓. Не проведены: рестарт с позицией, дрейф часов, 429, гонка отмены OCO, сценарии Blocker 8 (реальных external-покупок в окне не было — external-путь не упражнялся).

**Итог шага 18.** П. 10: непрерывность ≥24 ч / заморозка / UTC ✓ (42.8 ч), артефакты и плановый fault-injection ✗. П. 11: **FAIL** — `unresolved=1`, `e1_unresolved=3`, память не плоская (ступень), Shadow-польза 0, fees/net R по JSONL не сверены; formal close Phase 2/3 не выполняется. Новые задачи: Blocker 10 (распознавание собственных ордеров + фантомные lifecycle + dust-расчёт + вечный entry-freeze), Blocker 11 (атрибуция ступени памяти), телеметрия отменённых инференсов, артефакты soak.

## 2. Главные блокеры

### Blocker 1: фантомная позиция после биржевого выхода

DOGE OCO исчезла, USDT-баланс изменился, но локальная позиция не была уменьшена/закрыта. Последующие close пытались продать уже проданный объём. Это блокирует E0/E1.

**Требование:** любое исчезновение OCO разрешается через биржевую историю до изменения локального lifecycle; уже проданный объём не предлагается к продаже повторно.

### Blocker 2: recovery одного символа раскачивает общий WS

ENJ/DASH recovery вызывает repeated resubscribe/reconnect и затрагивает здоровые пары.

**Требование:** per-symbol isolation, dual kline/depth freshness, bounded reconnect/backoff, operator escalation, healthy-symbol progress preserved.

Подтверждение 2026-11-27: DASH `stale-kline` → `ws-disconnected` → `DATA-QUARANTINE 300 s` в 16:51–16:56, `MONITOR-LAG` 5.1–15.3 s при пороге 2 s, 133 × `DATA-STALE`, 82 × `DATA-QUARANTINE`, 84 × `DATA-WS-RECONNECT` за прогон. Сопровождение открытой позиции шло на протухших данных.

Подтверждение 2026-11-28/29 (шаг 12): churn сохраняется. 28.11: ENJ 82 quarantine/265 resubscribe, STRAX 30/171, DASH 21/210; 22 operator escalation; `MONITOR-LAG` до 15.4 с при сопровождении external DASH. 29.11: 31 quarantine/168 resubscribe/3 escalation, снова ENJ/STRAX/DASH. Часто depth свежий, kline молчит. `[accept]` Phase 1.3 не закрыт.

Подтверждение 2026-12-02/04 (шаг 16): изоляция работает — park/resume/budget подтверждены runtime (§1b), здоровые пары не теряют freshness, `MONITOR-LAG=0`. Но churn по ENJ/STRAX/DASH не устранён: 120/67/132 `DATA-STALE`, 70/31/70 quarantine, 349/157/318 resubscribe за три дня; первопричина молчания kline не установлена (гипотеза: легитимное молчание неликвидных Demo-пар без сделок + порог 30 с). `[accept]` Phase 1.3 остаётся открытым в части первопричины и политики свежести.

Подтверждение 2026-12-06/07 (шаг 18, §1c): quiet-политика шага 17 работает — 1410 `DATA-KLINE-PROBE`, вердикт `quiet-no-trades` подтверждён REST-пробой (ENJ: сделок нет 502 с, REST-свеча совпадает с локальной), `PARKED=0`, `QUARANTINE-ESCALATED=0`, `MONITOR-LAG=0`. Churn на час ниже, чем 02–04.12 (534 DATA-STALE / 30 quarantine / 450 resubscribe / 45 reconnect за 42.8 ч, budget-exhausted ×1). Первичная гипотеза подтверждена: молчание kline на неликвидных Demo-парах — отсутствие сделок, а не мёртвый стрим. Остаток `[accept]`: жёсткий потолок молчания и мёртвый стрим в fault-injection не упражнялись.

### Blocker 3: нет достоверного net outcome ledger

Изменение USDT-баланса не является net PnL. Нет связанной цепочки entry/protection/exit/fees/net R.

**Требование:** E1 machine-readable ledger с реальными fills, комиссиями, protection resolution и idempotent outcomes.

**Статус после шага 12:** `[partial]`. Контракты/runtime wiring есть, но 28.11 external DASH показал unknown/mismatched decision, deferred evidence без replay, invalid outcome после close и повторный детект объёма. Human OUTCOME и balance delta не принимаются как net R. E1 JSONL для сверки не предоставлен.

### Blocker 4: E0 не закрыт

Нет подтверждённого сквозного Demo acceptance: entry fill → OCO → SL/TP/partial → recon → restart → risk-state → kill-switch → fees/net R.

### Blocker 5: одна позиция продавалась 17 раз (лог 2026-11-27, DASHUSDT)

Факт по `trades.json` и `trading-20261127.txt`:

- Вход один: `16:45:52` LIMIT_MAKER 36.82, исполнено **1.267 из 19.038** (6.7 %), `ORDER-FILL-TIMEOUT 60 s`, остаток отменён, позиция открыта на частичный объём.
- `17:22:06` законный `Stop-Loss` → MARKET 36.6719, net **−0.2353 USDT**.
- Далее **16 повторных принудительных закрытий** той же позиции: `17:30:14`–`17:35:04`, причина `NoExchangeProtection`, цены 36.54 → 36.14, каждые 20 с.
- Итог: 17 записей DASH с одинаковым `EntryPrice 36.82`, продано **20.522 DASH при купленных 1.267**, комиссии 0.76, net **−8.87 USDT**, из них **−8.64 — цикл повторных закрытий**, а не рынок.
- Механика: close-филл `exchange:807229690:34932945` не записывался в E1 (`LedgerConflictException`) → `ApplyExchangeFillAsync` бросал исключение → позиция не помечалась закрытой локально → reconcile видел «открытая позиция без биржевой защиты» → новый принудительный MARKET.
- Продан объём, которого не было на балансе: Demo принимал такие ордера. На Live это отказы либо реальная короткая позиция.

**Требование:** закрытие lifecycle идемпотентно и не зависит от успеха записи evidence; принудительный MARKET сверяется с фактическим балансом актива; повторный reconcile не создаёт новый sell-order по уже закрытой позиции.

**Статус:** `[code]` первопричина (идемпотентность fills) устранена; `[code]` 2026-11-28 защита в глубину и баланс-контроль внесены (Phase 1.5, шаг 7); `[accept]` Demo-регрессия повторного закрытия остаётся открытой.

### Blocker 6: конфликт идентичности E1 глушил reconcile и защиту

Логи 2026-11-27 15:51–17:22: `RECON-FAIL … Conflicting immutable E1 identity` каждые 20 с → `EXECUTION-STATE-BLOCKED entries_allowed=false` по всем 7 парам; конфликт по outcome позиции ломал постановку/замену OCO → «позиция БЕЗ биржевого стопа» → аварийное закрытие → dust.

Причины: правило замены outcome разрешало единственный переход `Unresolved → final` и запрещало уточнение открытой записи, хотя runtime пишет outcome на каждое событие защиты; повторная запись финального outcome считалась конфликтом, а не no-op.

**Статус:** `[code]` исправлено (Phase 2.3/2.4). В прогоне 17:22–22:02 `RECON-FAIL` = 0, конфликтов outcome = 0. Остаток: 7931 конфликт fills (Blocker 5) и 1 × `RECON-ADOPT-FAIL … E1 identity is required`.

### Blocker 7: ручные покупки невидимы для защиты и kill-switch

Подхват «сиротских» позиций (`ReconciliationAdoptOrphanPositions=true`) работает только из двух источников: журнал намерений бота (execution journal) и ордера с фирменными префиксами `clientOrderId` (`mkt-`, `ent-`, `cls-`, `oco-`, `sl-`, `tp-`). У ручной покупки нет ни того, ни другого → позиция не создаётся → никаких SL/TP, OCO-защиты, трейлинга и пересмотра по ней не будет.

- Ручной лимитный ордер классифицируется как `EXTERNAL-ORDER`: поставлен не ботом — не трогаем — бот его не отменит и не будет сопровождать.
- Kill-switch (`KillSwitchAutoCloseOnRiskBreach=true`) закрывает только позиции из `positions.json` — вручную купленные монеты не будут проданы даже при панике.

**Требование:** управляемый подхват external-позиций с согласием оператора, защитой только свободного объёма, per-symbol ledger бот/external и включением в риск-учёт и kill-switch. Внешние ордера по-прежнему не отменяются. Решение — Phase 1.7; предусловие — закрытый P0.9.

**Статус после шага 12:** `[code]` + `[runtime]` частично: Confirm-подхват, OCO/trailing и risk-учёт наблюдались, но lifecycle/E1 не замкнут (Blocker 8). Fault-injection приёмка остаётся открытой.

### Blocker 8: external adoption ломает E1 identity/outcome и историю fills (логи 2026-11-28)

Факты: `myTrades` с lookback 72 ч отклоняется Binance `-1127` (>24 ч между start/end) → fallback `mark-price-estimate`; external decision получает double prefix `external:external:`; attach/protection evidence откладывается и не replay-ится в окне; reconcile падает по unknown/mismatched decision и один раз по concurrent enumeration; после единственного MARKET close outcome отклоняется как `quantity/risk/fee is invalid`, а тот же external-объём детектится снова. Повторного sell-order в логах нет, но terminal lifecycle и net outcome не доказаны.

**Требование (шаг 13, 2026-12-02 — реализовано в коде):**
- `[code]` Реконструкция VWAP: `MyTradesHistoryReader` + `MyTradesWindowPlanner` режут lookback на окна ≤24 ч (дефолт 23 ч), насыщенное окно (ответ = limit) дробится пополам до 1 минуты, `-1127` тоже дробит окно, трейды дедуплицируются по id и сортируются по (time,id). Полнота (`IsComplete`: нет потерянных окон/насыщения/исчерпанного бюджета) возвращается вызывающему: `mytrades-vwap` ставится только при покрытии объёма дочитанной историей, иначе явный `mark-price-estimate` + `EXTERNAL-ENTRY-INCOMPLETE`/`EXTERNAL-ENTRY-ESTIMATED`. Fee/trade evidence не теряется: покупки уходят в E1 как `ExchangeTrade`-филлы.
- `[code]` Каноническая identity: `ExternalIdentity` даёт `external:{lifecycle}` и для intent, и для decision (один префикс), legacy `external:external:…` сворачивается (`E1-IDENTITY-NORMALIZED`) без изменения lifecycle/entry intent — уже записанные outcome-строки остаются валидными. `EnsureExternalDecisionAsync` создаёт собственную decision-запись (`gate_stage=external-adoption`) идемпотентно, поэтому `EnsureOutcomeDecisionLinkAsync` больше не плодит recovery-связки на каждом круге.
- `[code]` Entry-evidence external: `ExternalEntryAllocation.SelectForQuantity` берёт самые свежие покупки, помещающиеся в подхваченный объём (реальный трейд не режется на части), `E1Runtime.RecordExternalEntryAsync` пишет их с комиссией и конверсией base-fee по цене того же филла. Без покрытия — `EXTERNAL-ENTRY-EVIDENCE-PARTIAL`, outcome остаётся unresolved.
- `[code]` Outcome validation/repair: наблюдаемый exit при неподтверждённом входе пишется как `Unresolved` + `EntryEvidenceIncomplete` (`E1-OUTCOME-ENTRY-EVIDENCE`), а не бросает `LedgerConflictException`; `JsonE1Ledger` пропускает правило `exit+dust ≤ entry` только для таких незакрытых записей и запрещает `Closed` с этим флагом. Initial risk считается только при стопе на убыточной стороне входа (`E1-RISK-INVALID`), иначе net R не публикуется. Новое поле сериализуется только когда true — payload hash старых строк не меняется. `IsStatisticallyUsable` исключает такие записи.
- `[code]` Потокобезопасность: `Position.SnapshotProtection()` (lock вокруг `SetProtection`/истории) используется в `E1Runtime.ReconcileAsync` и в outcome — «Collection was modified» устранён. Догон evidence: bounded attempts (`MaxEvidenceAttempts=8`), затем dead-letter `E1-EVIDENCE-ABANDONED` (хранится, не теряется молча) + freeze входов; `E1-EVIDENCE-REPLAYED` при успехе.
- `[code]` Запрет re-adoption: терминальное закрытие external/Mixed пишет `ExternalTerminalCloseRecord` в `external_positions.json` (`EXTERNAL-TERMINAL-CLOSE`, lifetime exit + exit orderId в `BotOrderIds`). Детект сверяется с биржевой историей после момента закрытия: `EXTERNAL-READOPT-BLOCKED` (stale balance), `EXTERNAL-READOPT-CONFIRMED` (новая посторонняя покупка), `EXTERNAL-READOPT-EXCESS` (остаток больше проданного). Проверка троттлится `ExternalReadoptVerifyCooldownSeconds`.
- `[code]` Freeze входов: `ReconciliationService` учитывает не только `EvidencePendingCount`, но и dead-letter и число lifecycle с неподтверждённым входом (`E1-OUTCOME-ESTIMATE`); защита и закрытие продолжают работать.
- `[accept]` Fault-injection: manual buy → Confirm adopt → OCO/trailing → restart → SL/MARKET close → один terminal outcome → нет повторного candidate/sell; lookback >24 ч; stale balance; concurrent reconcile. Юнит-тесты `Blocker8ExternalLifecycleTests.cs` добавлены, не запускались.

**Статус после шага 16 (логи 02–04.12):** `[runtime]` частично подтверждён на external BTCUSDT: `mytrades-vwap` без `-1127`, каноническая identity, OCO/trailing приняты, биржевой SL офлайн → однократный `EXCHANGE-FILL-APPLIED` после рестарта → `EXTERNAL-TERMINAL-CLOSE` блокирует re-adoption; `RECON-FAIL`/`LedgerConflict`/`E1-EVIDENCE-DEFERRED` ≈ 0. Не закрыто: сверка E1 JSONL (не предоставлен), сценарии estimated entry/stale balance/concurrent reconcile fault-injection, TP-ветка. Остаток выделен в Blocker 9.

### Blocker 9: вечный unresolved legacy lifecycle спамит лог и невидим для soak-критерия (логи 02–04.12)

Факты: BNB lifecycle `7e5d3ba8…` закрыт до окна логов, вход (1.923 BNB) старше 72-ч lookback `myTrades` и не может быть подтверждён историей. `RecordEntryEvidenceGapAsync` корректно пишет `Unresolved` + `EntryEvidenceIncomplete` и не блокирует входы для уже закрытой позиции (`TrackEntryEvidence` учитывает только живые позиции) — это задумано. Но наблюдаемое поведение неприемлемо для soak:

- `E1-OUTCOME-ENTRY-EVIDENCE` повторяется на каждом круге recon/reconcile-refresh: 759 + 565 + 1677 = **3001 сырая строка** за ~16.7 ч, доминирующий источник WRN. E1-алерты не дедуплицируются by design — для терминальных записей это обернулось вечным спамом.
- `RECON-SUMMARY unresolved=0 entries_allowed=True` считает только unknown order/position state (`_unresolvedStateReasons`) и не отражает E1-unresolved outcomes: критерий приёмки «unresolved=0» проходит при фактически незамкнутом lifecycle.
- Нет операторского пути разрешения: запись не стареет, не архивируется и не принимает manual entry — она останется unresolved навсегда.
- Внутренние цифры требуют разбора: exit_qty=1.921 при dust=1.92109417 (dust ≈ exit) — похоже на legacy-запись до фикса; human OUTCOME BNB (pnl −1.0241) не является validated net PnL.

**Требование:**
- `[todo]` `E1-OUTCOME-ENTRY-EVIDENCE` для терминального lifecycle — один раз на изменение состояния (или LogGate-подобный dedup с эскалацией по времени), а не на каждый refresh.
- `[todo]` Операторское разрешение: manual entry price (`basis=manual`, как в external adoption) с пересчётом outcome, либо явная архивация `unresolved-archive` (запись остаётся в ledger, исключается из активных предупреждений и статистики).
- `[todo]` `RECON-SUMMARY` и отчёт soak: отдельный счётчик `e1_unresolved` (число lifecycle с `EntryEvidenceIncomplete`/незакрытым outcome) рядом с существующим `unresolved`; критерий soak проверяет оба.
- `[todo]` Разобрать legacy-запись BNB `7e5d3ba8…` по биржевой истории/ручным вводом и зафиксировать результат в ledger.
- `[accept]` Повторный soak: нет повторяющегося одинакового E1-алерта по одному lifecycle; `e1_unresolved` виден и равен 0 после разбора.

**Статус после шага 18 (логи 06–07.12, §1c):** `[runtime]` фиксы подтверждены — `E1-OUTCOME-ENTRY-EVIDENCE` однократен на изменение состояния (2 строки за 42.8 ч вместо 3001 за 16.7 ч), `e1_unresolved` присутствует в RECON-SUMMARY и виден критериям soak, legacy BNB `7e5d3ba8…` в логах отсутствует (`e1_unresolved` стартовал с 0 — по-видимому, запись разобрана до окна; прямого подтверждения операторского действия в логах нет). Критерий «`e1_unresolved=0` в конце» всё равно не выполнен: новые unresolved созданы Blocker 10 (фантомные external lifecycle из собственных ордеров), а не legacy-записью. Операторский UI разбора в окне напрямую не упражнялся.

### Blocker 10: собственные entry-ордера распознаны как external → фантомные lifecycle и вечный entry-freeze (логи 06–07.12)

Факты (§1c): все три собственных resting LIMIT_MAKER-входа классифицированы recon как `EXTERNAL-ORDER … поставлен не ботом` (DOGE `e1-6c086440…` 08:01:00 — через 19 с после `ACCEPTED id=2580172892`; BNB `e1-4f807d1b…` 08:15:40; XRP `e1-ba22beb4…` 08:17:00–40). `e1_unresolved` 0→1→2→3 ровно в эти минуты — три фантомных external lifecycle, которые не замыкаются собственными fills. У XRP: `EXEC-INTENT-NOT-FOUND` (08:16:43) по ордеру, который ещё жил на бирже; после fill второй попытки — `RECON-ADOPT` собственной позиции (08:22:06.070, qty=1401 — полный fill вместо sellable 1399.599) через 3 мс после записи `PROTECTION` движком, с немедленной отменой/перестановкой OCO; 09:11 `NoExchangeProtection`; операторский Manual close 15:48 попал в lifecycle `5cf534fb…` без entry-evidence (`dust=1399.4873` при реальном остатке 0.099 — расчёт dust неверен) → `EXECUTION-STATE-BLOCKED e1:entry-evidence-gap + unknown-order-or-position-state:1` → **входы заблокированы 5.2 ч до конца окна**, `OUTCOME stage=execution-state` repeats до 552 / escalation 10.

Причина, согласующаяся с кодом: `ReconciliationService.BotClientIdPrefixes = { "mkt-", "ent-", "cls-", "oco-", "sl-", "tp-" }` (`ReconciliationService.cs:160`) не содержит префикс `e1-`, который E1 entry-path использует для clientOrderId; распознавание «свой/чужой» разведено по разным механизмам (префиксы — для external-ордеров, intent-журнал — для orphan-adopt) и расходится. Точный внутренний путь фантомных lifecycle и вечного блока требует разбора кода — правка плана по логам, код не изменялся.

**Требование:**
- `[code]` Единый источник распознавания собственных ордеров: все актуальные bot-префиксы (включая `e1-`) + durable intent-журнал + `BotOrderIds`; регрессионный тест «resting own entry ≠ EXTERNAL-ORDER».
- `[code]` Гонка `EXEC-INTENT-NOT-FOUND`: запрос по `origClientOrderId` до фактической постановки ордера не должен объявлять intent потерянным; bounded retry/ожидание подтверждения submit.
- `[code]` Orphan-adopt не подхватывает позицию текущего процесса во время entry/OCO-wiring (guard гонки); объём подхвата — sellable, не полный fill.
- `[code]` Фантомные external lifecycle (предотвращение — шаг 19; авто-замыкание `E1-PHANTOM-RECLASSIFIED` — шаг 20; операторский UI сохранён) из собственных ордеров замыкаются сверкой с собственными fills либо разрешаются оператором через UI; `e1_unresolved` не растёт от своей же торговли.
- `[code]` Исправить расчёт dust в entry-evidence outcome (`dust ≈ exit` при остатке 0.099; ср. Blocker 9 legacy-цифры).
- `[code]` Entry-freeze по `entry-evidence-gap` закрытой позиции не должен держаться вечно: разобраться, почему блок жил 5.2 ч после terminal close (`TrackEntryEvidence` задуман только для живых позиций), и дать операторский путь снятия.
- `[accept]` Fault-injection: post-only вход, resting дольше интервала recon → нет `EXTERNAL-ORDER`/фантомов; manual close → один terminal outcome с evidence; повторный soak с `e1_unresolved=0` в конце.

### Blocker 11 (кандидат): неатрибутированная ступень памяти на первом инференсе и шумный MEMORY-GROWTH (логи 06–07.12)

Факты (§1c): working set 5581 МБ (06.12 21:20) → 8967 МБ (21:30) — ступень **+3.4 ГБ точно на первом Shadow-инференсе** (21:24, 48.6 с, cancelled); далее плато 8.9–9.5 ГБ, последние ~20 ч ≈ +15 МБ/ч. GC heap за прогон +318 МБ, private +496 МБ — рост вне управляемой кучи. Монотонной утечки не видно, но: (1) ступень не атрибутирована (KV/compute-буферы llama.cpp? Vulkan staging?) и не заложена в бюджет машины; (2) 988 алертов `MEMORY-GROWTH` за 42.8 ч (оконные тренды до 169 МБ/ч при пороге 150) не отличают разовую ступень/флуктуацию от утечки и не дедуплицируются — soak-критерий «плоский тренд» без атрибуции ступени не проверяем.

**Требование:**
- `[code]` Атрибуция ступени: `NATIVE-ALLOC-PHASE` (веса/контекст, замер на границах аллокаций) + `MEMORY-PLATEAU` (веса+контекст+первый инференс) + `MEMORY-ATTRIBUTION` (ожидание из GGUF vs наблюдаемый шаг, `unattributed_mb`); ожидаемое плато и бюджет WS машины — `docs/LOGGING.md`:.instrument native/KV-аллокации до/после первого инференса; задокументировать ожидаемое плато (baseline весов + KV/буферы ctx 4096) и бюджет WS целевой машины.
- `[code]` `MEMORY-GROWTH`: сброс baseline после первого инференса (по аналогии с warmup-reset шага 17) и dedup/эскалация вместо ежеминутных повторов; алерт должен ловить утечку, а не разовую аллокацию.
- `[accept]` Повторный soak 48–72 ч: после первого инференса тренд плоский, без OOM/деградации; пиковый WS в бюджете машины.

---

# Часть III. Единый активный план

## Phase 0. Консолидация документации

**Статус:** `[code]` этот документ.

Задачи:

- `[x]` Собрать предыдущие/текущие/будущие планы в один мастер-план.
- `[x]` Сохранить исходные документы как исторический источник.
- `[x]` Указать один активный порядок работ.
- `[todo]` После каждого следующего рабочего шага обновлять статус в этом файле, а не создавать новую параллельную очередь.

## Phase 1. Закрыть safety-блокеры до статистики

**Цель:** система не создаёт фантомные позиции, не раскачивает общий WS из-за одного символа и не останавливается навсегда из-за внешнего I/O.

### 1.1 P0.9 runtime: восстановить фактический DOGE exit

**Статус:** закрыт 2026-11-28 явным решением заказчика («будем считать P0.9 закрытым»). Это операторская приёмка, а не подтверждение биржевой историей; пункты ниже сохранены как аудиторский след. Предусловие Phase 1.7 считается выполненным.

- `[runtime]` Через Demo order/trade history восстановить orderId, fills, fees, причину расхождения — снято требование решением заказчика.
- `[x]` Не отправлять новые ордера в рамках документационного аудита.
- `[runtime]` Зафиксировать факт: биржевой exit был применён к локальной позиции один раз — принято решением заказчика.

### 1.2 P0.9 acceptance

Регрессии ниже переносятся в soak/fault-injection сессии Phase 3.1 (рестарт с открытой позицией, гонка отмены OCO, dust) и в Demo-регрессию Phase 1.5 — отдельным блоком больше не блокируют очередь.

- `[accept]` Entry fill → OCO accepted → SL trigger → polling без user-data stream → позиция закрыта один раз, dust отдельно.
- `[accept]` То же для TP и partial protective fill.
- `[accept]` Гонка: fill перед cancel, cancel `-2011`, resolver находит fill.
- `[accept]` Повторный polling/restart не применяет fill второй раз.
- `[accept]` Lookup истории недоступен → entries frozen, alert; после восстановления состояние разрешено.
- `[accept]` Manual close после уже исполненного SL не создаёт новый sell-order.

### 1.3 P0.3a isolation/backoff (шаг 14, 2026-12-02)

Шаги 1–4 (per-stream диагностика, раздельная свежесть kline/depth, backoff карантина + single-flight reconnect, метрики/итоговый `entries_allowed`) были внесены ранее. Шаг 5 закрывает то, что они не закрывали: **backoff с потолком не прекращает цикл** — после `MarketDataQuarantineMaxSeconds` одинаковая последовательность «карантин → lift → REST → resubscribe → reconnect → карантин» повторялась бы вечно, а несколько молчащих пар (ENJ/STRAX/DASH в baseline 28–29.11) вместе рвали общий сокет каждый cooldown.

- `[code]` **Терминальная изоляция (park).** `MarketAnalyzer.Park/IsParked/TryResumeParked/GetParkedSymbols/GetIsolationSnapshot`: при серии карантинов ≥ `Trading:MarketDataQuarantineParkStreak` (дефолт 5, валидация [3;50]) символ изолируется: подписка снимается, recovery-цикл по нему останавливается, `IsDataFresh` возвращает `parked:{reason}`, входы запрещены. Ни истечение срока, ни живой тик, ни реконнект не выводят символ из изоляции — только команда оператора. Серия и накопленные секунды карантина эпизода видны в снимке изоляции.
- `[code]` **Подписка действительно снимается.** `BinanceWebSocketClient.UnsubscribeAsync/SubscribeAsync` (+ интерфейс): UNSUBSCRIBE/SUBSCRIBE по символу без разрыва сокета, набор URL-стримов и `_streamUrl` пересобираются, поэтому последующий реконнект **не возвращает** изолированную пару в подписку. Отказ UNSUBSCRIBE не отменяет изоляцию состояния (`DATA-SYMBOL-UNSUBSCRIBE-FAILED`).
- `[code]` **Бюджет общего reconnect.** `MarketReconnectBudget` (скользящее окно 1 ч, `Trading:MarketDataReconnectMaxPerHour`, дефолт 6, валидация [0;60], 0 = принудительный реконнект запрещён) поверх существующих cooldown+jitter+single-flight. Исчерпан → `DATA-RECONNECT-BUDGET-EXHAUSTED`, эскалация идёт в карантин/изоляцию символа, а не в новый разрыв сокета; причина карантина получает суффикс `:reconnect-budget-exhausted`.
- `[code]` **Эскалация не повторяется одинаково.** `DATA-QUARANTINE-ESCALATED` несёт `quarantined_total_s` и `next=park-after-N-more`; финал эпизода — однократный `DATA-SYMBOL-PARKED` (Error) с указанием, что возврат возможен только командой оператора.
- `[code]` **Здоровые пары не платят за молчащую.** Изолированный символ пропускается в `OnWebSocketDisconnected`/`OnWebSocketReconnected`, в циклах expiry-lift/протухания/pending-recovery и в очереди data-гейта; `TryResumeAfterReconnect` для здоровых пар с непрерывной сеткой сохранён (шаг 3).
- `[code]` **Операторский возврат.** `TradingEngine.ParkedSymbols`/`OnParkedSymbolsChanged`/`ResumeParkedSymbolAsync` + вкладка «Торговля»: список изолированных пар (серия, минуты изоляции, суммарный карантин, причина) и кнопка «Вернуть» с подтверждением. Возврат обнуляет серию, возвращает подписку и ставит символ на REST-прогрев; `DATA-SYMBOL-RESUMED` пишет `entries_allowed=false` — вход разрешится только после live-подтверждения kline+depth.
- `[code]` **Метрики.** `symbol parks` (в т.ч. по символам), `operator resumes`, `reconnect budget skips` в METRICS-сводке рядом с существующими cycles/causes/kept/reloads/streak/escalations.
- `[code]` **Регрессионные контракты** `MarketDataIntegrityTests`: терминальность park (expiry/тик/reconnect не возвращают), возврат оператором ≠ разрешение входа, изоляция ENJ/STRAX/DASH не стоит свежести DOGE/XRP/BNB, скользящий бюджет и нулевой бюджет, валидация конфига, метрики. **Не запускались** (сборки/тесты в этом шаге запрещены).
- `[code]` Механизм посимвольный, а не список «плохих» пар: он одинаково покрывает ENJ/STRAX/DASH и любую другую пару активного universe; причины молчания по-прежнему фиксируются `DATA-STREAM-DIAG`.

**Runtime-подтверждение (шаг 16, логи 02–04.12):** `[runtime]` эскалация с `quarantined_total_s`/`next=park-after-N-more`, однократный `DATA-SYMBOL-PARKED` на эпизод (ENJ 02.12 21:09, STRAX 02.12 23:16, STRAX 04.12 01:26, ENJ 04.12 06:34), операторский `DATA-SYMBOL-RESUMED` (ENJ 02.12 21:19, `entries_allowed=False` до live-подтверждения), бюджет reconnect 6/6 → карантин вместо разрыва сокета. Здоровые пары не теряют freshness (`MONITOR-LAG=0`). Первичные критерии изоляции выполнены; churn и первопричина молчания — нет.

- `[todo]` **Первопричина kline-молчания ENJ/STRAX/DASH.** `DATA-STREAM-DIAG` все три дня показывает свежий depth при молчащем kline; `DATA-RECOVERY-REJECTED stale-history` (03.12 22:44) — REST тоже не приносит новых свечей. Гипотеза: неликвидные Demo-пары легитимно не обновляют 15m-свечу без сделок, порог свежести 30 с карантинит здоровые тихие пары. Добавить REST-пробу «последняя свеча не изменилась, потому что не было сделок» (сравнение open/close/volume последней свечи + серверное время) против «стрим мёртв»; политика свежести kline должна учитывать ожидаемую частоту обновлений инструмента/окружения, а не только возраст тика. Порог/политика — версионируемый конфиг, не хардкод.
- `[accept]` После фикса политики: тихие, но живые пары не доходят до quarantine/park; мёртвый стрим по-прежнему детектится и изолируется.

**Осталось `[accept]` (Demo/fault-injection, не этот шаг):**

- `[accept]` Собрать per-stream диагностику ENJ/STRAX/DASH: kline/depth counters, last payload, subscribe ids/ack — и назвать причину молчания по фактам, а не по предположению.
- `[accept]` Healthy пары не теряют freshness из-за quarantine/изоляции одного символа (замер kept/reloads и stale-blocks по здоровым парам).
- `[accept]` Quarantine expiry → REST reload → live confirmation обоих стримов; entries запрещены на всём пути.
- `[accept]` Persistent silent symbol → backoff → park → операторский алерт; в логе нет бесконечного одинакового цикла, а `DATA-SYMBOL-PARKED` появляется один раз на эпизод.
- `[accept]` Общий reconnect single-flight/cooldown/jitter **и бюджет**: при трёх молчащих парах число принудительных реконнектов за час не превышает лимит, healthy progress preserved.
- `[accept]` Операторский возврат из UI: подписка возвращается, вход не разрешается до live-подтверждения; повторное молчание снова доходит до изоляции.
- `[accept]` Restart с изолированной парой: изоляция сейчас in-memory (после рестарта эпизод начинается заново с полным бюджетом) — подтвердить приемлемость или вынести в durable-state отдельной задачей.

### 1.4 Остальные P0 runtime

- `[accept]` Equity/free/locked/deposit/withdrawal: нет ложного PnL/risk.
- `[accept]` Kill-switch persist/engage/reset audit.
- `[accept]` Active entry не отменяется recon преждевременно.
- `[accept]` LLM роли Off/Shadow/VetoOnly/Explainer и late-veto не блокируют защиту.
- `[accept]` Symbol policy/direction mismatch/UI persistence.
- `[accept]` Transport fault-injection: timeout не останавливает цикл; orphan/watchdog видны.

### 1.5 Идемпотентность закрытия и запрет повторных продаж (Blocker 5)

- `[code]` `E1Runtime.RecordOrderAsync`: дедуп биржевых трейдов по `FillId` (`exchange:{orderId}:{tradeId}`) — переменная `existing` была загружена и не использовалась, повторный реплей писал тот же fill под другим payload.
- `[code]` `E1Runtime.RecordReportAsync`: та же проверка перед записью fill из executionReport.
- `[code]` 2026-11-28: пометка позиции закрытой/уменьшенной **не зависит** от успеха записи в E1. `E1Runtime` разделён на write-ahead entry path (fail-closed: `PrepareEntryAsync`/`RecordDecisionAsync`/`RecordEntryResultAsync`) и applied-fact path (fail-safe: `RecordOrderAsync`/`RecordReportAsync`/`RecordProtectionAsync`/`AttachPositionAsync`/`RefreshOutcomeAsync`). Сбой журнала → `E1-EVIDENCE-DEFERRED` + отложенная очередь (≤512) + replay в `ReconcileAsync` (`E1-EVIDENCE-REPLAYED`), идемпотентно по `FillId`/lifecycle. Пока evidence не догнала факты — `E1-EVIDENCE-PENDING` и freeze входов (`Trading:EvidenceFailureFreezesEntries`), защита и закрытие продолжают работать.
- `[code]` 2026-11-28: один terminal close на lifecycle. `Position.CloseInFlight` (in-memory, `[JsonIgnore]`, stale-сброс по `Trading:CloseInFlightStaleSeconds`) + реестр терминальных lifecycle в `TradingEngine` (`MarkLifecycleClosed`/`IsLifecycleClosed`) + `CloseClientOrderId`; `ClosePositionAsync` работает с живой записью менеджера, а не с устаревшей копией. Reconcile, monitor, manual и kill-switch проходят один шлюз; повторный sell-order по закрытому lifecycle не отправляется (`CLOSE-SKIPPED`). Бюджет принудительных закрытий: `Trading:ForcedCloseMaxAttempts=3`, `ForcedCloseCooldownSeconds=60` → `CLOSE-DEFERRED`, затем `CLOSE-FORCED-EXHAUSTED` + freeze входов вместо цикла MARKET каждые 20 с; счётчик обнуляется при восстановлении биржевой защиты.
- `[code]` 2026-11-28: перед принудительным MARKET сверяется фактический free-баланс базового актива (`GetLiveSellableQuantityAsync`): продаётся не больше, чем есть; недостача → `CLOSE-BALANCE-SHORTFALL` + dust-review, нулевой баланс → `CLOSE-NO-BALANCE` и разбор по биржевой истории. Если защита ещё висит на бирже (объём, вероятно, заблокирован ногами), dust-объём не списывается — только флаг ручного разбора, чтобы E1 не закрыл lifecycle фиктивной пылью.
- `[code]` 2026-11-28: `RECON-ADOPT-FAIL … E1 identity is required` устранён: `E1Runtime.RestoreIdentityAsync` восстанавливает identity из журнала намерений, иначе помечает `external:` (`E1-EXTERNAL-IDENTITY`); outcome без идентичности пропускается (`E1-OUTCOME-SKIPPED`), а не бросает исключение в reconcile. Подхват из журнала переносит `DecisionId`/`EntryIntentId`/`PositionId` в позицию.
- `[code]` 2026-11-28: lifetime-учёт `Position.LifetimeBoughtQuantity`/`LifetimeSoldQuantity` (персистится, ленивая база для старых `positions.json`) ограничивает суммарные продажи одного lifecycle; превышение → `CLOSE-OVERSELL-ANOMALY` + freeze входов, лишний объём не отправляется (`CLOSE-NO-ALLOWANCE`/`EXCHANGE-FILL-NO-ALLOWANCE`). Юнит-проверки: `AITradingSystem.Tests/CloseIdempotencyTests.cs` (не запускались в этом проходе).
- `[accept]` Demo-регрессия: SL → close-филл → повторный polling/restart/manual close даёт **один** sell-order; сбой записи в ledger не приводит к повторной продаже.
- `[accept]` Ledger недоступен/конфликтует → позиция закрыта локально, entries frozen, alert; после восстановления evidence дописывается без дублей.

### 1.6 Корректность индикаторов (формулы, не данные)

- `[code]` ADX: сглаживание +DM/−DM/TR/DX переведено с EMA на RMA Уайлдера (α=1/p, SMA-затравка, первый ADX = SMA первых p значений DX — конвенция TA-Lib); исправлено равенство +DM==−DM (сравнение с неизменёнными up/down move → оба DM обнуляются; прежде оставался −DM). Файлы: `Core/Indicators/ADX.cs`, новый `Core/Indicators/RMA.cs`. Замер расхождения с эталоном — за `[accept]`-шагом (эталонные тесты).
- `[code]` Пороги ADX 20/25 вынесены из `SignalCalibrator.PreScore` в `ScoringWeightsConfig.AdxWeakThreshold/AdxStrongThreshold` (версионируемый артефакт, дефолты = прежние константы, валидация диапазонов, ключи в `appsettings.json`) — P2.6 теперь их калибрует.
- `[code]` Закрытие свечи — по флагу биржи «x»: `OHLCV.ClosedByExchange` (null → fallback локальные часы), `IsClosed` использует флаг. WS (`ProcessKline`) пробрасывает payload-флаг (hack с переписыванием CloseTime убран); REST (`GetKlinesAsync`) выставляет флаг по серверному времени (offset TIME-SYNC). Контур `UpdateIndicators`/`TryReloadHistory`/`OnKlineReceived` без изменений читает `IsClosed` → при x=false и спешащих часах преждевременная свеча в индикаторы не попадает, настоящий close не отбрасывается как Duplicate.
- `[code]` EMA-затравка: SMA-seed первых p значений (конвенция TA-Lib) вместо первой цены — проблема веса seed (≈14% на 200 барах) снята самой конвенцией, сверка с эталонами без поправок; минимум истории не менялся (EMA200 готова ровно на 200-й закрытой свече, `RequiredClosedCandles=200`). Конвенция задокументирована в `EMA.cs`/`IndicatorFormulaVersion`. Побочный эффект: MACD signal-линия тоже получает TA-Lib-совместимую затравку (fast/slow gating уже был).
- `[code]` Мелкие edges: RSI плоского рынка (avgGain==avgLoss==0) → 50 вместо 100 (в `CalculateRSI` и `UpdateUnfinished`); Supertrend инициализируется на свече готовности ATR (флаг `_initialized`, `WarmupPeriod = ATR.WarmupPeriod`) — транзиент нулевой полосы убран; OBV.Trend — scale-free метрика: отклонение OBV от EMA(20) в единицах среднего объёма бара (EMA20 объёма), насыщение ±1 при 3 барах (константа `TrendSaturationBars` — явная цель валидации P2.6), вместо ×10/(|EMA|+1).
- `[code]` Версия формул индикаторов: `Core/Indicators/IndicatorFormulaVersion.Version = "2"` пишется в E1 `GateVersions["indicators"]`; записи до фикса ключа не содержат (v1) — бакеты, собранные до фикса, помечаются несравнимыми при анализе.
- `[accept]` Эталонные юнит-тесты: фиксированные датасеты + векторы TA-Lib/TradingView для RSI/ATR/ADX/MACD/BB/StochRSI/Supertrend/EMA, допуски заданы, тесты в CI. Smoke-тестов сходимости недостаточно. После изменения формул прогон существующих тестов обязателен (в этом шаге сборка/тесты не выполнялись).
- `[accept]` Подтверждение, что версия формул дошла до E1 features/gate versions на живых записях и старые бакеты размечены несравнимыми.

### 1.7 External positions: управляемый подхват ручных покупок (Blocker 7)

**Предусловие:** P0.9 закрыт (terminal fills, идемпотентность, identity без OCO-ссылки). **Выполнено 2026-11-28 решением заказчика** — блок разблокирован.

- `[code]` Config: `AdoptExternalPositions=Off|Confirm|Auto` (дефолт `Confirm`), `ExternalAdoptionLookbackHours` (72 ч, валидация [1;720]), `ExternalProtectionFailurePolicy=AlertNotSell`.
- `[code]` Детект external-баланса по символам реестра (free+locked − объём бота − отпущенное), пороги minNotional/stepSize/dust (`EXTERNAL-DUST`); исключение stablecoin/quote/benchmark. Release-baseline уменьшается вслед за биржевым total (`EXTERNAL-RELEASE-CLAMP`), иначе проданное отпущенное навсегда прятало бы новые покупки.
- `[code]` Реконструкция entry: `myTrades` VWAP за lookback с исключением собственных orderId бота (открытые позиции + durable `BotOrderIds` в `external_positions.json`), fallback mark-price с пометкой «оценочный»; ручной ввод в UI (`basis=manual`).
- `[code]` Adoption через `AdoptOrphanPositionLockedAsync` + `Source`/`EntryBasis`/evidence; OCO только на free-объём; внешние ордера не трогаем. Перед операторским Adopt баланс переспрашивается под общим шлюзом: изменившийся объём → отказ `EXTERNAL-ADOPT-STALE` и новое согласие; кандидат снимается до выхода из шлюза (защита от двойного клика). Auto-подхват при неудаче оставляет кандидат видимым (`EXTERNAL-ADOPT-FAILED`).
- `[code]` Per-symbol ledger бот/external при совпадении символа (`Source=Mixed`, `ExternalQuantity`, `BotEntryPrice`); oversell-guard через lifetime-базу (`RegisterExitQuantity` расходует бюджет продаж).
- `[code]` Balance-delta recon: `external-delta = Δtotal − Δbot`. Ручная продажа уменьшает/закрывает позицию (`ExternalManualExit`) без повторного sell-order. Ручная докупка поверх чисто бот-позиции в Confirm/Off НЕ подхватывается автоматически — остаётся кандидатом до согласия; в Auto и у Mixed/External lifecycle применяется сразу.
- `[code]` UI: список кандидатов с предлагаемыми entry/SL/TP, ручной ввод цены, согласие с предупреждением «kill-switch закроет и это», колонка Source, кнопка Release; список обновляется по событию аккаунта и кандидатов; баннер о неподхваченных остатках.
- `[code]` Риск-учёт: exposure/корреляция/MaxOpenPositions включают неподхваченные external-остатки; kill-switch закрывает подхваченные external/Mixed и алертит о неподхваченных (`EXTERNAL-KILLSWITCH`); атрибуция PnL при ручной продаже Mixed раздельная по `ExternalEntryPrice`/`BotEntryPrice`.
- `[accept]` Fault-injection: ручная покупка → подхват → OCO → ручная частичная продажа → уменьшение → SL на остаток без oversell; рестарт посреди цикла; dust; неторгуемый актив; та же монета, что у бота; Release не оставляет хвостов.
- `[runtime]` 2026-11-28: Confirm-подхват external DASH, OCO и trailing replacement состоялись, но entry восстановлен как `mark-price-estimate` после `-1127`, E1 identity/outcome не замкнуты (Blocker 8).
- `[code]` 2026-12-02 (шаг 13): Blocker 8 исправлен в коде — chunked `myTrades`, canonical external identity, entry-evidence подхвата, outcome validation/repair, evidence replay/dead-letter, concurrent snapshot, durable запрет re-adoption после terminal close. Повторный soak и fault-injection остаются `[accept]`.
- `[runtime]` 2026-12-06/07 (шаг 18, §1c): реальных external-покупок в окне не было — external-путь не упражнялся; вместо этого **регрессия распознавания «свой/чужой»**: собственные `e1-` entry-ордера классифицированы как `EXTERNAL-ORDER`, orphan-adopt подхватил собственную позицию XRP (Blocker 10). Классификация external-ордеров и orphan-adopt должны использовать единый источник собственных ордеров.

**Критерий выхода из Phase 1:** нет фантомных позиций; исчезнувшая OCO имеет terminal resolution или explicit unresolved freeze; карантин одного символа не вызывает бесконечный reconnect общего рынка; одна позиция не продаётся дважды; формулы индикаторов сверены с эталонами и версионированы (1.6); ручные позиции либо явно подхвачены с согласием и защитой, либо явно помечены как внешние с алертом — «невидимых» позиций нет (1.7).

## Phase 2. E1: журнал решений, fills и outcomes

**Цель:** сквозная цепочка:

```text
decision_id → entry_intent_id → entry_fill(s)
→ protection_identity → protective_fill(s)
→ position_close / dust_review → outcome_net_R
```

### 2.1 Шаг 1 — contracts/storage

- `[code]` `DecisionLedgerRecord`, `FillLedgerRecord`, `OutcomeLedgerRecord`.
- `[code]` `JsonE1Ledger`: JSONL, durable flush, idempotency, fail-closed corruption.
- `[code]` Source/environment/account partitioning.
- `[code]` Fee valuation/conversion contracts.
- `[code]` `E1LedgerTests` добавлены, не запускались.

### 2.2 Шаг 2 — runtime decision/entry wiring

- `[code]` `IE1Ledger` подключён в DI/runtime через `E1Runtime`.
- `[code]` Каждый финальный gate decision получает `decision_id`, `run_id`, stage, reason_code, features, gate versions.
- `[code]` Ранние return пишут причину: cooldown, max positions, no-book, warmup, market-data, risk, confidence, liquidity, kill-switch.
- `[code]` HOLD/NO_FILL не считаются сделками.
- `[code]` Entry intent создаётся до отправки и связан с decision; write-ahead journal fail-closed.
- `[code]` Demo/Paper/Live source не смешивается; Shadow не создаёт fills.

### 2.3 Шаг 3 — fills/protection wiring

- `[code]` Entry/exit/protective fills пишутся как deltas, не cumulative duplicates.
- `[code]` ExchangeTrade evidence требует реальный exchange trade id и fee (`myTrades` / executionReport trade id).
- `[code]` OrderCumulativeDelta не выдаётся за myTrades.
- `[code]` Fee в base конвертируется по цене того же филла с evidence; BNB/прочее остаётся Unvalued до отдельного conversion evidence.
- `[code]` Protection identity/resolution связан с fills и outcome.
- `[code]` Balance delta не заменяет fee ledger.
- `[code]` 2026-11-27: fills идемпотентны по `FillId` в `RecordOrderAsync`/`RecordReportAsync`; правило неизменяемости fills в `JsonE1Ledger` не ослаблено (первый авторитетный exchange trade выигрывает).
- `[code]` Шаг 13: `myTrades` для external VWAP читается окнами ≤24 ч с дроблением насыщенных окон и дедупом; `-1127` дробит окно, а не превращает lookback в mark-price fallback. Fallback возможен только после исчерпания истории и помечается явно.
- `[code]` Шаг 13: external lifecycle получает канонический decision/intent (`ExternalIdentity` + `EnsureExternalDecisionAsync`) и entry-evidence из биржевой истории; отложенная evidence догоняется с bounded attempts, при исчерпании — dead-letter + freeze входов.
- `[accept]` `E1-EVIDENCE-DEFERRED` без последующего `E1-EVIDENCE-REPLAYED`/`E1-EVIDENCE-ABANDONED` по-прежнему считается незакрытым инцидентом: проверяется на повторном soak.
- `[runtime]` Шаг 18 (06–07.12, §1c): биржевые SL на собственных позициях DOGE/BNB применены идемпотентно — однократный `EXCHANGE-FILL-APPLIED`, без повторного MARKET, dust-остатки отделены (0.115 DOGE / 0.00022775 BNB). `RECON-FAIL=0`, `E1-EVIDENCE-DEFERRED=0`. Но entry-evidence не привязался к lifecycle XRP после manual close (Blocker 10), а расчёт dust в entry-evidence outcome неверен (`dust≈exit`); сверка fees/net R по E1 JSONL невозможна — файлы не предоставлены.

### 2.4 Шаг 4 — outcomes/restart/polling

- `[code]` Один финальный outcome на position lifecycle.
- `[code]` NoFill outcome на entry intent без fills.
- `[code]` Unresolved outcome может финализироваться один раз.
- `[code]` Restart/polling recovery переиспользует lifecycle/intent ids и дедуплицирует fills/fees.
- `[code]` Dust отделён от realized exit quantity.
- `[code]` Net R считается от initial quote risk и actual fills/fees.
- `[code]` 2026-11-27: `JsonE1Ledger.MayReplaceOutcome` — открытую (`Unresolved`) запись можно уточнять (protection attach/resolve, trailing replace, partial, reconcile-open) при совпадении `Symbol/EntryIntentId/DecisionId/Side`; финальная запись неизменяема.
- `[code]` 2026-11-27: `E1Runtime.RecordOutcomeAsync` — повторная запись финального outcome это идемпотентный no-op с `LogDebug`, а не `LedgerConflictException`, обрывавший весь `ReconcileAsync`.
- `[accept]` 2026-11-27 подтверждено логом: `RECON-FAIL` = 0 и конфликтов outcome = 0 за 17:22–22:02 (было каждые 20 с).
- `[code]` Шаг 13: double prefix устранён и сворачивается у legacy-позиций; external decision записывается до проверки связи, поэтому recovery-связка не создаётся на каждом круге и не конфликтует после close.
- `[code]` Шаг 13: estimated-entry и stop-above-entry больше не роняют reconcile: запись остаётся `Unresolved` с `EntryEvidenceIncomplete`/`initial-risk-invalid`, net R не публикуется, входы заморожены, защита и закрытие работают.
- `[code]` Шаг 13: снимок защиты под lock, drain отложенной evidence с dead-letter, durable запрет повторного external candidate по stale balance со сверкой биржевой истории.
- `[accept]` Шаг 12: сверить E1 JSONL с exchange history по external DASH 28.11 (entry estimate, fills, fees, protection, close id `810032499`); human OUTCOME pnl=0.1741 не принимается как net outcome.
- `[runtime]` Шаг 18 (06–07.12, §1c): один terminal outcome на lifecycle соблюдён для DOGE/BNB (биржевой SL) и human-уровня XRP (Manual-partial); `RECON-FAIL=0`. Не закрыто: XRP E1-unresolved из-за entry-evidence gap (Blocker 10), фантомные external lifecycle (`e1_unresolved=3`), сверка JSONL (не предоставлен). Критерий «unresolved=0 и e1_unresolved=0» на конце soak не выполнен.

### 2.5 Шаг 5 — E1 acceptance

- `[accept]` 100% решений имеют decision_id/stage/reason.
- `[accept]` Повторная доставка события идемпотентна.
- `[accept]` Human logs не заменяют ledger; repeats не используются как статистическая выборка.
- `[accept]` Demo/Paper/Shadow/Live partitions раздельны.
- `[accept]` Комиссия учитывается один раз, включая base/BNB.
- `[accept]` Point-in-time features/gate versions сохранены для walk-forward.

### 2.6 Дополнение: протокол сбора логов и features-метаданные

- `[runtime]` Шаг 15 (подтверждено шагом 16): build hash + config hash в шапке каждого лога. `BuildInfo.Hash` + informational version пишутся в `RUN-HEADER` во все каналы (`build=f524c06e1d3ac6c2`, `build_version=1.0.0+3a1bf6bee…`, `config_hash=41fad39b8927728c` во всех прогонах 02–04.12). `[accept]` остаётся только сверка отпечатка с бинарниками целевой машины и `build_hash` в записях E1 (JSONL не предоставлен).
- `[runtime]` Шаг 15 (подтверждено шагом 16): версия формул и источник закрытия свечи в шапке: `formulas=indicators=2`, `candle_close_source=exchange-x-flag,clock-fallback`, `gates=e1=1,risk=1,liquidity=1,portfolio=1,symbol-policy=1,external=1,indicators=2` — маркеры присутствуют в runtime-логе 02–04.12. `[accept]` — те же версии в `GateVersions` записей E1 (JSONL не предоставлен).
- `[runtime]` Шаг 15 (подтверждено шагом 16): стартовая шапка run (`RUN-HEADER stage=boot|engine-start`) во всех 6 каналах: build/config hash, formula/gate versions, effective universe (`symbols_active`/`symbols_volatile`/`symbols_benchmark`/`symbols_stable`), GPU/backend/VRAM, режим, ledger partition/account, `ai_role`, soak-бюджет ротации. Атрибуция трёх прогонов 02–04.12 выполнена по шапке без ручного сопоставления файлов.
- `[todo]` Шаг 18: телеметрия инференса слепа при отменах — 6/6 `AI-INFERENCE cancelled` дают `inference_samples=0` и нулевые p50/p90/p99/max в heartbeat; алерт `INFERENCE-P90-HIGH` не может сработать. Учитывать отменённые/failed попытки отдельным счётчиком и включать их elapsed в телеметрию (или отдельный перцентиль «время до отмены»), иначе бюджетные отмены невидимы для soak-критериев.

**Критерий выхода из Phase 2:** каждый statistically usable outcome связан с реальными entry/exit fills, комиссиями, protection resolution и initial risk.

## Phase 3. E0: Demo infrastructure acceptance

**Цель:** подтвердить, что система исполняема и наблюдаема на Demo, а не только в коде.

Checklist:

- `[accept]` Demo environment/account fingerprint/config hash/build hash зафиксированы в run.
- `[accept]` Market WS: per-symbol freshness, resubscribe, gap metrics.
- `[accept]` Order submit/fill: post-only и market smoke-test.
- `[accept]` OCO SL/TP/trailing/emergency close.
- `[accept]` Independent protection monitor работает при занятом LLM/UI/сети.
- `[accept]` Idempotency duplicate clientOrderId.
- `[accept]` Risk-state persistence после убытка/просадки/restart.
- `[accept]` User-data stream или explicit polling fallback.
- `[accept]` Reconciliation orphan order/OCO/position tests.
- `[accept]` 429/-1003 weight-budget test.
- `[accept]` Tick/step/minNotional/dust на проблемных символах.
- `[accept]` Portfolio/symbol/cash caps логируют requested/capped quantity.
- `[accept]` PnL/fees/slippage подтверждены через E1 ledger.

### 3.1 Дополнение: протокол сбора логов и soak

- `[todo]` Протокол soak: ≥24 ч непрерывно (минимум, критерий README), цель 48–72 ч с пересечением 00:00 UTC и всех сессий + отдельные 2–4 ч fault-injection сессии: обрыв WS, дрейф часов ±2 с, рестарт с открытой позицией, гонка отмены OCO, dust, имитация 429, ручное вмешательство (Phase 1.7 / Blocker 7).
- `[code]` Шаг 15: ротация под soak. Дефолты подняты (`MaxFileSizeMb=50`, `RetainedFileCount=30`), у `exchange` отдельный бюджет (`ExchangeMaxFileSizeMb=100`/`ExchangeRetainedFileCount=30`), `SoakMode=true` поднимает полы до 100 МБ/48 файлов и 200 МБ/60 для exchange; эффективный бюджет печатается в `LOGGER-START` и `RUN-HEADER`. `[accept]` — фактический рост каналов на 48–72 ч.
- `[code]` Шаг 15: `RESOURCE-HEARTBEAT` (`ResourceHeartbeatService`, период `Trading:ResourceHeartbeatSeconds=60`): working set/private bytes/GC heap/handles/threads/GC-поколения/VRAM, тренд working set МБ/час (регрессия по окну 30 мин), перцентили инференса p50/p90/p99/max (окно 512), живость цикла. Алерты `LOOP-HEARTBEAT-MISSING`/`MEMORY-GROWTH`/`INFERENCE-P90-HIGH` с дедупом и Telegram. `[accept]` — плоский тренд и latency в пределах на реальном прогоне.
- `[code]` Шаг 15: сбор артефактов soak — `tools/collect_soak.py`: все каналы логов (включая `ai`/`ai-native`), `data/ledger/**/*.jsonl`, `data/state/*.json`, `data/trades.json`, маскированные конфиги и `manifest.json` (RUN-HEADER, окно времени, счётчики по классам, число строк E1, предупреждения о пробелах). `[accept]` — архив реального прогона.
- `[accept]` Отчёт soak: счётчики событий по классам, unresolved=0, тренд памяти плоский, latency в пределах; masking перед передачей наружу.
- `[runtime]` Шаг 12: предоставленные 28–29.11 логи **не являются пройденным soak** — ~22 ч суммарно, рестарты/разрывы, смена config hash и GPU/backend, отсутствуют build hash/formula version/resource heartbeat, E1 JSONL и ai inference-канал. Повторный soak требуется после фикса Blocker 8 и телеметрии.
- `[runtime]` Шаг 16: повторная попытка 02–04.12 (`logs.zip`) — **заморозка выполнена** (build/config/formulas/GPU постоянны, атрибуция по RUN-HEADER), но **непрерывность не выполнена**: 3 прогона ≈16.7 ч суммарно (макс ~9.3 ч), пауза 03.12 01:53→21:31. Телеметрия работает; стационарный тренд памяти плоский (7.3/−35.2 МБ/ч), `MONITOR-LAG`/`LOOP-STALL`/`RECON-FAIL`≈0. Не пройдено: ≥24 ч непрерывно, E1 JSONL/state в артефактах (собирать `tools/collect_soak.py`, не только логи), `e1_unresolved` (Blocker 9), fault-injection, entry/TP/kill-switch/429 сценарии. Следующая попытка — после Blocker 9 и warmup-фиксов, одним непрерывным прогоном.
- `[runtime]` Шаг 18: попытка 06–07.12 (`logs.7z`) — **непрерывность ≥24 ч выполнена впервые** (42.84 ч, один pid, макс разрыв 60 с, два пересечения 00:00 UTC), заморозка ✓, телеметрия ✓, фиксы шага 17 подтверждены (§1c). Не пройдено: цель 48–72 ч; артефакты — E1 JSONL/`data/state` отсутствуют, `soak_mode=false`, запуск из `bin\Debug`; плановый fault-injection 2–4 ч не проводился (только спонтанные события); приёмка п. 11 FAIL (Blocker 10/11). Следующая попытка — после фиксов Blocker 10/11, одним прогоном 48–72 ч, артефакты строго `tools/collect_soak.py`.
- `[todo]` В fault-injection добавить сценарии Blocker 8: lookback >24 ч, external Confirm adopt, restart посреди lifecycle, trailing stop выше estimated entry, MARKET close, stale balance re-detect, concurrent reconcile, deferred evidence replay. Шаг 13 покрыл их юнит-тестами (`Blocker8ExternalLifecycleTests`, не запускались) — runtime-проверка остаётся обязательной.

**Критерий выхода из Phase 3:** E0 закрыт на Demo. Без этого нельзя строить EdgeGate как основание для Live.

## Phase 4. E2: BucketTable + статистическое ядро + P2.6

**Цель:** статистика по достоверным net outcomes, а не по human logs или сырым сигналам.

### 4.1 BucketKey

Начать с малого числа признаков:

```text
symbol_group
setup_direction
regime
prior_band
atr_quantile
spread_bucket
depth_bucket
horizon
execution_type = post_only|market
```

Задачи:

- `[todo]` Границы корзин фиксируются по train-периоду.
- `[todo]` Признак, дробящий бакеты ниже минимального покрытия, отклоняется.
- `[todo]` Fallback: полный ключ → убрать слабый признак → direction×regime → direction.
- `[todo]` Ниже минимального покрытия → `INSUFFICIENT_COVERAGE`, вход запрещён.
- `[todo]` Версионировать `bucket_definition_hash`, `artifact_hash`, `train_window`, `embargo`.

### 4.2 EmpiricalEdgeEstimator

Целевая оценка:

```text
net_R_i = realized_gross_R_i - fee_R_i - slippage_R_i - gap_penalty_R_i
EV_hat = mean(net_R_i)
EV_lower = lower_confidence_bound(mean(net_R_i), method=bootstrap|t, alpha=0.05)
```

Дополнительно:

```text
win_rate_lower = WilsonLower(k, n)
fill_probability = filled_intents / submitted_intents
expected_net_per_intent = fill_probability * EV_per_fill - no_fill_opportunity_cost
```

Задачи:

- `[todo]` Реализовать `EmpiricalEdgeEstimator` по net R.
- `[todo]` Wilson оставить для диагностики win rate, не как единственный EV gate.
- `[todo]` Walk-forward, purged split, embargo.
- `[todo]` Проверять ширину интервала и стабильность по окнам.
- `[todo]` `min_samples` задавать по мощности/ширине интервала, не магическим 200.
- `[todo]` Reliability/Brier/ECE отдельно для engine prior, model confidence и bucket probability.

### 4.3 P2.6: валидация весов скоринга

Источник: единственный незакрытый пункт старой SECUPD-очереди.

- `[todo]` Подтвердить/подогнать веса EMA/Supertrend/RSI/MACD/Stoch/OBV и штрафы на истории.
- `[todo]` Предусловие калибровки: Блок A аудита (корректность индикаторов, Phase 1.6) закрыт, версия фич заморожена; данные до фикса формул не участвуют.
- `[todo]` В калибруемый артефакт включить пороги ADX/объёма/волатильности (после выноса в `ScoringWeightsConfig`, Phase 1.6).
- `[todo]` `tools/scoring_calibration.py`: опциональный пересчёт фич из сохранённых свечей и сверка с записанными — ловит расхождение рантайм-формул и оффлайн-модели (их же комментарий в `ScoringMath` предупреждает об этом риске).
- `[todo]` Reliability diagram: уверенность должна соответствовать реальной частоте успеха.
- `[todo]` `Dead/Contradicts` веса исключаются только через версионированный артефакт.
- `[todo]` Не подбирать веса на испорченных данных, без издержек и без E1 outcomes.

**Критерий выхода из Phase 4:** BucketTable версионирована, coverage известна, EV_lower считается по net R, веса/пороги имеют воспроизводимый артефакт.

## Phase 5. E3: EdgeGate и запрет недоказанного Live

Порядок гейтов:

```text
0 infrastructure: clock, rate-limit, account snapshot, recon, kill-switch
1 data: closed candle, fresh kline, fresh book
2 symbol policy: volatile/stable/benchmark, direction alignment
3 regime rules
4 event veto / blackout
5 deterministic setup + PreScore
6 BucketTable coverage
7 EdgeGate: EV_lower > threshold, interval width acceptable
8 optional LLM VetoOnly
9 confidence secondary filter
10 portfolio risk / correlation / daily loss
11 sizing: equity, risk, ATR, cash, symbol cap, portfolio cap
12 filters: tick/step/minQty/minNotional
13 liquidity: spread/depth/notional ratio
14 execution: post-only lifecycle
15 protection: OCO confirmed
16 monitor and outcome ledger
```

Задачи:

- `[todo]` `ProfitabilityGate` до сайзинга.
- `[todo]` Запрет входа при insufficient coverage, stale table, широком интервале, `EV_lower <= threshold`.
- `[todo]` `AI.MinConfidence` вторичен и не заменяет edge.
- `[todo]` Live запрещён, пока E0 не закрыт и edge не доказан на Demo/shadow.
- `[todo]` Каждый отказ имеет `reason_code` и числовые поля.
- `[todo]` Сравнивать old gate (`MinConfidence`) и new gate (`EV_lower`) в shadow.

**Критерий выхода из Phase 5:** ни один Live-вход не проходит без coverage и положительного edge.

## Phase 6. E4: новости, события и режимы

Каталог событий:

```text
BLOCK: delisting, trading halt, exchange outage, depeg, hack/exploit
REDUCE: regulatory enforcement, macro window, unknown risk
IGNORE: listing, partnership, upgrade — не является разрешением на вход
```

Задачи:

- `[todo]` `config/event-catalog.json`: типы, severity, keywords, negation, actions.
- `[todo]` Дедуп по нормализованному заголовку.
- `[todo]` Окно свежести и credibility.
- `[todo]` Критичное событие: 2 независимых источника или официальный анонс.
- `[todo]` Макро-календарь и blackout-окна без парсинга новостей.
- `[todo]` Рыночная аномалия: движение + объём + спред.
- `[todo]` Stablecoin pairs: отдельный depeg-контур.
- `[todo]` LLM не является единственным детектором критичного события.
- `[todo]` Prompt injection: новости — недоверенный текст, не инструкции.

**Критерий выхода из Phase 6:** событийный запрет работает без LLM и объясним одной строкой.

## Phase 7. E5: LLM VetoOnly / Shadow / Off

Задачи:

- `[todo]` `AI.Role` и `AI.Enabled`.
- `[todo]` Вход только из engine setup; LLM BUY не создаёт ордер.
- `[todo]` `Hold→Prior` и `EngineOverride` не являются источником входа в Live.
- `[todo]` Контракт veto: `veto`, `veto_reason`, `event_type`, `risk_flags`, `invalidation`.
- `[todo]` Строгая JSON-схема; битый JSON/дегенерат/timeout не разрешают вход.
- `[todo]` Асинхронный вызов, кэш, бюджет, отмена по устареванию свечи.
- `[todo]` SL/TP/protection никогда не ждут LLM.
- `[todo]` Explainer вызывается после решения.
- `[todo]` Тень отклонённых: считать исходы veto-сигналов.
- `[todo]` Метрики: `veto_precision`, `avoided_R`, `unique_veto`, `false_veto_cost`, `llm_latency`.
- `[todo]` Если `avoided_R <= false_veto_cost` на достаточной выборке — роль сжимается до explainer/off.

Наблюдение 2026-11-27 (DASH/DOGE): `LLM-VETO-LATE latency_ms=11913` и `11487` при `veto_budget_s=10`, `veto=True`, `within_budget=False` — единственный голос «против» входа был отброшен по таймауту, вход состоялся на `prior=0.56` при пороге `0.55`.

- `[code]` Измерить `llm_latency` p50/p95 на целевом GPU (RX590/Vulkan, ctx 4096, thinkingBudget 96) и привести бюджет veto в соответствие с фактом, а не с ожиданием.
- `[todo]` Прогрев/кэш модели и переиспользование контекста, чтобы первый вызов после старта не съедал бюджет.
- `[code]` Late-veto не теряется молча: писать отдельный аудит и считать исход опоздавшего veto в `avoided_R`/`false_veto_cost` (тень отклонённых).
- `[code]` Политика при систематическом опоздании: либо роль Off/Explainer по метрике, либо вход не разрешается без veto в пределах бюджета — выбрать явно, не оставлять «LLM вне критического пути» как скрытый пропуск.
- `[accept]` SL/TP/protection подтверждённо не ждут LLM ни при каком таймауте.

### 7.1 Дополнение: utility Shadow-режим

- `[code]` Измерить пользу Shadow: парные решения engine vs engine+model, latency-цена, ресурсная цена (~9 ГБ весов + KV/буферы; на RX590 — 23/41 оффлоад). Правило: Shadow остаётся только при измеримой пользе; на слабом железе дефолт Off (модель не грузится, `TradingEngine.cs:276`).
- `[accept]` Отчёт «цена/польза Shadow» до решения о VetoOnly.

Наблюдение 2026-11-29 (шаг 12): роль `Shadow`, два `LLM-VETO-LATE` по BTTC (`latency_ms=15857` и `10093` при бюджете 10 с), `within_budget=False`, к принятому решению не применены. Оба кандидата уже отклонены liquidity gate, поэтому это не veto-blocked trades и не измерение пользы. Отдельный `ai` inference-канал не предоставлен; prompt/response, KV-reuse, дегенерат и распределение latency не аудируются. `ai-native` подтверждает загрузку/буферы, но не utility. NEWS-RESP 29.11 имел `elapsed_ms=18427`; задержку news и LLM нужно разделять в метриках.

- `[code]` Писать run-шапку AI: model/native hashes, backend/offload, ctx/thinking budget, роль; отдельно latency news vs inference vs end-to-end decision.
- `[code]` Собирать paired engine vs engine+model исходы даже для rejected/late candidates; не засчитывать liquidity/data reject как пользу veto.

Наблюдение 2026-12-02/04 (шаг 16): роль `Shadow`, модель загружена во всех трёх прогонах (Qwen3-14B Q4_K_M, Vulkan 23/41, ctx 4096, thinkingBudget 96), но **ноль инференсов за ~16.7 ч** (`AI-INFERENCE=0`, `inference_samples=0` в heartbeat): все `ENGINE-SIGNAL action=Hold`, кандидатов не было. Загрузка модели (77–78 с) при этом блокирует первую итерацию торгового цикла (`LOOP-HEARTBEAT-MISSING` 04.12) и даёт ~6.2 ГБ working set — цена Shadow уплачена, польза не измерена даже потенциально.

- `[todo]` Загрузку модели увести из первого цикла движка (фон/после старта цикла) или дать watchdog warmup-grace; Shadow-роль не должна задерживать готовность детерминированного контура.
- `[code]` Если кандидатов нет сутками, Shadow-utility не измерить пассивно: добавить периодический shadow-прогон на закрытой свече (без ордера) с бюджетом, либо явно признать роль неизмеримой на этом рынке и выключить модель по дефолту на слабом железе (Phase 7.1).
- `[todo]` Предупреждение llama.cpp ≥ b9892 (#24812, RX590) и control-looking token `</s>` при загрузке сохраняются 02–04.12 — обновление DLL остаётся `[accept]` Phase 10.

Наблюдение 2026-12-06/07 (шаг 18, §1c): кандидаты появились (10 `ENGINE-ENTRY`), Shadow вызывался 6 раз — **все 6 `cancelled`** (`generation_ms=0`): STRAX 48.6/11.1/10.7 с, DOGE/BNB/XRP ~10.7–10.9 с. Бюджет ~10 с не покрывает генерацию 14B Q4 на RX590 — verdict не получен ни разу, польза не измерена даже потенциально; `inference_samples=0` (телеметрия слепа, Phase 2.6). Цена уплачена полностью: baseline ~6.3 ГБ WS + ступень +3.4 ГБ на первом инференсе (Blocker 11). Загрузка модели теперь фоновая (5.4 с, цикл не блокируется) — warmup-фикс шага 17 работает.

- `[code]` Решение по Shadow на RX590: либо бюджет ≥ фактической генерации (измерить end-to-end на первом успешном инференсе), либо модель меньше/оффлоад больше, либо периодический shadow-прогон вне entry-пути, либо Off по дефолту. Текущая конфигурация (бюджет ~10 с при генерации ≫10 с) платит полную ресурсную цену за гарантированно нулевую пользу.

**Критерий выхода из Phase 7:** LLM может только запретить и объяснить; её польза измерена в R.

## Phase 8. E6: исполнение, post-only и защита

### 8.1 Post-only lifecycle

- `[todo]` Demo smoke-test: maker fill, post-only reject, timeout cancel, partial fill, cancel race.
- `[code]` Отмена при уходе цены/спреда за коридор, не только по таймауту.
- `[todo]` Запрет догоняющего market-входа после отмены.
- `[todo]` Частичный fill защищается немедленно; остаток отменяется и аудируется.
- `[code]` `fill_probability` по submitted intents, не по AI-сигналам.
- `[code]` Paper post-only моделирует очередь/вероятность fill, не мгновенное исполнение.
- `[code]` Метрики: `time_to_fill`, `fill_ratio`, `post_only_reject_rate`, `cancel_rate`, `expired_rate`.

Наблюдение 2026-11-27: DOGE `LIMIT_MAKER` по 0.05856 отклонён `-2010 Order would immediately match and take`; DASH maker 36.82 исполнился на 6.7 % за 60 с и был отменён по таймауту.

Наблюдение 2026-12-06/07 (шаг 18, §1c): первые полные maker-циклы — 10 `ENGINE-ENTRY` → 3 fill (DOGE 43 с ожидания, BNB ~10 с, XRP 3 с), `-2010` в окне нет, `ORDER-FILL-TIMEOUT` ×1 (первая попытка XRP 08:16, отмена и повторный вход 08:22 по новой цене); STRAX ×6 решений без fill (причины в логах — материал для `fill_probability`/anti-chase). Fee-net sellable и `PROTECTION-TAIL` (хвост < stepSize не покрыт OCO) работают. Метрики `time_to_fill`/`fill_ratio`/`cancel_rate` по-прежнему не собираются.

- `[code]` Цена post-only входа ставится по стакану, а не по last/entry-оценке: BUY строго ниже bestAsk, SELL строго выше bestBid, с учётом tick; при пересечении — reprice, а не exception-отказ.
- `[code]` `-2010` обрабатывается как штатный исход post-only lifecycle (reprice/cancel/skip) и попадает в `post_only_reject_rate`, а не в `stage=exception`.
- `[code]` Коридор допустимого отклонения цены/спреда для maker-входа; `WIDE-SPREAD` (BTTC 3.28 %) блокирует вход, а не только логируется.

### 8.2 Adverse selection и slippage

Для каждого maker-fill:

```text
arrival_mid
fill_price
mid_after_1m / 5m / 15m
adverse_selection_R = side_sign * (mid_after - fill_price) / initial_risk
slippage_vs_arrival = side_sign * (fill_price - arrival_mid) / initial_risk
```

Задачи:

- `[code]` Таблицы `fill_probability`, `expected_slippage`, `adverse_selection` по bucket `size×depth×vol×spread`.
- `[code]` частично (гейт входа по `MaxExecutionCostR` и признаки бакета; полная интеграция в EV — Phase 4/5) EdgeGate использует ожидаемые издержки исполнения, а не только комиссию.
- `[code]` Серия плохих fills → пауза symbol/execution mode.

### 8.3 Защита

- `[code]` Вход не считается состоявшимся для статистики, пока OCO не подтверждена — `TradeRecord.ProtectionConfirmed` + фильтр в expectancy/scoring (шаг 27).
- `[code]` Если OCO не поставлена: аварийное закрытие или quarantine по режиму — `ProtectionFailureMode` + `EscalateProtectionFailure` (шаг 27).
- `[code]` Crash-safe intent journal: восстановить незавершённый entry/protection после падения — `ExecutionQueue` write-ahead + `ResolveRestoredIntentAsync` + recon Protection/Trailing + `EnsureProtection` из positions.json; fault-injection регрессия — `[accept]` в soak.
- `[code]` Учитывать гэп через stop-limit: stop может не исполниться по limit — `StopGapPolicy` в `PlaceProtectionAsync` + адаптивный лимитный буфер (шаг 27).
- `[code]` `unprotected_seconds` и `protection_missing` — метрики и алерты — `UnprotectedExposureTracker` + `MetricsCollector` + `PROTECTION-MISSING` (шаг 27).
- `[code]` Тест: LLM занята, UI закрыт, сеть моргнула, процесс упал — юнит-тесты политик добавлены (`ProtectionSafetyPolicyTests`/`UnprotectedExposureTrackerTests`); runtime fault-injection защита/recon — `[accept]` в soak п. 13.

Наблюдение 2026-11-27 (DASH): initial SL 36.56 (−0.70 %), трейлинг поднял стоп до 36.6889 (**−0.36 % от входа**) за 2 минуты после частичного входа; стоп снят шумом через 35 минут. Защита 0.00000000 < minQty 1.0 после частичного исполнения и dust 0.593 DOGE ниже `MARKET_LOT_SIZE/minNotional` оставляли позицию без биржевого стопа.

- `[code]` Ширина initial SL и шаг трейлинга считаются от ATR/волатильности символа; минимальная ширина ≥ k·ATR и ≥ tick/step-коридора — `RiskManager` floor `MinStopDistance` + tick-коридор `StopGapPolicy` в исполнителе (шаг 27).
- `[code]` Трейлинг не подтягивает стоп ближе минимальной волатильностной дистанции и не активируется раньше подтверждения OCO/полного входа — `ClampTrailingStop` + `EvaluateTrailGate` (шаг 27).
- `[code]` Частичный вход: объём защиты от фактически исполненного (sellable free-баланс) и округление по `LOT_SIZE`; объём < minQty — явный режим (quarantine/аварийное закрытие с аудитом) через эскалацию, а не бесконечный `TRAILING-REPLACE-FAIL` (шаг 27).
- `[code]` Dust ниже фильтров: отдельная процедура (ручной аудит) и запрет повторных MARKET — `DustPolicy`/`ResolveDustResidualAsync`/`E1-DUST-CLAMPED` (Blocker 10) + `NeedsManualDustReview` (шаг 27 подтверждён).
- `[code]` Cancel/replace OCO атомарен по состоянию: при неудаче прежняя защита восстанавливается, при провале восстановления — эскалация в том же цикле + E1-аудит, без цикла «без стопа» (шаг 27).
- `[accept]` Метрика `unprotected_seconds` и алерт на «позиция без биржевого стопа» подтверждены на Demo.

**Критерий выхода из Phase 8:** позиция не остаётся неуправляемой; издержки в EV соответствуют фактическим.

### 8.4 Качество входа: anti-chase и маржинальный порог

Наблюдение 2026-11-27 (DASH, 16:45:49): `PRE-SCORE direction=LONG, score=0.51, prior=0.56` при пороге `0.55` — проход с запасом **0.01**; ADX 28.3, volume_ratio 1.69, EMA20>EMA50>EMA200, Supertrend вверх, RSI 46.9, StochRSI бычий крест, **OBV падает — объём против тренда**. Вход по закрытой свече после импульса попал в локальный максимум 36.82; TP 37.61 не достигался ни разу.

- `[code]` Признак перерастяжения в момент входа: расстояние цены до EMA20/EMA50 в ATR, позиция в диапазоне последних N свечей, доля импульса, уже пройденная без отката.
- `[code]` Anti-chase правило: при перерастяжении выше порога — вход запрещён либо только maker-лимит на откате, без догоняющего market.
- `[code]` Маржинальная зона `prior − threshold < 0.02`: отдельный bucket и отдельная статистика; решение (уменьшенный размер / skip / обычный вход) принимается по EV, а не вкусово.
- `[code]` Расхождение объёма (OBV против тренда) — явный флаг в `EngineScore.Facts` и признак бакета, а не только текст в логе.
- `[todo]` Все изменения фильтров входа валидируются через Phase 4 (BucketTable, net R, walk-forward) и Phase 5 (EdgeGate); не ослаблять и не ужесточать порог ради числа сделок.
- `[accept]` Отчёт «вход на излёте импульса»: adverse_selection_R и net R против расстояния до EMA в ATR — до и после фильтра.

## Phase 9. E7: капитал, сайзинг и риск разорения

Задачи:

- `[todo]` Сайзинг от equity, initial risk, ATR и edge; не от свободного USDT как equity.
- `[todo]` Явный журнал: `requested_qty`, `risk_qty`, `cash_cap_qty`, `symbol_cap_qty`, `portfolio_cap_qty`, `correlation_cap_qty`, `rounded_qty`, `final_qty`.
- `[todo]` Лимиты: символ, актив, коррелированная группа, суммарная экспозиция, max open positions.
- `[todo]` Throttle и kill-switch по просадке и дневному убытку.
- `[todo]` Loss-streak pause и symbol daily loss limit подтверждаются runtime.
- `[todo]` Оценка риска разорения по распределению net R, ставке и хвостовым сценариям.
- `[todo]` Ступени капитала: минимальная → следующая только после N сделок и удержания expectancy.
- `[todo]` Запрет увеличения риска после убытков и ручного снятия лимитов в Live без audit flow.

**Критерий выхода из Phase 9:** система снижает риск и останавливается при деградации; нулевой риск разорения не обещается.

## Phase 10. E8: надёжность, поставка, безопасность, логирование

Задачи:

- `[todo]` Headless-режим: торговля не зависит от окна WPF.
- `[todo]` Fail-closed для критических зависимостей.
- `[runtime]` Шаг 15/16: LOOP-HEARTBEAT/watchdog подтверждён — `loop_iterations/loop_age_s` в heartbeat, `LOOP-HEARTBEAT-MISSING` сработал 04.12 00:20 при загрузке модели до первой итерации; цикл восстановился сам. `[runtime]` Шаг 18: warmup-фикс подтверждён — фоновая загрузка модели 5.4 с, `MEMORY-BASELINE-RESET`, `LOOP-HEARTBEAT-MISSING=0` за 42.8 ч. `[todo]` атрибуция `loop_max_ms` по фазам (шаг 18: 85519 мс не атрибутирован; `LOOP-STALL` ×2 во время entry-циклов 07.12 08:01/08:17); `[todo]` контролируемый перезапуск; `[accept]` fault-injection зависания.
- `[todo]` Шаг 16: `MEMORY-GROWTH` — сброс baseline/исключение окна прогрева после загрузки модели и рестарта (ложные 634.6/28692.3/254.8 МБ/ч на загрузке; стационарный тренд плоский). Алерт должен ловить утечку, а не нормальный прогрев. **Шаг 18:** warmup-reset подтверждён runtime (`MEMORY-BASELINE-RESET`, ложных алертов на загрузке нет), но всплыла ступень +3.4 ГБ на первом инференсе и 988 повторов алерта без dedup — Blocker 11 (baseline-reset после первого инференса + dedup/эскалация).
- `[code]` Шаг 17: `-1021` — единый источник server-time offset + немедленный resync и retry до фейла recon. `[runtime]` Шаг 18: `-1021=0` за 42.8 ч; сам путь resync+retry в окне не упражнялся (дрейфа не было) — остаётся `[accept]` fault-injection ±2 с.
- `[code]` Шаг 17: news-liveness — `NEWS-POLL`/`NEWS-LIVENESS` heartbeat. `[runtime]` Шаг 18: канал жив (`alive=True providers_available=1`, NEWS-REQ/ответы присутствуют) — «пайплайн не работает» больше не путается с «новостей нет».
- `[todo]` Транспортная гигиена: жёсткие дедлайны всех внешних вызовов, abandoned requests, oldest orphan, handler recycle, `ConnectTimeout`, `PooledConnectionLifetime`.
- `[accept]` Soak ≥ 24 ч на Demo: непрерывность решений, память/handles/sockets, timeout/orphan, сетевые штормы. Протокол — Phase 3.1 (48–72 ч цель, fault-injection сессии, телеметрия ресурсов, отчёт).
- `[todo]` Секреты: DPAPI, masking, запрет полных account dumps в логах/промптах.
- `[accept]` Native DLL/model/build hashes зафиксированы; AMD Polaris/RX590 обновлён до llama.cpp с фиксом кластерного мусора.
- `[todo]` Воспроизводимая поставка и откат версии.
- `[code]` 2026-11-27: устранены сборочные дефекты `AITradingSystem.Services` — отсутствующий `using AITradingSystem.Services.Analysis` в `E1Runtime.cs` (CS0246 `EngineScore`) и разыменование `stored.Error` → `stored?.Error` (CS8602). Сборка/тесты в этом проходе не выполнялись; факт запуска подтверждён runtime-логом заказчика 15:48–22:02.
- `[partial]` Шаг 15: метрики latency (перцентили инференса p50/p90/p99/max), ресурсов и живости цикла + Telegram-алерты порогов. Метрики гейтов/отказов/деградации остаются `[todo]`.
- `[code]` Шаг 15: effective config hash + build hash + версии формул/гейтов в стартовой шапке каждого канала (`RUN-HEADER`) и в записях E1. `[accept]` — неизменность на протяжении замороженного soak.
- `[partial]` Logging acceptance: шаг 16 подтвердил runtime dedup (`WIDE-SPREAD`/`EXTERNAL-DUST`/`DATA-STREAM-DIAG` с `repeats/escalation`), компактные HTTP-summary, ротацию и AI/native separation. **WRN-spam не закрыт:** `E1-OUTCOME-ENTRY-EVIDENCE` ×3001 (Blocker 9) — E1-исключение из dedup обернулось вечным спамом терминальных записей. Объём/masking/`AI-INFERENCE` на реальном инференсе остаются `[accept]`. **Шаг 18:** спам Blocker 9 устранён (2 строки за 42.8 ч); новые доминанты WRN — `OUTCOME stage=execution-state` (Blocker 10, dedup эскалирует до repeats=552, но сам блок не разрешается) и `MEMORY-GROWTH` ×988 без dedup (Blocker 11). `AI-INFERENCE` на реальном (отменённом) инференсе подтверждён; успешный инференс и masking остаются `[accept]`.
- `[todo]` README/assessment обновляются после каждой runtime-приёмки. Шаг 16 обновил MASTER-PLAN и README по логам 02–04.12 (`logs.zip`); шаг 18 обновил MASTER-PLAN по логам 06–07.12 (`logs.7z`).

Операционные документы:

- `docs/SETUP-WINDOWS.md`: Windows x64, .NET 8, GPU backends, DPAPI, Demo/Paper/Live, model/native paths.
- `docs/LOGGING.md`: каналы, формат, уровни, настройки, словарь событий, просмотр.
- `docs/E1-LEDGER.md`: контракт machine-readable ledger.

**Критерий выхода из Phase 10:** поставка воспроизводима, версии зафиксированы, откат возможен, soak и logging acceptance закрыты.

## Phase 11. E9: Shadow → Demo edge → минимальный Live

Этапы:

1. **Replay/shadow:** engine setup + BucketTable + EdgeGate без ордеров.
2. **Demo execution acceptance:** post-only, OCO, cancel, partial, recon, kill-switch, risk-state, 429-budget.
3. **Demo edge validation:** достаточное покрытие, положительный `EV_lower`, стабильность walk-forward.
4. **Live minimum capital:** только если Demo acceptance закрыт и edge не деградировал.
5. **Auto-degradation:** снижение риска/запрет входов при потере edge, росте slippage/adverse selection, ошибках исполнения.

Задачи:

- `[todo]` Shadow сравнивает old/new gate по net expectancy и частоте.
- `[todo]` Измерять долю отказов coverage и влияние на frequency.
- `[todo]` Измерять расхождение replay-издержек и фактических.
- `[todo]` Мониторить наполненность бакетов, расхождение p и факта, expectancy decay.
- `[todo]` Пересчёт таблиц по расписанию, approval по хешу, откат версии.
- `[todo]` Переход на следующую ступень только по факту удержания expectancy.

**Критерий выхода из Phase 11:** Live разрешён только после закрытого E0 и устойчивого положительного edge; нет обещаний гарантированной прибыли.

---

# Часть IV. Сквозные требования

## 1. Целевые метрики

| Метрика | Цель | Где считается |
|---|---|---|
| `net_expectancy_R` | Нижняя граница > 0 после всех издержек | `EdgeEngine` + `BucketTable` |
| `expectancy_lower_bound` | Bootstrap/t-интервал по net R, не только Wilson win rate | `EmpiricalEdgeEstimator` |
| `fill_probability` | Отдельно по post-only bucket, горизонт и режим | E1 execution ledger |
| `adverse_selection` | Движение цены против maker-fill через 1/5/15 мин | `ExecutionQualityMonitor` |
| `slippage_R` | Фактическое отклонение от reference mid/arrival price | `ExecutionQualityMonitor` |
| `max_drawdown` | В пределах лимита, дальше kill-switch | `DrawdownTracker` |
| `risk_of_ruin` | Оценка по распределению net R и ставке, не гарантия нуля | `CapitalRiskModel` |
| `decision_latency` | Детерминированный путь без LLM; бюджет задаётся конфигом | `DecisionMetrics` |
| `journal_coverage` | 100% решений имеют decision_id, стадию и причину | E1 ledger |
| `live_gate` | Live запрещён без runtime-приёмки и положительного edge | `ProfitabilityGate` |

Рост капитала = `expectancy × frequency × sizing × time`. Если expectancy не доказана, увеличение частоты или сайзинга только ускоряет убыток.

## 2. Минимальные события для BucketTable / EdgeGate

```text
DECISION_CREATED
GATE_RESULT
PRE_SCORE_SNAPSHOT
BUCKET_ASSIGNED
EDGE_ESTIMATE
LLM_VETO_RESULT
SIZING_BREAKDOWN
ORDER_INTENT
ORDER_SUBMIT
ORDER_STATUS
ORDER_FILL
ORDER_CANCEL
ORDER_EXPIRE
ORDER_REJECT
PROTECTION_STATUS
POSITION_OPEN
POSITION_UPDATE
POSITION_CLOSE
OUTCOME_RECORDED
RISK_SNAPSHOT
KILL_SWITCH
RECONCILIATION
DATA_HEALTH
EXECUTION_QUALITY
```

Без этих событий нельзя честно посчитать coverage, fill probability, expected slippage, adverse selection, net expectancy, вклад LLM, частоту/причины отказов и деградацию преимущества.

## 3. Критерии готовности

```text
E0 закрыт на Demo, а не только в коде.
Equity/free-cash/deposit accounting проверен.
Kill-switch переживает рестарт и имеет audit trail.
Market-data recovery не зацикливается.
Ни один внешний вызов не может остановить торговый контур навсегда.
Пауза контура видна в логе/метриках; watchdog поднимает или глушит входы.
Soak-прогон ≥ 24 ч без тихой тишины решений, без роста памяти/сокетов.
User-data/recon подтверждены или включён явный polling fallback.
Журнал решений и исходов покрывает 100% decision_id.
Post-only fill/cancel/partial/reject подтверждены.
OCO SL/TP/trailing/emergency close подтверждены.
Формулы индикаторов сверены с эталонными векторами, версия формул в E1; пре-фикс бакеты помечены несравнимыми.
Ручные/external позиции подхвачены с согласием и защитой либо явно помечены внешними с алертом; kill-switch и риск-учёт их включают.
BucketTable версионирована, coverage известна.
EV_lower считается по net R, а не только по win rate.
Ни один Live-вход не проходит без coverage и положительного edge.
LLM вне критического пути; её польза измерена или роль отключена.
Защита не зависит от LLM и статистики.
Риск разорения оценён, лимиты и деградация работают.
Поставка воспроизводима, версии зафиксированы, откат возможен.
Нет обещаний гарантированной прибыли.
```

## 4. Правила ведения плана

1. Один рабочий шаг = одно сообщение заказчику; после шага обновляется этот мастер-план.
2. Не создавать новую параллельную очередь; новые задачи добавляются в соответствующую Phase.
3. `[code]` не означает `[runtime]` и не закрывает `[accept]`.
4. Сборки/компиляции/тесты/GPU-инференс/новые ордера выполняются только по явной команде заказчика.
5. Исторические документы не удаляются; они остаются источником деталей и аудита.
6. Перед передачей логов наружу применять masking; не публиковать полные балансы/account dumps/ключи/модели.
7. Demo с `PaperTradingMode=false` — это реальные ордера на Demo, не бумажная симуляция.
8. Live запрещён до закрытия E0 и подтверждения edge.

---

## Ближайший исполнимый порядок

Обновлено 2026-12-17 (шаг 18): первый непрерывный soak 06–07.12 (`logs.7z`) состоялся — 42.8 ч без рестартов, заморозка ✓, фиксы шага 17 подтверждены runtime, впервые состоялись bot-входы и биржевые SL на собственных позициях (однократный fill applied). Анализ (пп. 10–11) выполнен: приёмка **FAIL** — `unresolved=1 e1_unresolved=3 entries_allowed=False` на конце окна; новые Blocker 10 (собственные `e1-` ордера распознаны как external → фантомные lifecycle → вечный entry-freeze) и Blocker 11-кандидат (ступень памяти +3.4 ГБ на первом инференсе, 494 алерта). Shadow 6/6 cancelled — польза нулевая. Артефакты неполные (нет E1 JSONL/state, `soak_mode=false`). Результат и счётчики — §1c. Следующий исполнимый шаг — **фиксы Blocker 10/11 (п. 12)**. Предыдущее (шаг 17): Blocker 9 + warmup-фиксы внесены в код (п. 9, коммиты `0512263`/`0512264`); legacy BNB `7e5d3ba8…` в логах 06–07.12 отсутствует (`e1_unresolved` стартовал с 0) — по-видимому, разобран до окна; прямого подтверждения операторского действия в логах нет.

1. ~~**Phase 1.5 / Blocker 5:** идемпотентность закрытия в глубину~~ — `[code]`; повторных продаж 28–29.11 не наблюдалось, но Demo-регрессия остаётся в fault-injection.
2. ~~**Phase 1 / P0.9:**~~ — закрыт решением заказчика; исторические регрессии перенесены в Phase 3.1.
3. ~~**Phase 1.6:** формулы индикаторов~~ — `[code]`; эталонная сверка и версия в логах/E1 остаются `[accept]`/`[todo]` (2.6).
4. ~~**Phase 1.7 / Blocker 7:** external Confirm/OCO/risk/kill-switch~~ — `[code]` + частичный `[runtime]`; **не закрыт** из-за Blocker 8.
5. ~~**Blocker 8 / Phases 1.7 + 2.3/2.4:** chunked `myTrades` ≤24 ч, canonical external identity/recovery, outcome validation/repair, evidence replay, concurrent snapshot, запрет re-adoption после terminal close~~ — `[code]` 2026-12-02 (шаг 13) + `[runtime]` частично 02–04.12 (шаг 16): external BTCUSDT сквозной сценарий подтверждён (§1b); E1 JSONL-сверка и fault-injection остаются `[accept]`; остаток — Blocker 9.
6. ~~**Phase 1.3 / P0.3a:** per-stream isolation/backoff для ENJ/STRAX/DASH; здоровые пары не теряют freshness; operator escalation без бесконечного одинакового цикла~~ — `[code]` 2026-12-02 (шаг 14) + `[runtime]` 02–04.12 (шаг 16): park/resume/budget подтверждены, `MONITOR-LAG=0`; первопричина kline-молчания и политика свежести тихих пар остаются `[todo]`/`[accept]` (§1.3).
7. ~~**Phases 2.6 + 3.1 + 10:** build/config/formula/gate run-шапка, resource heartbeat, dedup шумных алертов, сбор E1 JSONL/state и отдельного `ai` inference-канала; ротация под soak~~ — `[code]` 2026-12-02 (шаг 15) + `[runtime]` 02–04.12 (шаг 16): шапка/heartbeat/dedup/алерты подтверждены; warmup-артефакты и E1-спам — новые `[todo]` (Blocker 9, Phase 10); E1 JSONL в артефактах soak обязателен.
8. ~~**Повторный soak (Phase 3.1) на замороженной версии**~~ — попытка 02–04.12 (`logs.zip`, шаг 16): заморозка ✓, телеметрия ✓, непрерывность ✗ (3 прогона ≈16.7 ч, макс ~9.3 ч). Результат и счётчики — §1b.
9. ~~**Blocker 9 + warmup-фиксы:** однократный E1-алерт на терминальный lifecycle, операторское разрешение/архивация legacy BNB, счётчик `e1_unresolved` в RECON-SUMMARY; фоновая загрузка модели/warmup-grace, сброс memory-baseline после прогрева, `-1021` resync+retry, news-liveness heartbeat; REST-проба причины kline-молчания ENJ/STRAX/DASH (Phase 1.3)~~ — `[code]` 2026-12-06 (шаг 17, коммиты `0512263`/`0512264`): включая операторский UI разбора и quiet-probe политику; разбор самой legacy-записи BNB `7e5d3ba8…` — операторское действие через UI; runtime-приёмка — в soak (п. 10–11).
10. ~~**Непрерывный soak ≥24 ч (Phase 3.1)**~~ — попытка 06–07.12 (`logs.7z`, шаг 18): **непрерывность ✓** (42.84 ч, один pid, макс разрыв 60 с, два пересечения 00:00 UTC), заморозка ✓; цель 48–72 ч не достигнута; плановый fault-injection 2–4 ч не проводился (только спонтанные события); артефакты неполные — E1 JSONL/`data/state` не предоставлены, `soak_mode=false`. Результат — §1c.
11. ~~**Анализ soak 06–07.12 → E1/E0 acceptance**~~ — выполнен (шаг 18): **FAIL** — `unresolved=1` **и** `e1_unresolved=3` на конце окна, память не плоская (ступень +3.4 ГБ), Shadow-польза 0, fees/net R по JSONL не сверены. Положительное: первые полные bot-lifecycle DOGE/BNB (биржевой SL → однократный `EXCHANGE-FILL-APPLIED`), фиксы шага 17 подтверждены. Formal close Phase 2/3 **не выполняется**; причины — Blocker 10/11.
12. ~~**Blocker 10 + Blocker 11: фиксы в коде**~~ — `[code]` 2026-12-22 (шаг 19, коммиты `c157bc4`/`20c0d4f`/`6ae0049`): единое распознавание своих ордеров (`e1-` + intent-журнал + `BotOrderIds`), submit-grace/bounded retry, guard orphan-adopt по символу + sellable-объём, инвариант dust, снятие вечного entry-freeze, атрибуция ступени памяти + baseline-reset/dedup `MEMORY-GROWTH`, телеметрия отменённых инференсов, регрессионные тесты. Авто-замыкание уже созданных фантомных lifecycle внесено шагом 20 (`79832ff`/`e716430`). Blocker 11 закрыт целиком шагом 22 (фазовая нативная инструментация `NATIVE-ALLOC-PHASE`/`MEMORY-PLATEAU`). Сборка/тесты — по решению заказчика: единое распознавание собственных ордеров (`e1-` в `BotClientIdPrefixes` + intent-журнал + `BotOrderIds`), гонки `EXEC-INTENT-NOT-FOUND`/orphan-adopt, замыкание фантомных external lifecycle, расчёт dust, снятие вечного entry-freeze; атрибуция ступени памяти первого инференса + baseline-reset/dedup `MEMORY-GROWTH`; телеметрия отменённых инференсов (Phase 2.6). Регрессионные юнит-тесты; сборка/тесты — по решению заказчика.
13. **Повторный soak 48–72 ч (Phase 3.1)** ← **следующий исполнимый шаг** на замороженной версии после п. 12: пересечение 00:00 UTC + плановый fault-injection 2–4 ч (сценарии Blocker 8/10: resting own entry дольше интервала recon, external Confirm adopt, lookback >24 ч, рестарт с позицией, дрейф часов ±2 с, гонка OCO, dust, 429, ручное вмешательство). Конфиг/формулы/backend не менять; `SoakMode=true`; артефакты строго `tools/collect_soak.py` (E1 JSONL/state обязательны, не только логи).
14. **Анализ soak → E1/E0 acceptance:** `unresolved=0` **и** `e1_unresolved=0`, evidence replayed, один terminal outcome, validated fees/net R (сверить по JSONL, включая external BTC 02–03.12 если ledger сохранён), память плоская после первого инференса, latency в пределах (включая отменённые инференсы); сверка индикаторов с эталонами. Только после этого formal close Phase 2/3.
15. ~~**Phase 7 + 7.1**~~ — `[code]` 2026-12-22 (шаг 23, коммиты `b1571c7`/`<этот>`): автобюджет по фактической latency, роль по факту (Off на слабом железе без пользы), парный учёт цена/польза с исключением liquidity/data-отказов, аудит опоздавших veto, периодический shadow-прогон вне entry-пути, run-шапка AI. Прежняя формулировка: бюджет LLM-veto по фактической latency и отчёт «цена/польза Shadow» (06–07.12: 6/6 cancelled при бюджете ~10 с — гарантированный ноль пользы при полной ресурсной цене); решение: бюджет ≥ генерации, модель меньше, периодический shadow-прогон или Off по дефолту на RX590; late-veto и liquidity/data rejects не смешивать.
16. **Phase 8.3/8.1/8.4 → Phase 4/5:** защита/post-only/anti-chase и P2.6 только на валидных outcomes после фикса формул; нужна выборка сделок, а не 24–72 ч сырых логов (06–07.12 дал первые 3 закрытых lifecycle — недостаточно). **8.1/8.2/8.3/8.4 внесены в код шагами 24–27 (Phase 8 закрыта в коде); runtime-приёмка — soak п. 13, статистика — на валидных outcomes.**
17. **Phase 4–11:** статистика, EdgeGate, события, LLM-роли, исполнение, капитал, надёжность, Live ramp-up. Live запрещён до E0 и подтверждённого edge.
