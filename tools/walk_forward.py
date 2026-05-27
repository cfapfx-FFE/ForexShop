"""
Walk-forward harness — sequential out-of-sample folds, NO parameter optimization.

The algorithm config is held fixed; this script chops a calendar range into
N back-to-back test windows and runs `lean backtest forexshop` once per
fold, harvesting the per-run CSVs into a per-fold report directory and
emitting a single aggregate summary table.

Mechanism: writes `lean/forexshop/wf_window.json` ({"start","end"}) before
each fold. `Main.cs.Initialize` reads that file (if present) and pins the
backtest window — see `TryReadWalkForwardWindow`. The file lives inside the
project mount so the LEAN Docker container sees it without env-var plumbing.

Usage:
    python tools/walk_forward.py                       # defaults: 6 monthly folds over 2025-10..2026-03
    python tools/walk_forward.py --start 2024-04-01 --end 2026-03-31 --fold-days 90
    python tools/walk_forward.py --folds "2025-10-01:2025-12-31,2026-01-01:2026-03-31"

Defaults match the continuous data block currently on disk; widen by passing
explicit --start/--end after running `lean data download` for the new range.

Outputs:
    lean/reports/wf/<run-stamp>/
        summary.md
        folds.csv
        fold_01_<start>_<end>/        (full analyze_run.py output)
        fold_02_<start>_<end>/
        ...

No optimization — every fold sees the exact same code, regime config, alpha
config, and risk preset. The summary table is purely a stability/edge readout
across windows.
"""

from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
from dataclasses import dataclass
from datetime import date, datetime, timedelta
from pathlib import Path

import pandas as pd


REPO = Path(__file__).resolve().parents[1]
LEAN_DIR = REPO / "lean"
PROJECT_DIR = LEAN_DIR / "forexshop"
STORAGE = LEAN_DIR / "storage"
BACKTESTS = PROJECT_DIR / "backtests"
WF_WINDOW_FILE = PROJECT_DIR / "wf_window.json"
ANALYZE_RUN = REPO / "tools" / "analyze_run.py"


@dataclass
class Fold:
    idx: int
    start: date
    end: date

    @property
    def label(self) -> str:
        return f"fold_{self.idx:02d}_{self.start:%Y%m%d}_{self.end:%Y%m%d}"


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--start", default="2025-10-01", help="Walk-forward range start (YYYY-MM-DD).")
    p.add_argument("--end", default="2026-03-31", help="Walk-forward range end (YYYY-MM-DD).")
    p.add_argument("--fold-days", type=int, default=30,
                   help="Calendar days per test fold (default 30 = monthly).")
    p.add_argument("--folds", default=None,
                   help="Explicit fold list 'start1:end1,start2:end2,...' — overrides --start/--end/--fold-days.")
    p.add_argument("--skip-analyze", action="store_true",
                   help="Don't invoke analyze_run.py per fold (faster smoke).")
    p.add_argument("--dry-run", action="store_true",
                   help="Print fold list and exit without running backtests.")
    return p.parse_args()


def build_folds(args: argparse.Namespace) -> list[Fold]:
    if args.folds:
        out = []
        for i, chunk in enumerate(args.folds.split(","), start=1):
            s, e = chunk.split(":")
            out.append(Fold(i, date.fromisoformat(s.strip()), date.fromisoformat(e.strip())))
        return out
    start = date.fromisoformat(args.start)
    end = date.fromisoformat(args.end)
    folds: list[Fold] = []
    cur = start
    i = 1
    while cur <= end:
        fold_end = min(cur + timedelta(days=args.fold_days - 1), end)
        folds.append(Fold(i, cur, fold_end))
        cur = fold_end + timedelta(days=1)
        i += 1
    return folds


def write_window_file(fold: Fold) -> None:
    payload = {"start": fold.start.isoformat(), "end": fold.end.isoformat()}
    WF_WINDOW_FILE.write_text(json.dumps(payload, indent=2), encoding="utf-8")


def run_backtest() -> int:
    # `lean backtest forexshop` from inside lean/ (project-relative).
    proc = subprocess.run(
        ["lean", "backtest", "forexshop"],
        cwd=LEAN_DIR,
        shell=True,  # Windows: lean.exe is on PATH via shim
    )
    return proc.returncode


def latest_storage_stamp(before_ts: float) -> str | None:
    """Return the stamp of the trade journal whose mtime is the latest AFTER the run started."""
    candidates = [
        p for p in STORAGE.glob("trade_journal_*.csv")
        if p.stat().st_mtime >= before_ts
    ]
    if not candidates:
        return None
    chosen = max(candidates, key=lambda p: p.stat().st_mtime)
    return chosen.stem.removeprefix("trade_journal_")


def harvest_fold(fold: Fold, run_dir: Path, stamp: str) -> Path:
    """Copy per-fold CSVs from lean/storage/ into the run's fold directory."""
    fold_dir = run_dir / fold.label
    fold_dir.mkdir(parents=True, exist_ok=True)
    for name in (f"trade_journal_{stamp}.csv",
                 f"supervisor_audit_{stamp}.csv",
                 "regime_log.csv", "cross_corr_log.csv", "global_vol_log.csv"):
        src = STORAGE / name
        if src.exists():
            shutil.copy2(src, fold_dir / name)
    (fold_dir / "wf_window.json").write_text(
        json.dumps({"start": fold.start.isoformat(),
                    "end": fold.end.isoformat(),
                    "stamp": stamp}, indent=2),
        encoding="utf-8")
    return fold_dir


def fold_stats(fold_dir: Path, stamp: str) -> dict:
    tj = fold_dir / f"trade_journal_{stamp}.csv"
    if not tj.exists():
        return {"n": 0, "pf": float("nan"), "expect_R": float("nan"),
                "win_rate": float("nan"), "total_R": 0.0, "total_pnl": 0.0,
                "max_dd_pnl": 0.0, "max_dd_R": 0.0}
    df = pd.read_csv(tj, parse_dates=["entry_utc", "exit_utc"])
    if len(df) == 0:
        return {"n": 0, "pf": float("nan"), "expect_R": float("nan"),
                "win_rate": float("nan"), "total_R": 0.0, "total_pnl": 0.0,
                "max_dd_pnl": 0.0, "max_dd_R": 0.0}
    wins = df.loc[df["r"] > 0, "realized_pnl"].sum()
    losses = df.loc[df["r"] <= 0, "realized_pnl"].sum()
    pf = (wins / -losses) if losses != 0 else float("inf")
    ord_ = df.sort_values("exit_utc")
    cum_pnl = ord_["realized_pnl"].cumsum()
    cum_r = ord_["r"].cumsum()
    dd_pnl = float((cum_pnl - cum_pnl.cummax()).min())
    dd_r = float((cum_r - cum_r.cummax()).min())
    return {
        "n": len(df),
        "pf": pf,
        "expect_R": float(df["r"].mean()),
        "win_rate": float((df["r"] > 0).mean()),
        "total_R": float(df["r"].sum()),
        "total_pnl": float(df["realized_pnl"].sum()),
        "max_dd_pnl": dd_pnl,
        "max_dd_R": dd_r,
    }


def write_summary(run_dir: Path, rows: list[dict]) -> Path:
    df = pd.DataFrame(rows)
    csv_path = run_dir / "folds.csv"
    df.to_csv(csv_path, index=False)
    md = run_dir / "summary.md"
    lines = [
        f"# Walk-forward summary — `{run_dir.name}`",
        f"\nfolds: **{len(rows)}** | "
        f"range: {rows[0]['start']} -> {rows[-1]['end']}\n",
        "| # | start | end | n | PF | E[R] | win% | total R | total P&L | maxDD P&L | maxDD R | status |",
        "|---|---|---|---|---|---|---|---|---|---|---|---|",
    ]
    for r in rows:
        pf = "inf" if r["pf"] == float("inf") else f"{r['pf']:.2f}"
        lines.append(
            f"| {r['idx']:02d} | {r['start']} | {r['end']} | {r['n']} | {pf} | "
            f"{r['expect_R']:+.3f} | {r['win_rate']*100:.0f}% | {r['total_R']:+.1f}R | "
            f"{r['total_pnl']:+,.0f} | {r['max_dd_pnl']:+,.0f} | {r['max_dd_R']:+.1f}R | "
            f"{r['status']} |"
        )

    # Pooled rollup across folds (treats every trade equally — apples-to-apples
    # with a single-shot backtest of the same total window).
    finished = [r for r in rows if r["status"] == "ok"]
    if finished:
        n = sum(r["n"] for r in finished)
        tot_pnl = sum(r["total_pnl"] for r in finished)
        tot_r = sum(r["total_R"] for r in finished)
        avg_pf = pd.Series([r["pf"] for r in finished if r["pf"] not in (float("inf"), float("nan"))]).mean()
        worst_dd_pnl = min(r["max_dd_pnl"] for r in finished)
        worst_dd_r = min(r["max_dd_R"] for r in finished)
        pos_folds = sum(1 for r in finished if r["total_R"] > 0)
        lines += [
            "",
            "## Aggregate",
            f"- trades (pooled): **{n}**",
            f"- total P&L (sum of folds): **{tot_pnl:+,.0f}**",
            f"- total R (sum of folds): **{tot_r:+.1f}R**",
            f"- mean PF across folds: **{avg_pf:.2f}**" if not pd.isna(avg_pf) else "- mean PF: n/a",
            f"- positive-R folds: **{pos_folds}/{len(finished)}**",
            f"- worst single-fold drawdown: P&L `{worst_dd_pnl:+,.0f}` · R `{worst_dd_r:+.1f}R`",
            "",
            "_No parameter optimization across folds — identical algorithm/regime/risk config in every run._",
        ]
    md.write_text("\n".join(lines), encoding="utf-8")
    return md


def run_analyze(fold_dir: Path, stamp: str) -> None:
    """Invoke analyze_run.py against this fold's harvested storage."""
    # analyze_run takes --storage <dir> and writes into lean/reports/<stamp>/.
    # We point it at the per-fold dir and then move its output into the fold dir.
    proc = subprocess.run(
        [sys.executable, str(ANALYZE_RUN), "--storage", str(fold_dir), "--stamp", stamp],
        cwd=REPO,
    )
    if proc.returncode != 0:
        print(f"  analyze_run.py failed for {fold_dir.name} (rc={proc.returncode}) — continuing")
        return
    produced = LEAN_DIR / "reports" / stamp
    if produced.exists():
        target = fold_dir / "report"
        if target.exists():
            shutil.rmtree(target)
        shutil.move(str(produced), str(target))


def main() -> int:
    args = parse_args()
    folds = build_folds(args)

    print(f"Walk-forward: {len(folds)} folds")
    for f in folds:
        print(f"  {f.idx:02d}  {f.start} -> {f.end}  ({(f.end - f.start).days + 1}d)")
    if args.dry_run:
        return 0

    run_stamp = datetime.now().strftime("%Y%m%d_%H%M%S")
    run_dir = LEAN_DIR / "reports" / "wf" / run_stamp
    run_dir.mkdir(parents=True, exist_ok=True)
    print(f"\nReports -> {run_dir}\n")

    rows: list[dict] = []
    for fold in folds:
        print(f"=== {fold.label} ===")
        write_window_file(fold)
        t0 = datetime.now().timestamp()
        rc = run_backtest()
        if rc != 0:
            print(f"  backtest FAILED (rc={rc}); recording placeholder row")
            rows.append({"idx": fold.idx, "start": fold.start.isoformat(),
                         "end": fold.end.isoformat(), "status": f"rc={rc}",
                         "n": 0, "pf": float("nan"), "expect_R": float("nan"),
                         "win_rate": float("nan"), "total_R": 0.0, "total_pnl": 0.0,
                         "max_dd_pnl": 0.0, "max_dd_R": 0.0})
            continue
        stamp = latest_storage_stamp(t0)
        if stamp is None:
            print("  no trade_journal_*.csv produced; recording placeholder")
            rows.append({"idx": fold.idx, "start": fold.start.isoformat(),
                         "end": fold.end.isoformat(), "status": "no-journal",
                         "n": 0, "pf": float("nan"), "expect_R": float("nan"),
                         "win_rate": float("nan"), "total_R": 0.0, "total_pnl": 0.0,
                         "max_dd_pnl": 0.0, "max_dd_R": 0.0})
            continue
        fold_dir = harvest_fold(fold, run_dir, stamp)
        stats = fold_stats(fold_dir, stamp)
        if not args.skip_analyze:
            run_analyze(fold_dir, stamp)
        rows.append({"idx": fold.idx, "start": fold.start.isoformat(),
                     "end": fold.end.isoformat(), "status": "ok",
                     "stamp": stamp, **stats})
        print(f"  ok  n={stats['n']}  PF={stats['pf']:.2f}  totalR={stats['total_R']:+.1f}")

    # Clean up the override file so the next plain `lean backtest forexshop`
    # falls back to its hardcoded defaults instead of silently re-using the
    # last fold's window.
    if WF_WINDOW_FILE.exists():
        WF_WINDOW_FILE.unlink()

    summary = write_summary(run_dir, rows)
    print(f"\nSummary -> {summary}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
