#!/usr/bin/env python3
"""
Download daily close values of a global volatility index from Yahoo Finance and write
them as CSV at lean/data/alternative/global_vol/<symbol>_daily.csv.

Default: ^VIX (CBOE S&P 500 Volatility Index) — used by the regime classifier as a
"global vol environment" proxy. EVZ (the FX-specific equivalent) was discontinued by
CBOE on 2025-03-05; VIX is the realistic free substitute and is highly correlated with
FX vol during risk-off episodes. See ARCHITECTURE.md.

Usage:
    python tools/fetch_global_vol.py --years 10
    python tools/fetch_global_vol.py --symbol "^GVZ" --years 5
"""

import argparse
import csv
import json
import sys
import urllib.parse
import urllib.request
from datetime import datetime, timedelta, timezone
from pathlib import Path


def fetch_history(symbol: str, period1: int, period2: int) -> list[tuple[str, float]]:
    sym_enc = urllib.parse.quote(symbol, safe="")
    url = (f"https://query1.finance.yahoo.com/v8/finance/chart/{sym_enc}"
           f"?period1={period1}&period2={period2}&interval=1d")
    req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
    with urllib.request.urlopen(req, timeout=30) as r:
        body = json.loads(r.read())
    result = body["chart"]["result"][0]
    timestamps = result.get("timestamp", [])
    closes = result["indicators"]["quote"][0]["close"]
    rows = []
    for ts, close in zip(timestamps, closes):
        if close is None:
            continue
        rows.append((
            datetime.fromtimestamp(ts, tz=timezone.utc).strftime("%Y-%m-%d"),
            float(close),
        ))
    return rows


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--symbol", default="^VIX",
                    help="Yahoo ticker (default: ^VIX). Examples: ^VIX, ^GVZ, ^OVX")
    ap.add_argument("--years", type=int, default=10,
                    help="how many years of history to pull (default 10)")
    ap.add_argument("--out", default=None,
                    help="output path; defaults to lean/data/alternative/global_vol/<sym>_daily.csv")
    args = ap.parse_args()

    script_dir = Path(__file__).resolve().parent
    lean_root = script_dir.parent
    sym_clean = args.symbol.lstrip("^").lower()
    out_path = Path(args.out) if args.out else (
        lean_root / "data" / "alternative" / "global_vol" / f"{sym_clean}_daily.csv"
    )

    now = datetime.now(timezone.utc)
    end = int(now.timestamp())
    start = int((now - timedelta(days=args.years * 365 + 7)).timestamp())

    print(f"Fetching {args.symbol} {args.years}y history -> {out_path}")
    rows = fetch_history(args.symbol, start, end)
    if not rows:
        sys.exit(f"ERROR: {args.symbol} response had no data points (Yahoo may have changed the symbol)")

    out_path.parent.mkdir(parents=True, exist_ok=True)
    with open(out_path, "w", newline="") as f:
        w = csv.writer(f, lineterminator="\n")
        w.writerow(["date_utc", "close"])
        for d, close in rows:
            w.writerow([d, f"{close:.4f}"])

    closes = [c for _, c in rows]
    print(f"Wrote {len(rows)} rows. Range: {rows[0][0]} .. {rows[-1][0]}")
    print(f"{args.symbol} range: {min(closes):.2f} .. {max(closes):.2f}  mean={sum(closes)/len(closes):.2f}")


if __name__ == "__main__":
    main()
