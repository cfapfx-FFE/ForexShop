"""
analyze_regime.py — standalone classifier evaluator.

Decoupled from any alpha. Asks one question: do the Kind labels emitted by
RegimeService statistically separate forward price behavior?

Method: Lo-MacKinlay variance ratio test on forward H bars (M15).
  VR(H) = var(r_H) / (H * var(r_1))
where r_k = k-period log return.
  VR < 1  -> mean-reverting (negative autocorrelation)
  VR ≈ 1  -> random walk
  VR > 1  -> trending (positive autocorrelation)

If the classifier's labels are meaningful, Kind=MeanReverting rows should
show median VR below 1, Kind=Trending rows above 1, and Choppy/Unknown
near 1. Distributions that overlap = labels are noise.

No look-ahead. Forward window starts at the bar AFTER the snapshot's AsOf
(which is the bar end-time of the bar that fed all input indicators).

Usage:
  python tools/analyze_regime.py
  python tools/analyze_regime.py --forward 20 --pairs EURUSD,USDJPY
"""
from __future__ import annotations

import argparse
import io
import sys
import zipfile
from dataclasses import dataclass
from pathlib import Path

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np
import pandas as pd

REPO = Path(__file__).resolve().parent.parent
DATA_ROOT = REPO / "lean" / "data" / "forex" / "oanda" / "minute"
STORAGE = REPO / "lean" / "storage"
REPORTS = REPO / "lean" / "reports"


# ---------------------------------------------------------------------------
# OANDA quote-zip loader → M15 mid-close series
# ---------------------------------------------------------------------------
# LEAN forex minute quote CSV (no header):
#   ms_from_midnight, bidopen, bidhigh, bidlow, bidclose,
#                     askopen, askhigh, asklow, askclose
# One zip per UTC trading day, named YYYYMMDD_quote.zip, file inside same.

QUOTE_COLS = [
    "ms", "bidopen", "bidhigh", "bidlow", "bidclose", "bidvol",
    "askopen", "askhigh", "asklow", "askclose", "askvol",
]


def load_m1_closes(pair_lower: str, start: pd.Timestamp, end: pd.Timestamp) -> pd.Series:
    """Concat all per-day zips for `pair` in [start, end], return M1 mid-close
    series indexed by UTC bar END-time (LEAN convention: time field is bar OPEN,
    so end = open + 1min)."""
    pair_dir = DATA_ROOT / pair_lower
    if not pair_dir.is_dir():
        raise FileNotFoundError(f"No OANDA data dir for {pair_lower}: {pair_dir}")

    days = pd.date_range(start.normalize(), end.normalize(), freq="D", tz="UTC")
    parts: list[pd.DataFrame] = []
    for day in days:
        zpath = pair_dir / f"{day.strftime('%Y%m%d')}_quote.zip"
        if not zpath.is_file():
            continue  # weekends / missing days are normal
        with zipfile.ZipFile(zpath) as zf:
            inner = zf.namelist()[0]
            with zf.open(inner) as fh:
                raw = pd.read_csv(io.BytesIO(fh.read()), header=None, names=QUOTE_COLS)
        raw["t_open"] = day + pd.to_timedelta(raw["ms"], unit="ms")
        # Variance-ratio analysis is scale-invariant — no need to undo any
        # LEAN price scaling. Use raw bid/ask close mid.
        raw["mid_close"] = (raw["bidclose"] + raw["askclose"]) / 2.0
        parts.append(raw[["t_open", "mid_close"]])

    if not parts:
        return pd.Series(dtype="float64", name=pair_lower)

    df = pd.concat(parts, ignore_index=True)
    df["t_end"] = df["t_open"] + pd.Timedelta(minutes=1)
    s = pd.Series(df["mid_close"].values, index=df["t_end"], name=pair_lower)
    # t_open inherits UTC from the day range, so t_end is already tz-aware.
    return s.sort_index()


def downsample_to_m15(m1: pd.Series) -> pd.Series:
    """M15 close = M1 close at each 15-minute boundary. AsOf in regime_log
    is the M15 bar END-time (e.g. 00:15:00, 00:30:00) so we resample 'right'
    to match: each M15 bin labeled by its right edge contains the M1 closes
    from (edge-15min, edge]; the last value in that bin is the M15 close."""
    return m1.resample("15min", label="right", closed="right").last().dropna()


# ---------------------------------------------------------------------------
# Variance-ratio (Lo-MacKinlay style; no overlap, simple form)
# ---------------------------------------------------------------------------
def forward_variance_ratio(m15: pd.Series, anchor: pd.Timestamp, H: int) -> float | None:
    """Compute VR(H) over the H M15 bars STRICTLY AFTER `anchor`.

    anchor = RegimeSnapshot.AsOf (bar end-time the snapshot was built on).
    We want forward bars > anchor (no overlap with what fed the classifier).
    Need H+1 close prices to form H 1-period log returns.

    Returns None if not enough forward bars or zero variance.
    """
    # Take H+1 closes starting at the first index strictly > anchor.
    fwd = m15[m15.index > anchor].head(H + 1)
    if len(fwd) < H + 1:
        return None
    p = fwd.values.astype("float64")
    r1 = np.diff(np.log(p))                # H one-period returns
    rH = np.log(p[-1]) - np.log(p[0])      # single H-period return
    v1 = r1.var(ddof=1)
    if v1 <= 0 or not np.isfinite(v1):
        return None
    return float((rH * rH) / (H * v1))


# ---------------------------------------------------------------------------
# Main driver
# ---------------------------------------------------------------------------
def run(forward_H: int, pairs_filter: set[str] | None, regime_csv: Path,
        out_dir: Path) -> None:
    print(f"Loading {regime_csv}")
    rl = pd.read_csv(regime_csv)
    if "kind" not in rl.columns:
        sys.exit("regime_log.csv has no 'kind' column. Re-run the backtest after "
                 "adding `kind` to RegimeCsvExporter.")
    rl["as_of"] = pd.to_datetime(rl["as_of_utc"], utc=True)
    if pairs_filter:
        rl = rl[rl["symbol"].isin(pairs_filter)]
    # Drop stale rows: classifier explicitly says these are not trustworthy.
    rl_clean = rl[rl["is_stale"] == 0].copy()
    print(f"  rows: {len(rl)} ({len(rl_clean)} non-stale)")

    out_dir.mkdir(parents=True, exist_ok=True)
    chart_dir = out_dir / "charts"
    chart_dir.mkdir(exist_ok=True)

    summary_rows: list[dict] = []
    pair_to_vrs: dict[str, dict[str, np.ndarray]] = {}
    all_valid: list[pd.DataFrame] = []  # for cross-pair pooled feature analysis

    for sym, sub in rl_clean.groupby("symbol"):
        pair_lower = sym.lower()
        t0, t1 = sub["as_of"].min(), sub["as_of"].max() + pd.Timedelta(minutes=15 * (forward_H + 2))
        print(f"\n[{sym}] loading M1 quotes {t0} - {t1}")
        try:
            m1 = load_m1_closes(pair_lower, t0, t1)
        except FileNotFoundError as e:
            print(f"  skip: {e}")
            continue
        if m1.empty:
            print("  skip: no M1 data found")
            continue
        m15 = downsample_to_m15(m1)
        print(f"  M1 bars: {len(m1)}, M15 bars: {len(m15)}")

        # Compute forward VR per regime row.
        vrs = sub["as_of"].apply(lambda t: forward_variance_ratio(m15, t, forward_H))
        sub = sub.assign(vr=vrs)
        valid = sub.dropna(subset=["vr"])
        print(f"  valid forward windows: {len(valid)}/{len(sub)}")
        all_valid.append(valid)

        # Per-Kind aggregation.
        by_kind: dict[str, np.ndarray] = {}
        for kind, k_sub in valid.groupby("kind"):
            arr = k_sub["vr"].values
            by_kind[kind] = arr
            summary_rows.append({
                "symbol": sym,
                "kind": kind,
                "n": int(len(arr)),
                "median_VR": float(np.median(arr)) if len(arr) else float("nan"),
                "mean_VR":   float(np.mean(arr))   if len(arr) else float("nan"),
                "frac_VR_lt_1": float((arr < 1).mean()) if len(arr) else float("nan"),
            })
        pair_to_vrs[sym] = by_kind

    # ---- summary ----------------------------------------------------------
    summary = pd.DataFrame(summary_rows).sort_values(["symbol", "kind"])

    # ---- charts: per-pair boxplot of forward VR by Kind -------------------
    pairs = sorted(pair_to_vrs)
    if pairs:
        cols = min(3, len(pairs))
        rows = (len(pairs) + cols - 1) // cols
        fig, axes = plt.subplots(rows, cols, figsize=(4.5 * cols, 3.5 * rows), squeeze=False)
        kind_order = ["MeanReverting", "Choppy", "Trending", "Unknown"]
        colors = {"MeanReverting": "#3a86ff", "Choppy": "#aaaaaa",
                  "Trending": "#fb5607", "Unknown": "#dddddd"}
        for i, sym in enumerate(pairs):
            ax = axes[i // cols][i % cols]
            data, labels, box_colors = [], [], []
            for k in kind_order:
                arr = pair_to_vrs[sym].get(k)
                if arr is None or len(arr) == 0:
                    continue
                # Clip extreme outliers for visualization only.
                data.append(np.clip(arr, 0, 5))
                labels.append(f"{k}\n(n={len(arr)})")
                box_colors.append(colors[k])
            if not data:
                ax.set_title(f"{sym} — no data")
                ax.set_axis_off()
                continue
            bp = ax.boxplot(data, labels=labels, patch_artist=True, showfliers=False,
                            medianprops=dict(color="black", linewidth=1.5))
            for patch, c in zip(bp["boxes"], box_colors):
                patch.set_facecolor(c)
                patch.set_alpha(0.7)
            ax.axhline(1.0, color="red", linestyle="--", linewidth=0.8, alpha=0.7)
            ax.set_title(sym)
            ax.set_ylabel("Forward VR")
            ax.set_ylim(0, 3)
        # Hide unused axes
        for j in range(len(pairs), rows * cols):
            axes[j // cols][j % cols].set_axis_off()
        fig.suptitle(f"Forward variance ratio per Kind label (H={forward_H} M15 bars)\n"
                     f"VR<1: mean-reverting · VR=1: random walk · VR>1: trending  (red line = 1.0)",
                     fontsize=10)
        fig.tight_layout()
        chart_path = chart_dir / "forward_vr_by_kind.png"
        fig.savefig(chart_path, dpi=110)
        plt.close(fig)
        print(f"\nChart: {chart_path}")

    # ---- per-feature forward-VR analysis (pooled across pairs) ------------
    # Per-pair signal proved consistent in the Kind summary, so we pool here
    # to maximize bin sample sizes. Goal: for each continuous input metric,
    # bin into quintiles (Q1-Q5) by value, then measure median forward-VR
    # per quintile. A metric that SEPARATES forward behavior shows monotone
    # or otherwise spread bin medians; a metric that's noise shows ~flat bins.
    FEATURES = [
        "atr_pct", "vol_of_vol", "hurst", "adx", "lag1_ac", "kurtosis",
        "range_exp", "dxy_corr_abs", "spread_pct", "tick_vol_pct", "ofi_pct",
    ]
    feat_summary = pd.DataFrame()
    feature_chart_path = None
    rank_chart_path = None
    if all_valid:
        pooled = pd.concat(all_valid, ignore_index=True)
        feat_rows = []
        bin_medians: dict[str, list[float]] = {}
        for feat in FEATURES:
            if feat not in pooled.columns:
                continue
            vals = pd.to_numeric(pooled[feat], errors="coerce")
            mask = vals.notna() & np.isfinite(vals)
            if mask.sum() < 5 * 50:
                continue
            # Quintile binning — handle duplicate-edge gracefully (qcut with duplicates="drop").
            try:
                bins = pd.qcut(vals[mask], q=5, labels=False, duplicates="drop")
            except ValueError:
                continue
            sub_vr = pooled.loc[mask, "vr"].values
            medians_by_q = []
            for q in range(5):
                in_q = (bins == q).values
                if in_q.sum() < 20:
                    medians_by_q.append(float("nan"))
                    continue
                medians_by_q.append(float(np.median(sub_vr[in_q])))
            bin_medians[feat] = medians_by_q
            valid_medians = [m for m in medians_by_q if not np.isnan(m)]
            spread = (max(valid_medians) - min(valid_medians)) if valid_medians else float("nan")
            feat_rows.append({
                "feature": feat,
                "Q1_med_VR": medians_by_q[0],
                "Q3_med_VR": medians_by_q[2] if len(medians_by_q) > 2 else float("nan"),
                "Q5_med_VR": medians_by_q[-1],
                "abs_spread": spread,
            })
        feat_summary = (
            pd.DataFrame(feat_rows).sort_values("abs_spread", ascending=False).reset_index(drop=True)
        )

        # --- ranked feature-importance bar chart ---
        if not feat_summary.empty:
            fig, ax = plt.subplots(figsize=(8, max(3, 0.35 * len(feat_summary))))
            ax.barh(feat_summary["feature"], feat_summary["abs_spread"],
                    color="#3a86ff", alpha=0.8)
            ax.invert_yaxis()
            ax.set_xlabel("|max(median VR per quintile) - min(median VR per quintile)|")
            ax.set_title("Feature importance: forward-VR spread across quintiles "
                         "(higher = more discriminating)")
            fig.tight_layout()
            rank_chart_path = chart_dir / "feature_importance.png"
            fig.savefig(rank_chart_path, dpi=110)
            plt.close(fig)
            print(f"Chart: {rank_chart_path}")

        # --- per-feature small-multiples: Q1..Q5 median VR ---
        if bin_medians:
            n = len(bin_medians)
            cols = min(4, n)
            rows = (n + cols - 1) // cols
            fig, axes = plt.subplots(rows, cols, figsize=(3.2 * cols, 2.5 * rows), squeeze=False)
            for i, (feat, meds) in enumerate(bin_medians.items()):
                ax = axes[i // cols][i % cols]
                bar_colors = ["#3a86ff" if (not np.isnan(m) and m < 1) else "#fb5607"
                              for m in meds]
                ax.bar([f"Q{j+1}" for j in range(len(meds))], meds, color=bar_colors, alpha=0.8)
                ax.axhline(1.0, color="red", linestyle="--", linewidth=0.8, alpha=0.6)
                ax.set_title(feat, fontsize=9)
                ax.set_ylim(0, max(1.5, np.nanmax(meds) * 1.1 if meds else 1.5))
                ax.tick_params(labelsize=8)
            for j in range(n, rows * cols):
                axes[j // cols][j % cols].set_axis_off()
            fig.suptitle(f"Median forward VR per input-metric quintile  "
                         f"(H={forward_H} M15 bars, all pairs pooled)\n"
                         f"Blue bar = quintile is mean-reverting forward; orange = trending; "
                         f"flat across Q1..Q5 = metric carries no forward signal",
                         fontsize=10)
            fig.tight_layout()
            feature_chart_path = chart_dir / "feature_quintile_vr.png"
            fig.savefig(feature_chart_path, dpi=110)
            plt.close(fig)
            print(f"Chart: {feature_chart_path}")

    # ---- CONDITIONAL per-feature analysis (within each Kind bucket) -------
    # Question: now that the unconditional importance is known, are there
    # features that — while flat globally — discriminate forward behavior
    # WITHIN a single Kind bucket? Such a feature would be a candidate for
    # a second filter that sharpens that label's purity. Example: within
    # MR rows, does low-ADX further purify (does MR ∩ low-ADX have higher
    # frac VR<1 than MR alone)?
    cond_chart_path = None
    cond_summary = pd.DataFrame()
    if all_valid:
        pooled = pd.concat(all_valid, ignore_index=True)
        cond_rows = []
        per_kind_bin_medians: dict[str, dict[str, list[float]]] = {}
        for kind, k_sub in pooled.groupby("kind"):
            if kind not in ("MeanReverting", "Trending", "Choppy"):
                continue
            if len(k_sub) < 5 * 50:
                continue
            per_kind_bin_medians[kind] = {}
            baseline_purity = (
                float((k_sub["vr"] < 1).mean()) if kind == "MeanReverting"
                else float((k_sub["vr"] > 1).mean())  # for Trending and Choppy
            )
            for feat in FEATURES:
                if feat not in k_sub.columns:
                    continue
                vals = pd.to_numeric(k_sub[feat], errors="coerce")
                mask = vals.notna() & np.isfinite(vals)
                if mask.sum() < 5 * 30:
                    continue
                try:
                    bins = pd.qcut(vals[mask], q=5, labels=False, duplicates="drop")
                except ValueError:
                    continue
                sub_vr = k_sub.loc[mask, "vr"].values
                medians = []
                # Also compute the per-quintile purity in the SAME direction
                # this Kind cares about (frac VR<1 for MR, frac VR>1 for Trending/Choppy).
                purities = []
                for q in range(5):
                    in_q = (bins == q).values
                    if in_q.sum() < 20:
                        medians.append(float("nan"))
                        purities.append(float("nan"))
                        continue
                    medians.append(float(np.median(sub_vr[in_q])))
                    if kind == "MeanReverting":
                        purities.append(float((sub_vr[in_q] < 1).mean()))
                    else:
                        purities.append(float((sub_vr[in_q] > 1).mean()))
                per_kind_bin_medians[kind][feat] = medians
                valid_meds = [m for m in medians if not np.isnan(m)]
                valid_pur = [p for p in purities if not np.isnan(p)]
                spread_med = (max(valid_meds) - min(valid_meds)) if valid_meds else float("nan")
                # Best-quintile purity uplift = max(quintile purity) - baseline purity.
                # A positive uplift means filtering on that quintile would purify the label.
                best_purity = max(valid_pur) if valid_pur else float("nan")
                best_q_idx = int(np.nanargmax(purities)) if valid_pur else -1
                cond_rows.append({
                    "kind": kind,
                    "feature": feat,
                    "baseline_purity": baseline_purity,
                    "best_q": f"Q{best_q_idx+1}" if best_q_idx >= 0 else "",
                    "best_q_purity": best_purity,
                    "uplift_pp": (best_purity - baseline_purity) * 100
                                 if not np.isnan(best_purity) else float("nan"),
                    "abs_spread_VR": spread_med,
                })
        cond_summary = (
            pd.DataFrame(cond_rows)
              .sort_values(["kind", "uplift_pp"], ascending=[True, False])
              .reset_index(drop=True)
        )

        # --- conditional small-multiples: per (Kind, feature) Q1..Q5 medians ---
        if per_kind_bin_medians:
            kinds_present = list(per_kind_bin_medians.keys())
            features_with_data = sorted({f for d in per_kind_bin_medians.values() for f in d})
            n_kinds = len(kinds_present)
            n_feats = len(features_with_data)
            fig, axes = plt.subplots(n_kinds, n_feats,
                                     figsize=(2.2 * n_feats, 2.0 * n_kinds),
                                     squeeze=False)
            for i, kind in enumerate(kinds_present):
                for j, feat in enumerate(features_with_data):
                    ax = axes[i][j]
                    meds = per_kind_bin_medians[kind].get(feat)
                    if meds is None:
                        ax.set_axis_off()
                        continue
                    bar_colors = ["#3a86ff" if (not np.isnan(m) and m < 1) else "#fb5607"
                                  for m in meds]
                    ax.bar([f"Q{k+1}" for k in range(len(meds))], meds,
                           color=bar_colors, alpha=0.8)
                    ax.axhline(1.0, color="red", linestyle="--", linewidth=0.7, alpha=0.6)
                    ax.set_ylim(0, max(1.6, np.nanmax(meds) * 1.1 if meds else 1.6))
                    ax.tick_params(labelsize=7)
                    if i == 0:
                        ax.set_title(feat, fontsize=8)
                    if j == 0:
                        ax.set_ylabel(kind, fontsize=9)
            fig.suptitle(
                f"Conditional median forward VR per feature quintile, within Kind bucket "
                f"(H={forward_H}, pooled)\n"
                f"Within a row, look for features whose bars SPREAD vertically — those "
                f"are candidates for a within-Kind sub-gate.",
                fontsize=10)
            fig.tight_layout()
            cond_chart_path = chart_dir / "conditional_feature_quintile_vr.png"
            fig.savefig(cond_chart_path, dpi=110)
            plt.close(fig)
            print(f"Chart: {cond_chart_path}")

    # ---- markdown report --------------------------------------------------
    md = [
        f"# Regime classifier — forward variance ratio (H={forward_H} M15 bars)\n",
        "Per-row test: for every `(symbol, as_of)` row in `regime_log.csv`, "
        "compute the variance ratio over the next H M15 bars and group by the "
        "Kind the classifier assigned. **If labels are informative**:\n",
        "- Kind=MeanReverting → median VR meaningfully **< 1**\n",
        "- Kind=Trending → median VR meaningfully **> 1**\n",
        "- Kind=Choppy / Unknown → near 1 (random walk)\n",
        "- Wide overlap between Kind distributions → label is noise.\n",
        "\nForward window starts at the bar **after** `as_of` (the input-bar end-time), "
        "so the test is leak-free relative to what the classifier saw.\n",
        "\n## 1. Forward VR by Kind label\n",
        df_to_markdown(summary),
        "\n![forward-vr-by-kind](charts/forward_vr_by_kind.png)\n",
        "\n## 2. Per-feature forward-VR signal (pooled across pairs)\n",
        "For each continuous input metric, rows are binned into quintiles by value "
        "and median forward VR computed per quintile. **A metric that carries "
        "forward-predictive signal will show spread across Q1..Q5 medians**; a noisy "
        "metric will show flat bars. The 'abs_spread' column is "
        "`max(Q*medVR) - min(Q*medVR)` — a single-number proxy for how much the "
        "metric moves the forward-VR distribution.\n",
        "\n### Ranked by spread (most discriminating first)\n",
        df_to_markdown(feat_summary) if not feat_summary.empty else "_(no features)_\n",
        "\n![feature-importance](charts/feature_importance.png)\n"
            if rank_chart_path else "",
        "\n### Per-quintile median VR\n",
        "Bar color: blue = quintile is mean-reverting forward (VR<1); "
        "orange = trending forward (VR>1). Red dashed line = random-walk reference (VR=1).\n",
        "\n![feature-quintile-vr](charts/feature_quintile_vr.png)\n"
            if feature_chart_path else "",
        "\n## 3. Conditional feature importance — within each Kind bucket\n",
        "Same Q1-Q5 quintile sort, but applied SEPARATELY within each Kind bucket. "
        "Question being asked: given a row is already labeled `K`, does any input "
        "metric further separate the windows that genuinely behave like `K` forward "
        "from those that don't? `baseline_purity` is the frac of rows in this Kind "
        "with the 'right-direction' forward VR (VR<1 for MeanReverting; VR>1 for "
        "Trending and Choppy). `best_q_purity` is the best single-quintile purity "
        "achievable by filtering on that feature; `uplift_pp` is the percentage-point "
        "improvement over baseline. A feature with `uplift_pp` > ~5 is a serious "
        "candidate for a within-Kind sub-gate.\n",
        df_to_markdown(cond_summary) if not cond_summary.empty else "_(no data)_\n",
        "\n![conditional-feature-quintile-vr](charts/conditional_feature_quintile_vr.png)\n"
            if cond_chart_path else "",
    ]
    report_path = out_dir / "report.md"
    report_path.write_text("".join(md), encoding="utf-8")
    print(f"Report: {report_path}")


def df_to_markdown(df: pd.DataFrame) -> str:
    if df.empty:
        return "_(empty)_\n"
    cols = list(df.columns)
    head = "| " + " | ".join(cols) + " |"
    sep  = "|" + "|".join("---" for _ in cols) + "|"
    rows = []
    for _, r in df.iterrows():
        rows.append("| " + " | ".join(
            f"{v:.3f}" if isinstance(v, float) else str(v) for v in r.values
        ) + " |")
    return "\n".join([head, sep, *rows]) + "\n"


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--forward", type=int, default=20,
                    help="Forward horizon in M15 bars (default 20 = 5h)")
    ap.add_argument("--pairs", type=str, default=None,
                    help="Comma-separated symbols filter, e.g. EURUSD,USDJPY")
    ap.add_argument("--regime-csv", type=Path,
                    default=STORAGE / "regime_log.csv")
    ap.add_argument("--out", type=Path, default=None,
                    help="Output dir (default lean/reports/regime_<H>/)")
    args = ap.parse_args()

    pairs = set(p.strip().upper() for p in args.pairs.split(",")) if args.pairs else None
    out = args.out or REPORTS / f"regime_H{args.forward}"
    run(args.forward, pairs, args.regime_csv, out)


if __name__ == "__main__":
    main()
