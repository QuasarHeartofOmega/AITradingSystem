# E1 ledger — storage contract + runtime wiring

**Status:** contracts, storage, runtime producers and unexecuted regression tests added. Decision/entry/protection/exit/outcome paths are wired through `E1Runtime`; restart/polling recovery is code-only. No builds, compilations or tests were run. Demo acceptance is still open; this does not establish any trading results.

## Partition and files

`JsonE1Ledger` writes below `data/ledger/{environment}-{source}/{accountFingerprint}/`:

- `decisions.jsonl` — one final gate decision per `DecisionId`;
- `fills.jsonl` — idempotent fill deltas per `FillId`;
- `outcomes.jsonl` — one current outcome per `LifecycleId`.

Environment, source and hashed account fingerprint are constructor constraints and are checked on every record. Paper/replay fills cannot enter a Demo/Live partition. Shadow has no fills. Use a stable `Position.Id` across restarts; use the entry intent id for a `NoFill` lifecycle. `RunId` identifies an attempt/process, not a new trade.

The caller supplies `ConfigHash`, `BuildHash` (or explicit `unknown`), point-in-time features, gate versions and a **hashed** account fingerprint. Never put API keys, raw account ids or full balances in this ledger.

## Durability and conflicts

Each JSONL envelope contains an identity, SHA-256 payload hash and record. Appends use `FileStream.Flush(flushToDisk: true)`. A replay with the same identity and payload returns `false`; a conflicting payload throws `LedgerConflictException`. A torn/corrupt line or corrupt partition fails closed with an exception, rather than silently starting an empty ledger.

This is a **single-writer** store (the application process). The async gate serializes its calls, not multiple processes sharing a directory. Stop the application before inspecting/repairing files; keep backups. Do not delete an unresolved outcome to make a conflicting final result fit.

## Fill and fee semantics

- `ExchangeTrade`: actual exchange trade id and trade fee; required for statistically usable Demo/Live outcomes.
- `OrderCumulativeDelta`: new quantity derived from an order cumulative snapshot; not a fabricated `myTrades` id. Its fee is a delta, not the cumulative fee copied again.
- `PaperSimulation` / `ReplaySimulation`: explicitly simulated, never mixed with exchange evidence.
- `Quantity` is the new delta; `CumulativeFilledQuantity` is the order snapshot.
- Fee assets are preserved. Base/BNB fees require an evidenced conversion (`ConvertedQuote`, rate and timestamp). Without a valuation use `Unvalued`, `FeeQuote = null`: the outcome is not statistically usable. Zero fee uses `NotApplicable` and quote zero. Never substitute a balance delta or assume a base/BNB fee is quote currency.

## Outcome semantics

`NoFill`, `Hold`, rejected/cancelled/unfilled entry intents are not trades. A position outcome links decision → entry intent → entry fills → protection identity/resolution → exit fills, including dust quantity. An `Unresolved` outcome may be replaced by a final outcome once; final outcomes are immutable. `LoadOutcomesAsync` returns the latest outcome per lifecycle, not every revision.

For `Closed`, gross is calculated from actual average entry/exit prices and **exit quantity**; net is gross minus valued round-trip fees; net R is net divided by the original quote risk. Slippage is diagnostic against an arrival benchmark and is not deducted again from actual-fill gross. Dust is not counted as realized exit quantity. Missing fees, risk, fills, protection resolution or an unresolved reason excludes the outcome from `IsStatisticallyUsable`.

The storage layer checks linked fill ids, roles, evidence, fee totals and arithmetic. `E1Runtime` obtains exchange trades/fees from `myTrades` or executionReport trade ids, persists entry identity before submission, records protection identity/resolution, and reconciles restart/polling without creating a second lifecycle outcome. Base-asset fees are valued at the same fill price with conversion evidence; BNB/other non-quote fees remain `Unvalued` until separate conversion evidence exists. Demo acceptance remains open.

## Applied exchange facts vs. deferred evidence (Phase 1.5)

An exchange fill is a fact; the ledger is evidence about that fact. `E1Runtime` therefore separates the two:

- **Write-ahead entry path stays fail-closed.** `PrepareEntryAsync`, `RecordDecisionAsync` and `RecordEntryResultAsync` still throw on ledger failure, so an entry cannot be submitted without durable identity.
- **Applied-fact path is fail-safe.** `RecordOrderAsync`, `RecordReportAsync`, `RecordProtectionAsync`, `AttachPositionAsync` and `RefreshOutcomeAsync` never propagate a ledger exception into the trading loop. A failure is logged as `E1-EVIDENCE-DEFERRED`, queued (bounded, 512 items) and replayed by `ReconcileAsync` (`E1-EVIDENCE-REPLAYED`). Replay is idempotent: fills dedup by `FillId`, outcomes by lifecycle.
- **Deferred evidence freezes entries, not exits.** While `EvidencePendingCount > 0` and `Trading:EvidenceFailureFreezesEntries=true`, reconciliation reports `E1-EVIDENCE-PENDING` and marks execution state untrusted. Position protection and closing continue: a journal outage must not leave a position open or trigger a second sell (Blocker 5, 2026-11-27: 17 sells of one DASH lifecycle).
- **Identity is repaired, not fatal.** An adopted orphan without E1 identity gets it from the execution journal (`RestoreIdentityAsync`) or is explicitly marked `external:` (`E1-EXTERNAL-IDENTITY`). An outcome record without identity is skipped with `E1-OUTCOME-SKIPPED` instead of throwing `E1 identity is required` into reconcile.
- **Lifetime quantity accounting.** `Position.LifetimeBoughtQuantity` / `LifetimeSoldQuantity` cap the total sellable volume of one lifecycle across SL, reconcile, manual and kill-switch contours. A request above the remaining allowance raises `CLOSE-OVERSELL-ANOMALY` and is clamped, never sent.

Demo regression acceptance for these paths is still open (`[accept]` in `docs/history/MASTER-PLAN.md`, Phase 1.5).

## External/manual lifecycles (Blocker 8, step 13 — 2026-12-02)

An adopted manual balance is a real position with real exchange fills, but its entry did not pass an engine gate. The producer therefore treats it explicitly instead of inventing an entry:

- **Canonical identity.** `ExternalIdentity` derives both ids from the stable `Position.Id`: `entry_intent = external:{lifecycle}`, `decision = external:{lifecycle}` — exactly one prefix. Legacy `external:external:…` decisions are collapsed (`E1-IDENTITY-NORMALIZED`) without touching lifecycle/entry intent, so already-written outcome rows stay valid. `EnsureExternalDecisionAsync` writes the matching decision record (`gate_stage=external-adoption`, `reason_code=external_manual_position`) once, so `EnsureOutcomeDecisionLinkAsync` no longer creates a recovery link on every reconcile pass.
- **Chunked history.** `MyTradesHistoryReader` splits `Trading:ExternalAdoptionLookbackHours` into windows of `Trading:ExternalMyTradesWindowHours` (default 23, hard exchange limit 24). A saturated window (page = limit) is halved down to one minute; `-1127` also halves the window instead of aborting. Trades are deduped by id, sorted by (time, id), and completeness is reported (`IsComplete`). `mytrades-vwap` is only claimed when a fully read history covers the observed quantity; otherwise the basis stays `mark-price-estimate` with `EXTERNAL-ENTRY-INCOMPLETE` / `EXTERNAL-ENTRY-ESTIMATED`.
- **Entry evidence.** `ExternalEntryAllocation.SelectForQuantity` picks the newest exchange buys that fit the adopted quantity (a real trade is never cut into a fake partial). `E1Runtime.RecordExternalEntryAsync` writes them as `ExchangeTrade` fills with `ClientOrderId = external:{orderId}` (myTrades has no clientOrderId), valuing base-asset fees at the same fill price. Uncovered volume raises `EXTERNAL-ENTRY-EVIDENCE-PARTIAL`.
- **Outcome repair, not reconcile failure.** When an observed exit is not backed by confirmed entry fills, the outcome is written as `Unresolved` with `EntryEvidenceIncomplete=true` and `UnresolvedReason=entry-evidence-incomplete` (`E1-OUTCOME-ENTRY-EVIDENCE`). Storage allows `exit + dust > entry` **only** for such unresolved records; `Closed` with that flag is rejected, and the flag never becomes statistically usable. The field is serialized only when true, so payload hashes of pre-existing rows are unchanged. Initial risk is computed only when the stop is on the losing side of entry (`E1-RISK-INVALID` otherwise) — a trailing stop above an estimated entry no longer produces a fabricated net R.
- **Bounded evidence replay.** Deferred writes are retried up to 8 times; after that they move to a retained dead-letter queue (`E1-EVIDENCE-ABANDONED`) instead of looping forever. `ReconciliationService` freezes entries for pending evidence, dead-letter items and lifecycles with unconfirmed entry (`E1-OUTCOME-ESTIMATE`); protection and closing keep working.
- **Thread-safe protection reads.** `Position.SnapshotProtection()` returns the current list plus history under the same lock used by `SetProtection`; `E1Runtime` reconciles from that snapshot (the live-list enumeration caused `Collection was modified`).
- **No re-adoption after a terminal close.** A terminal external/Mixed close writes `ExternalTerminalCloseRecord` into `data/state/external_positions.json` (`EXTERNAL-TERMINAL-CLOSE`) and remembers the exit orderId as a bot order. Detection then compares the observed balance against exchange history after the close: `EXTERNAL-READOPT-BLOCKED` (stale balance), `EXTERNAL-READOPT-CONFIRMED` (a new non-bot buy covers the volume), `EXTERNAL-READOPT-EXCESS` (balance exceeds what was sold). Verification is throttled by `Trading:ExternalReadoptVerifyCooldownSeconds`.

Unit tests: `AITradingSystem.Tests/Blocker8ExternalLifecycleTests.cs` — added, **not executed** in this pass. Fault-injection and the Demo cross-check of the 2026-11-28 external DASH lifecycle remain `[accept]`.
