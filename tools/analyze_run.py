"""
Phase-2 per-run analysis.

Reads the four CSVs ForexShopAlgorithm writes per run from LEAN's storage dir,
joins them, and emits a markdown report + PNG charts under
    <repo>/lean/reports/<stamp>/

Usage:
    python tools/analyze_run.py                 # most recent run
    python tools/analyze_run.py --stamp 20251101_000000
    python tools/analyze_run.py --storage /custom/path

Dependencies: pandas, numpy, matplotlib.
    pip install pandas numpy matplotlib

Design goals (per ARCHITECTURE.md "Phase-2 analysis artifacts"):
  - assess regime classifier quality (distribution, stability, metric noise)
  - assess classifier-alpha link (fire rate per Kind, within-cell R distribution)
  - surface trade-management hints (MFE/MAE vs final R)

No backtest mutation — pure read-only post-processing.
"""

from __future__ import annotations

import argparse
import sys
from dataclasses import dataclass
from pathlib import Path
from typing import Optional

import matplotlib
matplotlib.use("Agg")  # headless — we write PNGs, never show interactively
import matplotlib.pyplot as plt
import numpy as np
import pandas as pd


# ----------------------------------------------------------------------------
# CSV loading
# ----------------------------------------------------------------------------

# Numeric regime fields that we treat as candidates for "metric quality"
# scoring. These are the columns that should — in theory — separate winning
# trades from losing ones within a (Kind, Source) cell. If they don't, that's
# evidence the metric is noise.
REGIME_NUMERIC_FIELDS = [
    "hurst", "atr_pct", "adx", "vol_of_vol", "lag1", "kurtosis",
    "range_exp", "dxy_corr", "spread_pct", "tickvol_pct", "ofi_pct",
]


@dataclass
class RunData:
    stamp: str
    trades: pd.DataFrame              # trade_journal_<stamp>.csv
    audit: Optional[pd.DataFrame]     # supervisor_audit_<stamp>.csv (sized/veto/kill)
    regime: Optional[pd.DataFrame]    # regime_log.csv (per-pair per-M15 snapshot)


def resolve_run(storage: Path, stamp: Optional[str]) -> RunData:
    """Locate and load the four CSVs for a given run stamp (defaults to latest)."""
    journals = sorted(storage.glob("trade_journal_*.csv"))
    if not journals:
        sys.exit(f"No trade_journal_*.csv found in {storage}")
    if stamp is None:
        chosen = journals[-1]
        stamp = chosen.stem.removeprefix("trade_journal_")
    else:
        chosen = storage / f"trade_journal_{stamp}.csv"
        if not chosen.exists():
            sys.exit(f"No trade journal for stamp {stamp} in {storage}")

    trades = pd.read_csv(chosen, parse_dates=["entry_utc", "exit_utc"])
    audit_path = storage / f"supervisor_audit_{stamp}.csv"
    audit = pd.read_csv(audit_path, parse_dates=["utc"]) if audit_path.exists() else None
    regime_path = storage / "regime_log.csv"
    regime = None
    if regime_path.exists():
        try:
            # regime_log.csv is overwritten each run; its first column is the timestamp.
            regime = pd.read_csv(regime_path, parse_dates=[0])
        except Exception as e:
            print(f"warning: could not parse regime_log.csv ({e}); skipping regime sections")

    return RunData(stamp=stamp, trades=trades, audit=audit, regime=regime)


# ----------------------------------------------------------------------------
# Chart helpers
# ----------------------------------------------------------------------------

def _save(fig, out_dir: Path, name: str) -> str:
    """Save a figure as PNG and return its relative href for the markdown."""
    out_dir.mkdir(parents=True, exist_ok=True)
    path = out_dir / f"{name}.png"
    fig.savefig(path, dpi=120, bbox_inches="tight")
    plt.close(fig)
    return f"charts/{name}.png"


def chart_equity_curve(trades: pd.DataFrame, out: Path) -> str:
    t = trades.sort_values("exit_utc").copy()
    t["cum_pnl"] = t["realized_pnl"].cumsum()
    t["cum_r"]   = t["r"].cumsum()
    # Also emit the same series as CSV — needed for downstream tooling
    # (walk-forward fold comparison, external risk dashboards) that doesn't
    # want to re-parse the trade journal.
    out.mkdir(parents=True, exist_ok=True)
    csv_path = out.parent / "equity_curve.csv"
    t[["exit_utc", "realized_pnl", "cum_pnl", "r", "cum_r"]].to_csv(csv_path, index=False)
    fig, ax = plt.subplots(figsize=(10, 4))
    ax.plot(t["exit_utc"], t["cum_pnl"], lw=1.2)
    ax.axhline(0, color="grey", lw=0.5)
    ax.set_title("Cumulative realized P&L (account ccy)")
    ax.set_xlabel("Trade exit (UTC)")
    ax.set_ylabel("Cumulative P&L")
    fig.autofmt_xdate()
    return _save(fig, out, "equity_curve")


def max_drawdown(series: pd.Series) -> tuple[float, float]:
    """Returns (peak-to-trough drop in series units, drop as fraction of peak).
    For a P&L series, fraction is signed only when peak != 0. For an R-cumulative
    series the fraction interpretation is fragile (R has no notional), so the
    caller may want to ignore the fraction column."""
    if series.empty:
        return 0.0, 0.0
    running_peak = series.cummax()
    drawdown = series - running_peak
    max_dd = float(drawdown.min())  # most negative = deepest drop
    peak_at_trough = float(running_peak[drawdown.idxmin()])
    pct = (max_dd / peak_at_trough) if peak_at_trough > 0 else float("nan")
    return max_dd, pct


def chart_r_histogram(trades: pd.DataFrame, out: Path) -> str:
    fig, axes = plt.subplots(1, 2, figsize=(11, 4), sharey=True)
    cells = trades.groupby(["source", "entry_kind"])
    for ax, src in zip(axes, ["VwapReversion", "TrendPullback"]):
        sub = trades[trades["source"] == src]["r"]
        if len(sub) == 0:
            ax.text(0.5, 0.5, f"no trades for {src}", ha="center", transform=ax.transAxes)
        else:
            ax.hist(sub.clip(-3, 3), bins=30, edgecolor="black", alpha=0.75)
            ax.axvline(sub.mean(), color="red", lw=1, label=f"mean R = {sub.mean():.2f}")
            ax.axvline(0, color="grey", lw=0.5)
            ax.legend()
        ax.set_title(f"{src} — R distribution (n={(trades['source']==src).sum()})")
        ax.set_xlabel("R-multiple (clipped to [-3, 3])")
    return _save(fig, out, "r_histogram")


def chart_kind_minutes(regime: pd.DataFrame, out: Path) -> Optional[str]:
    """Stacked bar: total minutes each pair spent in each RegimeKind."""
    if "Kind" not in regime.columns or "Symbol" not in regime.columns:
        return None
    # Each row = one M15 publish. Assume bar width = 15 min.
    pivot = (regime.groupby(["Symbol", "Kind"]).size() * 15).unstack(fill_value=0)
    kind_order = [k for k in ["MeanReverting", "Choppy", "Trending", "Unknown"] if k in pivot.columns]
    pivot = pivot[kind_order]
    fig, ax = plt.subplots(figsize=(10, 4))
    pivot.plot(kind="bar", stacked=True, ax=ax,
               color=["#4daf4a", "#999999", "#377eb8", "#e41a1c"][:len(kind_order)])
    ax.set_title("Minutes spent per RegimeKind, by pair")
    ax.set_ylabel("Minutes (sum across run)")
    ax.set_xlabel("")
    ax.legend(title="Kind", loc="upper right")
    fig.autofmt_xdate(rotation=0)
    return _save(fig, out, "kind_minutes")


def chart_hurst_distribution(regime: pd.DataFrame, out: Path,
                             mr_below: float, tr_above: float) -> Optional[str]:
    if "HurstExponent" not in regime.columns:
        return None
    fig, ax = plt.subplots(figsize=(8, 4))
    ax.hist(regime["HurstExponent"].dropna(), bins=60, edgecolor="black", alpha=0.75)
    ax.axvline(mr_below, color="#4daf4a", lw=1.5, label=f"MeanReverting < {mr_below}")
    ax.axvline(tr_above, color="#377eb8", lw=1.5, label=f"Trending > {tr_above}")
    ax.set_title("Hurst exponent distribution across all M15 snapshots")
    ax.set_xlabel("Hurst")
    ax.legend()
    return _save(fig, out, "hurst_distribution")


def chart_regime_metric_quality(trades: pd.DataFrame, out: Path) -> str:
    """For each (Source, Kind) cell, quartile-bucket each regime field at entry
    and show mean R per quartile. Wide spread = the field separates winners
    from losers (useful). Flat = noise within that cell."""
    cells = []
    for source, kind in [("VwapReversion", "MeanReverting"),
                         ("TrendPullback", "Trending")]:
        sub = trades[(trades["source"] == source) & (trades["entry_kind"] == kind)]
        if len(sub) < 8:
            continue
        cells.append((source, kind, sub))

    if not cells:
        return ""

    n_fields = len(REGIME_NUMERIC_FIELDS)
    fig, axes = plt.subplots(len(cells), n_fields,
                             figsize=(2.0 * n_fields, 3.0 * len(cells)),
                             squeeze=False)
    for row, (source, kind, sub) in enumerate(cells):
        for col, field in enumerate(REGIME_NUMERIC_FIELDS):
            ax = axes[row][col]
            col_name = f"entry_{field}"
            if col_name not in sub.columns or sub[col_name].nunique() < 4:
                ax.set_axis_off()
                continue
            try:
                q = pd.qcut(sub[col_name], 4, labels=["Q1", "Q2", "Q3", "Q4"], duplicates="drop")
            except ValueError:
                ax.set_axis_off()
                continue
            grouped = sub.groupby(q, observed=True)["r"].mean()
            ax.bar(range(len(grouped)), grouped.values,
                   color=["#377eb8" if v >= 0 else "#e41a1c" for v in grouped.values],
                   edgecolor="black")
            ax.set_xticks(range(len(grouped)))
            ax.set_xticklabels(grouped.index, fontsize=8)
            ax.axhline(0, color="grey", lw=0.5)
            ax.set_title(field, fontsize=9)
            if col == 0:
                ax.set_ylabel(f"{source[:4]}/{kind[:4]}\nmean R", fontsize=8)
    fig.suptitle("Mean R per entry-metric quartile (within each Source × Kind cell)\n"
                 "wide spread = metric separates winners; flat = noise",
                 fontsize=11)
    fig.tight_layout()
    return _save(fig, out, "regime_metric_quality")


def chart_mfe_vs_r(trades: pd.DataFrame, out: Path) -> str:
    fig, axes = plt.subplots(1, 2, figsize=(11, 4))
    for ax, src in zip(axes, ["VwapReversion", "TrendPullback"]):
        sub = trades[trades["source"] == src]
        if len(sub) == 0:
            ax.text(0.5, 0.5, f"no trades for {src}", ha="center", transform=ax.transAxes)
            continue
        winners = sub[sub["r"] > 0]
        losers  = sub[sub["r"] <= 0]
        ax.scatter(losers["mfe_r"].clip(-1, 5), losers["r"].clip(-3, 3),
                   c="#e41a1c", alpha=0.6, label=f"losers (n={len(losers)})", s=20)
        ax.scatter(winners["mfe_r"].clip(-1, 5), winners["r"].clip(-3, 3),
                   c="#4daf4a", alpha=0.6, label=f"winners (n={len(winners)})", s=20)
        # 45-degree "kept all of MFE" reference
        ax.plot([0, 3], [0, 3], color="grey", lw=0.5, ls="--")
        ax.axhline(0, color="grey", lw=0.5)
        ax.set_xlabel("MFE (R)")
        ax.set_ylabel("Final R")
        ax.set_title(f"{src} — final R vs MFE")
        ax.legend(loc="lower right", fontsize=8)
    fig.tight_layout()
    return _save(fig, out, "mfe_vs_r")


def chart_flip_rate(regime: pd.DataFrame, out: Path) -> Optional[str]:
    """Per pair: how many Kind changes per trading day. High = unstable classifier."""
    if "Kind" not in regime.columns or "Symbol" not in regime.columns:
        return None
    ts_col = regime.columns[0]
    r = regime.sort_values([ "Symbol", ts_col]).copy()
    r["flipped"] = r.groupby("Symbol")["Kind"].transform(lambda s: s != s.shift())
    r["day"] = pd.to_datetime(r[ts_col]).dt.date
    per_pair = (r.groupby(["Symbol", "day"])["flipped"].sum()
                  .reset_index()
                  .groupby("Symbol")["flipped"].mean()
                  .sort_values())
    fig, ax = plt.subplots(figsize=(8, 4))
    per_pair.plot(kind="barh", ax=ax, color="#377eb8", edgecolor="black")
    ax.set_xlabel("Avg Kind transitions per trading day")
    ax.set_title("Classifier stability per pair (lower = more stable)")
    return _save(fig, out, "flip_rate")


# ----------------------------------------------------------------------------
# Stats helpers
# ----------------------------------------------------------------------------

def perf_block(sub: pd.DataFrame) -> dict:
    if len(sub) == 0:
        return {"n": 0, "pf": float("nan"), "expect_R": float("nan"),
                "win_rate": float("nan"), "avg_R": float("nan"),
                "median_R": float("nan"), "avg_dur_min": float("nan")}
    wins = sub[sub["r"] > 0]["realized_pnl"]
    losses = sub[sub["r"] <= 0]["realized_pnl"]
    pf = wins.sum() / -losses.sum() if losses.sum() != 0 else float("inf")
    return {
        "n": len(sub),
        "pf": pf,
        "expect_R": sub["r"].mean(),
        "win_rate": (sub["r"] > 0).mean(),
        "avg_R": sub["r"].mean(),
        "median_R": sub["r"].median(),
        "avg_dur_min": sub["duration_min"].mean(),
    }


def df_to_markdown(df: pd.DataFrame) -> str:
    """Hand-rolled markdown table — avoids the tabulate dependency that
    pandas.DataFrame.pipe(df_to_markdown) pulls in. Index becomes the first column."""
    df = df.reset_index()
    headers = [str(c) for c in df.columns]
    lines = ["| " + " | ".join(headers) + " |",
             "|" + "|".join(["---"] * len(headers)) + "|"]
    for _, row in df.iterrows():
        cells = []
        for v in row.values:
            if isinstance(v, float):
                cells.append(f"{v:.3f}")
            else:
                cells.append(str(v))
        lines.append("| " + " | ".join(cells) + " |")
    return "\n".join(lines)


def fmt_perf_row(label: str, p: dict) -> str:
    return (f"| {label} | {p['n']} | {p['pf']:.2f} | {p['expect_R']:+.3f} | "
            f"{p['win_rate']*100:.0f}% | {p['median_R']:+.2f} | {p['avg_dur_min']:.0f} |")


# ----------------------------------------------------------------------------
# Report rendering
# ----------------------------------------------------------------------------

def render_report(data: RunData, out_dir: Path,
                  mr_below: float = 0.45, tr_above: float = 0.55) -> Path:
    charts_dir = out_dir / "charts"
    sections: list[str] = []

    sections.append(f"# Run analysis — `{data.stamp}`\n")
    sections.append(f"trades: **{len(data.trades)}** | "
                    f"window: {data.trades['entry_utc'].min()} → {data.trades['exit_utc'].max()}\n")

    # ---- 1. Performance, stratified ----
    sections.append("## 1. Performance (stratified)\n")
    hdr = "| cell | n | PF | E[R] | win% | median R | avg dur (min) |\n|---|---|---|---|---|---|---|"
    rows = [hdr, fmt_perf_row("ALL", perf_block(data.trades))]
    for src in ["VwapReversion", "TrendPullback"]:
        rows.append(fmt_perf_row(f"{src}", perf_block(data.trades[data.trades["source"] == src])))
    for src, kind in [("VwapReversion", "MeanReverting"), ("TrendPullback", "Trending")]:
        cell = data.trades[(data.trades["source"] == src) & (data.trades["entry_kind"] == kind)]
        rows.append(fmt_perf_row(f"{src} ∩ {kind}", perf_block(cell)))
    for kind in data.trades["entry_kind"].unique():
        if kind in ("MeanReverting", "Trending"):
            continue  # already covered above with source intersection
        cell = data.trades[data.trades["entry_kind"] == kind]
        rows.append(fmt_perf_row(f"entry_kind={kind}", perf_block(cell)))
    sections.append("\n".join(rows) + "\n")

    # Max drawdown — peak-to-trough on cumulative realized P&L (account ccy)
    # AND on cumulative R-multiples. Computed across the full trade stream;
    # not per-cell (per-cell DD with thin samples is noise).
    t_ord = data.trades.sort_values("exit_utc")
    cum_pnl = t_ord["realized_pnl"].cumsum()
    cum_r   = t_ord["r"].cumsum()
    dd_pnl, dd_pnl_pct = max_drawdown(cum_pnl)
    dd_r,   _          = max_drawdown(cum_r)
    pct_str = f" ({dd_pnl_pct*100:.1f}% of peak)" if not pd.isna(dd_pnl_pct) else ""
    sections.append(f"\n**Max drawdown** (peak-to-trough on cumulative series): "
                    f"P&L `{dd_pnl:,.0f}`{pct_str} · R `{dd_r:+.1f}R`\n")

    sections.append(f"![equity]({chart_equity_curve(data.trades, charts_dir)})\n")
    sections.append(f"![R-hist]({chart_r_histogram(data.trades, charts_dir)})\n")

    # ---- 2. Exit reason attribution ----
    sections.append("## 2. Exit reason\n")
    by_exit = (data.trades.groupby("exit_reason")
                          .agg(n=("r", "size"),
                               mean_R=("r", "mean"),
                               win_rate=("r", lambda s: (s > 0).mean()),
                               total_pnl=("realized_pnl", "sum"))
                          .round(3))
    sections.append(by_exit.pipe(df_to_markdown) + "\n")

    # ---- 3. Regime classifier quality ----
    # Superseded by tools/analyze_regime.py, which evaluates the classifier
    # against forward variance-ratio ground truth (decoupled from any alpha).
    # Run it via `python tools/analyze_regime.py` — output lands in
    # lean/reports/regime_H<H>/. The old per-snapshot stale-rate + Hurst
    # distribution charts that lived here had a column-case bug AND were
    # strictly weaker than the forward-VR test, so they're not regenerated.
    sections.append("## 3. Regime classifier\n")
    if data.regime is not None:
        n_snap = len(data.regime)
        stale_col = "is_stale" if "is_stale" in data.regime.columns else (
                    "IsStale"  if "IsStale"  in data.regime.columns else None)
        if stale_col:
            stale_pct = data.regime[stale_col].astype(float).mean() * 100
            sections.append(f"{n_snap:,} snapshots logged, **{stale_pct:.1f}% stale**.\n")
        else:
            sections.append(f"{n_snap:,} snapshots logged.\n")
    sections.append("_Detailed classifier evaluation lives in `tools/analyze_regime.py` "
                    "→ `lean/reports/regime_H20/report.md` (forward variance-ratio per "
                    "Kind label + per-feature importance, conditional and unconditional)._\n")

    # ---- 4. Regime-metric quality ----
    sections.append("## 4. Regime metric quality (within-cell signal)\n")
    sections.append(
        "For each (Source, Kind) cell that has ≥8 trades, the chart below "
        "bucket-sorts entries by the quartile of each regime field at entry and "
        "shows mean R per quartile. **Wide Q4 − Q1 spread = the field separates "
        "winners from losers within that cell** (worth keeping / tightening). "
        "Flat bars = the field is noise for that cell.\n")
    c = chart_regime_metric_quality(data.trades, charts_dir)
    if c:
        sections.append(f"![regime-quality]({c})\n")
    else:
        sections.append("_too few trades per cell to compute._\n")

    # ---- 5. Classifier-alpha link ----
    sections.append("## 5. Classifier ↔ alpha link\n")
    if data.audit is not None and "kind" in data.audit.columns.union(data.audit.columns):
        # the audit's notes column begins with "kind=<Kind>"; extract
        notes_col = "notes" if "notes" in data.audit.columns else data.audit.columns[-1]
        sized = data.audit[data.audit["kind"] == "sizing"] if "kind" in data.audit.columns else None
        # NOTE: the audit's "kind" COLUMN means decision-kind (sizing/veto/kill), not RegimeKind.
        # RegimeKind lives in the notes — parse it.
        sized_rows = data.audit[data.audit["kind"] == "sizing"].copy() if "kind" in data.audit.columns else pd.DataFrame()
        if not sized_rows.empty:
            sized_rows["regime_kind"] = sized_rows[notes_col].str.extract(r"kind=(\w+)")
            xtab = (sized_rows.groupby(["source", "regime_kind"]).size()
                              .unstack(fill_value=0))
            sections.append("**Sized insights by (Source × RegimeKind at gate-time):**\n")
            sections.append(xtab.pipe(df_to_markdown) + "\n")
            sections.append("Mutual exclusion holds if the off-diagonal cells are zero — "
                            "VwapReversion should only fire in MeanReverting, "
                            "TrendPullback only in Trending.\n")
    else:
        sections.append("_supervisor_audit_<stamp>.csv not found — section skipped._\n")

    # ---- 6. Trade management hints ----
    sections.append("## 6. Trade management hints\n")
    sections.append(
        "Scatter of final R vs MFE in R-units. Points well below the diagonal "
        "are trades that **gave back** favorable excursion before exiting — "
        "candidates for partial-take, breakeven shift, or trail rules.\n")
    sections.append(f"![mfe-vs-r]({chart_mfe_vs_r(data.trades, charts_dir)})\n")

    if len(data.trades) > 0:
        mfe_med_winners = data.trades.loc[data.trades["r"] > 0, "mfe_r"].median()
        mfe_med_losers  = data.trades.loc[data.trades["r"] <= 0, "mfe_r"].median()
        mae_med_winners = data.trades.loc[data.trades["r"] > 0, "mae_r"].median()
        mae_med_losers  = data.trades.loc[data.trades["r"] <= 0, "mae_r"].median()
        sections.append(f"- Median MFE: winners **+{mfe_med_winners:.2f}R**, "
                        f"losers **+{mfe_med_losers:.2f}R**\n")
        sections.append(f"- Median MAE: winners **{mae_med_winners:.2f}R**, "
                        f"losers **{mae_med_losers:.2f}R**\n")

    report_path = out_dir / "report.md"
    report_path.write_text("\n".join(sections), encoding="utf-8")
    return report_path


# ----------------------------------------------------------------------------
# main
# ----------------------------------------------------------------------------

def main() -> None:
    ap = argparse.ArgumentParser(description=__doc__)
    here = Path(__file__).resolve().parent.parent
    ap.add_argument("--storage", type=Path, default=here / "lean" / "storage",
                    help="LEAN storage dir (default: <repo>/lean/storage)")
    ap.add_argument("--reports", type=Path, default=here / "lean" / "reports",
                    help="Output dir for per-run reports")
    ap.add_argument("--stamp", type=str, default=None,
                    help="Run stamp (defaults to latest trade_journal_*.csv)")
    ap.add_argument("--mr-below", type=float, default=0.45,
                    help="HurstMeanRevertingBelow (RegimeConfig default 0.45)")
    ap.add_argument("--tr-above", type=float, default=0.55,
                    help="HurstTrendingAbove (RegimeConfig default 0.55)")
    args = ap.parse_args()

    data = resolve_run(args.storage, args.stamp)
    out_dir = args.reports / data.stamp
    report = render_report(data, out_dir, mr_below=args.mr_below, tr_above=args.tr_above)
    print(f"Wrote {report}")
    print(f"Charts: {out_dir / 'charts'}")


if __name__ == "__main__":
    main()
