#!/usr/bin/env python3
"""Phase 3.1 / 2.6: сбор артефактов soak-прогона одним архивом.

Логи 28–29.11 пришли без E1 JSONL, без state и без отдельного ai inference-канала,
поэтому soak нельзя было ни атрибутировать (build/config hash), ни пересчитать
по машинному журналу. Скрипт собирает всё, что нужно для разбора, в один zip:

  logs/trading-*.log, trades-*.log, exchange-*.log, ai-*.log, ai-native-*.log, news-*.log
  data/ledger/<env>-<source>/<account>/{decisions,fills,outcomes}.jsonl
  data/state/*.json           (positions/risk-state/execution journal/external positions)
  data/trades.json
  appsettings.json, symbols.json  (маскированные)
  manifest.json               (RUN-HEADER, счётчики событий, окна времени, размеры)

Запуск (рядом с exe, где лежат logs/ и data/):
    python tools/collect_soak.py --runtime "C:/AITradingSystem" --out soak-20261202.zip
    python tools/collect_soak.py --runtime . --since 2026-12-01T00:00:00 --no-mask

Скрипт ничего не отправляет наружу и не меняет файлы прогона. Маскирование по умолчанию
включено: ключи/подписи/listenKey вырезаются, полные account dumps не публикуются.
"""

from __future__ import annotations

import argparse
import json
import re
import zipfile
from collections import Counter
from datetime import datetime, timezone
from pathlib import Path

LOG_GLOBS = [
    "trading-*.log",
    "trades-*.log",
    "exchange-*.log",
    "ai-*.log",          # включает ai-native-*.log — отдельный канал обязателен
    "news-*.log",
]

STATE_GLOBS = ["*.json"]
LEDGER_GLOBS = ["decisions.jsonl", "fills.jsonl", "outcomes.jsonl"]

SECRET_RE = re.compile(
    r"((?:signature|api_key|apiKey|api_secret|secret_key|X-MBX-APIKEY|listenKey|token|password)"
    r"[\"'\s]*[:=]\s*[\"']?)([^\"'\s&,;}\]]+)",
    re.IGNORECASE,
)

HEADER_RE = re.compile(r"RUN-HEADER\s+(.*)$")
EVENT_RE = re.compile(r"\]\s+\[[a-z\-]+\]\s+(?:[A-Za-z0-9_]+:\s+)?([A-Z][A-Z0-9\-]{3,})")
TIME_RE = re.compile(r"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+\-]\d{2}:\d{2})")

# Классы событий, по которым строится отчёт soak (не сырые строки повторов).
EVENT_CLASSES = {
    "decisions": ["PRE-SCORE", "ENGINE-SIGNAL", "OUTCOME"],
    "execution": ["ORDER", "FILL", "PROTECTION", "OCO", "CLOSE-TRIGGER"],
    "reconciliation": ["RECON-START", "RECON-SUMMARY", "RECON-FAIL", "EXECUTION-STATE-BLOCKED"],
    "market_data": ["DATA-STALE", "DATA-STREAM-DIAG", "DATA-QUARANTINE", "DATA-SYMBOL-PARKED",
                    "DATA-KLINE-PROBE", "WS-DOWN", "WS-UP"],
    "external": ["EXTERNAL-POSITION-DETECTED", "EXTERNAL-DUST", "EXTERNAL-ADOPT", "EXTERNAL-RELEASE"],
    "evidence": ["E1-EVIDENCE-DEFERRED", "E1-EVIDENCE-REPLAYED", "E1-EVIDENCE-ABANDONED",
                 "E1-OUTCOME-ENTRY-EVIDENCE", "E1-OPERATOR-RESOLVED", "E1-OPERATOR-ARCHIVED"],
    "liveness": ["RESOURCE-HEARTBEAT", "LOOP-HEARTBEAT-MISSING", "LOOP-STALL", "LOOP-PHASE-TIMEOUT",
                 "MEMORY-GROWTH", "MEMORY-BASELINE-RESET", "MODEL-LOAD", "TIME-SYNC-RETRY", "TIME-SYNC-RESYNC"],
    "news": ["NEWS-POLL", "NEWS-LIVENESS", "NEWS-FAILURE"],
    "ai": ["AI-INFERENCE", "AI-SIGNAL", "AI-EXHAUSTED", "AI-PARSE-FAIL", "LLM-VETO"],
}

# Blocker 9: критерий soak проверяет ОБА счётчика — unresolved и e1_unresolved.
RECON_SUMMARY_RE = re.compile(
    r"RECON-SUMMARY\s+positions=(\d+)\s+orphan_oco=(\d+)\s+orphan_orders=(\d+)\s+external_orders=(\d+)"
    r"\s+protection_missing=(\d+)\s+unresolved=(\d+)(?:\s+e1_unresolved=(\d+))?\s+entries_allowed=(\w+)"
)


def mask(text: str) -> str:
    return SECRET_RE.sub(lambda m: m.group(1) + "***", text)


def parse_since(value: str | None) -> datetime | None:
    if not value:
        return None
    parsed = datetime.fromisoformat(value)
    return parsed if parsed.tzinfo else parsed.replace(tzinfo=timezone.utc)


def line_time(line: str) -> datetime | None:
    match = TIME_RE.match(line)
    if not match:
        return None
    try:
        return datetime.strptime(match.group(1), "%Y-%m-%d %H:%M:%S.%f %z")
    except ValueError:
        return None


def collect(runtime: Path, since: datetime | None, do_mask: bool):
    """Возвращает (файлы для архива, manifest). Файлы — пары (arcname, bytes)."""
    payloads: list[tuple[str, bytes]] = []
    headers: list[str] = []
    events: Counter[str] = Counter()
    classes: Counter[str] = Counter()
    window: dict[str, str | None] = {"first": None, "last": None}
    per_channel: dict[str, dict[str, int]] = {}
    recon_last: dict | None = None
    e1_active_unresolved: dict[str, int] = {}

    logs_dir = runtime / "logs"
    for pattern in LOG_GLOBS:
        for path in sorted(logs_dir.glob(pattern)):
            kept: list[str] = []
            channel_events = 0
            for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
                stamp = line_time(line)
                if since and stamp and stamp < since:
                    continue
                if stamp:
                    iso = stamp.isoformat()
                    if window["first"] is None or iso < window["first"]:
                        window["first"] = iso
                    if window["last"] is None or iso > window["last"]:
                        window["last"] = iso

                header = HEADER_RE.search(line)
                if header and header.group(1) not in headers:
                    headers.append(header.group(1))

                event = EVENT_RE.search(line)
                if event:
                    code = event.group(1)
                    events[code] += 1
                    channel_events += 1
                    for name, prefixes in EVENT_CLASSES.items():
                        if any(code.startswith(prefix) for prefix in prefixes):
                            classes[name] += 1

                recon = RECON_SUMMARY_RE.search(line)
                if recon:
                    recon_last = {
                        "positions": int(recon.group(1)),
                        "orphan_oco": int(recon.group(2)),
                        "orphan_orders": int(recon.group(3)),
                        "external_orders": int(recon.group(4)),
                        "protection_missing": int(recon.group(5)),
                        "unresolved": int(recon.group(6)),
                        "e1_unresolved": int(recon.group(7)) if recon.group(7) is not None else None,
                        "entries_allowed": recon.group(8).lower() == "true",
                    }

                kept.append(mask(line) if do_mask else line)

            data = ("\n".join(kept) + "\n").encode("utf-8")
            payloads.append((f"logs/{path.name}", data))
            per_channel[path.name] = {"lines": len(kept), "bytes": len(data), "events": channel_events}

    data_dir = runtime / "data"
    ledger_rows: dict[str, int] = {}
    for pattern in LEDGER_GLOBS:
        for path in sorted((data_dir / "ledger").rglob(pattern)):
            text = path.read_text(encoding="utf-8", errors="replace")
            rows = [row for row in text.splitlines() if row.strip()]
            ledger_rows[str(path.relative_to(runtime)).replace("\\", "/")] = len(rows)
            payloads.append((f"data/ledger/{path.relative_to(data_dir / 'ledger').as_posix()}",
                             (mask(text) if do_mask else text).encode("utf-8")))

            # Blocker 9: активные unresolved lifecycle прямо из outcomes.jsonl —
            # status=unresolved без операторского разрешения (manual-entry/unresolved-archive).
            if path.name == "outcomes.jsonl":
                active = 0
                for row in rows:
                    try:
                        envelope = json.loads(row)
                    except json.JSONDecodeError:
                        continue
                    # JSONL — конверт {id, payload_hash, record}; запись внутри record.
                    record = envelope.get("record", envelope)
                    if record.get("status") == "unresolved" and not record.get("operator_resolution"):
                        active += 1
                e1_active_unresolved[str(path.relative_to(runtime)).replace("\\", "/")] = active

    for path in sorted((data_dir / "state").glob("*.json")):
        text = path.read_text(encoding="utf-8", errors="replace")
        payloads.append((f"data/state/{path.name}", (mask(text) if do_mask else text).encode("utf-8")))

    trades = data_dir / "trades.json"
    if trades.exists():
        text = trades.read_text(encoding="utf-8", errors="replace")
        payloads.append(("data/trades.json", (mask(text) if do_mask else text).encode("utf-8")))

    for name in ("appsettings.json", "symbols.json"):
        path = runtime / name
        if path.exists():
            text = path.read_text(encoding="utf-8", errors="replace")
            payloads.append((name, (mask(text) if do_mask else text).encode("utf-8")))

    manifest = {
        "collected_at_utc": datetime.now(timezone.utc).isoformat(),
        "runtime_path": str(runtime),
        "since": since.isoformat() if since else None,
        "masked": do_mask,
        "run_headers": headers,
        "log_window": window,
        "channels": per_channel,
        "event_counts_raw_lines": dict(events.most_common()),
        "event_classes": dict(classes),
        "e1_ledger_rows": ledger_rows,
        "recon_last": recon_last,
        "e1_active_unresolved_by_file": e1_active_unresolved,
        "warnings": [],
    }

    if not any(name.startswith("logs/ai-") for name, _ in payloads):
        manifest["warnings"].append("нет ai-канала: inference-статистику посчитать нечем")
    if not ledger_rows:
        manifest["warnings"].append("нет E1 JSONL: net outcomes/fees не восстановить")
    if not headers:
        manifest["warnings"].append("нет RUN-HEADER: прогон не атрибутирован (build/config hash)")
    if not any("RESOURCE-HEARTBEAT" in code for code in events):
        manifest["warnings"].append("нет RESOURCE-HEARTBEAT: тренд памяти/latency не подтверждён")

    # Blocker 9: критерий soak — unresolved=0 И e1_unresolved=0 (оба счётчика RECON-SUMMARY).
    if recon_last is None:
        manifest["warnings"].append("нет RECON-SUMMARY: критерий unresolved/e1_unresolved не проверен")
    elif recon_last["e1_unresolved"] is None:
        manifest["warnings"].append("RECON-SUMMARY без e1_unresolved: сборка до Blocker 9 — критерий soak не проверен")
    elif recon_last["e1_unresolved"] > 0:
        manifest["warnings"].append(
            f"критерий soak: e1_unresolved={recon_last['e1_unresolved']} != 0 — незамкнутые E1 lifecycle "
            "(разбор: manual-entry или архивация во вкладке «Торговля»)")
    active_total = sum(e1_active_unresolved.values())
    if active_total > 0:
        manifest["warnings"].append(
            f"outcomes.jsonl: активных unresolved lifecycle {active_total} (без операторского разрешения) — "
            "e1_unresolved должен быть разобран до приёмки soak")

    return payloads, manifest


def main() -> int:
    parser = argparse.ArgumentParser(description="Сбор артефактов soak (logs + E1 JSONL + state)")
    parser.add_argument("--runtime", default=".", help="каталог рядом с exe (logs/, data/, appsettings.json)")
    parser.add_argument("--out", default=None, help="итоговый zip (по умолчанию soak-<дата>.zip)")
    parser.add_argument("--since", default=None, help="отсечь строки логов раньше ISO-времени")
    parser.add_argument("--no-mask", action="store_true", help="не маскировать секреты (только локально!)")
    args = parser.parse_args()

    runtime = Path(args.runtime).expanduser().resolve()
    if not (runtime / "logs").exists():
        print(f"нет каталога logs в {runtime}")
        return 2

    payloads, manifest = collect(runtime, parse_since(args.since), not args.no_mask)
    out = Path(args.out) if args.out else Path(f"soak-{datetime.now():%Y%m%d-%H%M}.zip")

    with zipfile.ZipFile(out, "w", zipfile.ZIP_DEFLATED) as archive:
        archive.writestr("manifest.json", json.dumps(manifest, ensure_ascii=False, indent=2))
        for arcname, data in payloads:
            archive.writestr(arcname, data)

    print(f"архив: {out}  файлов: {len(payloads) + 1}")
    print(f"окно логов: {manifest['log_window']['first']} .. {manifest['log_window']['last']}")
    print(f"E1 строки: {manifest['e1_ledger_rows']}")
    print(f"RECON-SUMMARY (последний): {manifest['recon_last']}")
    for warning in manifest["warnings"]:
        print(f"ВНИМАНИЕ: {warning}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
