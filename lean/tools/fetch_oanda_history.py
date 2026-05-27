#!/usr/bin/env python3
"""
Download M1 bid+ask quote bars from OANDA Practice and write them to LEAN's
on-disk format at lean/data/forex/oanda/minute/<pair_lower>/<yyyymmdd>_quote.zip.

Reads the OANDA token from lean/lean.json (`oanda-access-token`). Skips dates
that already have a zip on disk, so re-runs are cheap.

Usage (from the lean/ directory):
    python tools/fetch_oanda_history.py --start 2025-10-01 --end 2026-04-01

Optional flags:
    --pairs EURUSD,GBPUSD,...   (default: the 9 pairs the regime classifier needs)
    --env practice|live          (default: practice)
    --dry-run                    (list what would be downloaded; do nothing)
"""

import argparse
import csv
import io
import json
import os
import sys
import time
import zipfile
from datetime import datetime, timedelta, timezone
from pathlib import Path

import urllib.request
import urllib.error
import urllib.parse


# ---- defaults --------------------------------------------------------------

DEFAULT_PAIRS = [
    "EURUSD", "GBPUSD", "AUDUSD", "USDJPY", "USDCHF",
    "EURGBP", "EURJPY", "USDCAD", "USDSEK",
]

API_HOSTS = {
    "practice": "https://api-fxpractice.oanda.com",
    "live":     "https://api-fxtrade.oanda.com",
}

# OANDA returns max 5000 candles per request; one UTC day of M1 = 1440. Comfortable.
CANDLES_PER_REQUEST = 5000


def lean_to_oanda(pair: str) -> str:
    """EURUSD -> EUR_USD."""
    return f"{pair[:3]}_{pair[3:]}".upper()


def load_token(lean_root: Path, env: str) -> str:
    cfg = json.loads((lean_root / "lean.json").read_text())
    token = cfg.get("oanda-access-token", "").strip()
    if not token:
        sys.exit(
            "ERROR: oanda-access-token is empty in lean.json.\n"
            "  1. Sign up for a free practice account at https://www.oanda.com/account/signup-practice\n"
            "  2. Generate a personal access token in the OANDA account portal.\n"
            "  3. Paste it into lean.json under \"oanda-access-token\"."
        )
    return token


def fetch_one_day(host: str, token: str, instrument: str, day: datetime) -> list[dict]:
    """Fetch one UTC day of M1 bid+ask candles. Returns OANDA's raw `candles` list."""
    from_iso = day.strftime("%Y-%m-%dT00:00:00Z")
    to_iso = (day + timedelta(days=1)).strftime("%Y-%m-%dT00:00:00Z")
    qs = urllib.parse.urlencode({
        "price": "BA",
        "granularity": "M1",
        "from": from_iso,
        "to": to_iso,
    })
    url = f"{host}/v3/instruments/{instrument}/candles?{qs}"
    req = urllib.request.Request(url, headers={
        "Authorization": f"Bearer {token}",
        "Accept-Datetime-Format": "RFC3339",
    })
    with urllib.request.urlopen(req, timeout=30) as resp:
        body = resp.read()
    payload = json.loads(body)
    return payload.get("candles", [])


def candles_to_csv_rows(candles: list[dict], day: datetime) -> tuple[list[list], list[list]]:
    """Convert OANDA candles -> (LEAN forex-quote rows, tick-volume sidecar rows).

    LEAN quote row format (11 columns):
        ms_since_midnight, bid_o, bid_h, bid_l, bid_c, bid_size,
                           ask_o, ask_h, ask_l, ask_c, ask_size
    Volume sidecar row format (2 columns):
        ms_since_midnight, tick_volume
    OANDA's `complete` flag is False for the rolling current candle -- we skip those.
    """
    day_start = day.replace(hour=0, minute=0, second=0, microsecond=0, tzinfo=timezone.utc)
    quote_rows, vol_rows = [], []
    for c in candles:
        if not c.get("complete", False):
            continue
        t = datetime.strptime(c["time"][:19], "%Y-%m-%dT%H:%M:%S").replace(tzinfo=timezone.utc)
        ms = int((t - day_start).total_seconds() * 1000)
        b, a = c["bid"], c["ask"]
        quote_rows.append([
            ms,
            b["o"], b["h"], b["l"], b["c"], 0,
            a["o"], a["h"], a["l"], a["c"], 0,
        ])
        vol_rows.append([ms, c.get("volume", 0)])
    return quote_rows, vol_rows


def write_zip(out_dir: Path, day: datetime, pair: str, rows: list[list]) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    yyyymmdd = day.strftime("%Y%m%d")
    pair_lc = pair.lower()
    zip_path = out_dir / f"{yyyymmdd}_quote.zip"
    csv_name = f"{yyyymmdd}_{pair_lc}_minute_quote.csv"

    buf = io.StringIO()
    writer = csv.writer(buf, lineterminator="\n")
    writer.writerows(rows)

    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr(csv_name, buf.getvalue())


def write_volume_sidecar(volume_root: Path, day: datetime, pair: str, rows: list[list]) -> None:
    """Write one ms,volume CSV per (pair, day). Plain CSV (no zip) — small enough."""
    out_dir = volume_root / pair.lower()
    out_dir.mkdir(parents=True, exist_ok=True)
    yyyymmdd = day.strftime("%Y%m%d")
    out_path = out_dir / f"{yyyymmdd}.csv"
    with open(out_path, "w", newline="") as f:
        w = csv.writer(f, lineterminator="\n")
        w.writerows(rows)


def daterange(start: datetime, end: datetime):
    """Yield each UTC date from start (inclusive) to end (exclusive), skipping Sat+Sun."""
    d = start
    while d < end:
        if d.weekday() < 5:   # Mon–Fri
            yield d
        d += timedelta(days=1)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--start", required=True, help="YYYY-MM-DD inclusive")
    ap.add_argument("--end",   required=True, help="YYYY-MM-DD exclusive")
    ap.add_argument("--pairs", default=",".join(DEFAULT_PAIRS))
    ap.add_argument("--env",   default="practice", choices=list(API_HOSTS.keys()))
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--sleep-ms", type=int, default=120,
                    help="delay between requests to stay under OANDA's 30 req/s limit")
    args = ap.parse_args()

    # Resolve lean root: this script lives at lean/tools/, so lean/ is parent of script dir.
    script_dir = Path(__file__).resolve().parent
    lean_root = script_dir.parent
    data_root   = lean_root / "data" / "forex" / "oanda" / "minute"
    volume_root = lean_root / "data" / "forex" / "oanda" / "minute_volume"

    start = datetime.strptime(args.start, "%Y-%m-%d").replace(tzinfo=timezone.utc)
    end   = datetime.strptime(args.end,   "%Y-%m-%d").replace(tzinfo=timezone.utc)
    pairs = [p.strip().upper() for p in args.pairs.split(",") if p.strip()]
    host  = API_HOSTS[args.env]

    token = "DRYRUN" if args.dry_run else load_token(lean_root, args.env)

    total_days = sum(1 for _ in daterange(start, end))
    print(f"Fetching {len(pairs)} pairs x {total_days} weekdays "
          f"= {len(pairs) * total_days} day-files -> {data_root}")
    print(f"Window: {args.start} (inclusive) -> {args.end} (exclusive)  Env: {args.env}")

    fetched = skipped = empty = errors = 0
    for pair in pairs:
        instrument = lean_to_oanda(pair)
        out_dir = data_root / pair.lower()
        vol_dir = volume_root / pair.lower()
        for day in daterange(start, end):
            yyyymmdd = day.strftime("%Y%m%d")
            zip_path = out_dir / f"{yyyymmdd}_quote.zip"
            vol_path = vol_dir / f"{yyyymmdd}.csv"
            # Skip only when BOTH artifacts already exist; otherwise re-fetch to backfill
            # the missing one (cheap relative to discarding the response).
            if zip_path.exists() and vol_path.exists():
                skipped += 1
                continue
            if args.dry_run:
                print(f"  [DRY] would fetch {pair} {yyyymmdd}")
                fetched += 1
                continue
            try:
                candles = fetch_one_day(host, token, instrument, day)
                quote_rows, vol_rows = candles_to_csv_rows(candles, day)
                if not quote_rows:
                    empty += 1
                    print(f"  empty {pair} {yyyymmdd}")
                    continue
                if not zip_path.exists():
                    write_zip(out_dir, day, pair, quote_rows)
                if not vol_path.exists():
                    write_volume_sidecar(volume_root, day, pair, vol_rows)
                fetched += 1
                if fetched % 20 == 0:
                    print(f"  fetched {fetched} files... (latest: {pair} {yyyymmdd}, {len(quote_rows)} bars)")
            except urllib.error.HTTPError as e:
                errors += 1
                print(f"  ERR  {pair} {yyyymmdd}: HTTP {e.code} {e.reason}", file=sys.stderr)
                if e.code in (401, 403):
                    sys.exit("Authentication failed -- check oanda-access-token in lean.json")
            except Exception as e:
                errors += 1
                print(f"  ERR  {pair} {yyyymmdd}: {e}", file=sys.stderr)
            time.sleep(args.sleep_ms / 1000.0)

    print()
    print(f"Done. fetched={fetched} skipped(existing)={skipped} empty={empty} errors={errors}")
    if errors:
        sys.exit(1)


if __name__ == "__main__":
    main()
