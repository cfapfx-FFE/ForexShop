#!/usr/bin/env python3
"""
Download historical FX tick data from Dukascopy and aggregate it to per-minute volume
sidecar CSVs. Output trees:

    lean/data/forex/dukascopy/minute_volume_delta/<pair>/<yyyymmdd>.csv
        ms,tick_count,bid_vol_sum,ask_vol_sum,last_bid,last_ask
        (one row per UTC minute; ms = start-of-minute since midnight)

    lean/data/forex/dukascopy/tick/<pair>/<yyyymmdd>.csv.gz       (with --keep-ticks)
        time_ms_utc,bid,ask,bid_vol,ask_vol
        (one row per tick; the raw data, gzipped)

Dukascopy publishes hourly .bi5 LZMA-compressed binary files at:
    https://datafeed.dukascopy.com/datafeed/{INSTRUMENT}/{YYYY}/{MM-1}/{DD}/{HH}h_ticks.bi5
Note: month is 0-indexed in the URL (Jan=00, Feb=01, ..., Dec=11). Easy to get wrong.

No signup. No API key. Bid/ask volumes are reported in millions of units per Dukascopy's
spec — small numbers like 0.5, 1.2, etc.

Usage:
    # 1-day smoke test (recommended first run, ~2 min):
    python tools/fetch_dukascopy_history.py --start 2026-04-01 --end 2026-04-02

    # Full 6-month window matching the OANDA backtest (~15 min):
    python tools/fetch_dukascopy_history.py --start 2025-10-01 --end 2026-04-01

    # Also keep raw ticks (much larger, for tick-rule research):
    python tools/fetch_dukascopy_history.py --start 2026-04-01 --end 2026-04-02 --keep-ticks
"""

import argparse
import csv
import gzip
import io
import lzma
import struct
import sys
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor, as_completed
from datetime import datetime, timedelta, timezone
from pathlib import Path


# ---- defaults --------------------------------------------------------------

DEFAULT_PAIRS = [
    "EURUSD", "GBPUSD", "AUDUSD", "USDJPY", "USDCHF",
    "EURGBP", "EURJPY", "USDCAD", "USDSEK",
]

# Price scaling (integer-to-float divisor). 3 decimal places for JPY, 5 for everything else.
SCALE = {
    "USDJPY": 1000.0,
    "EURJPY": 1000.0,
}
DEFAULT_SCALE = 100000.0

# One tick = 20 bytes, big-endian: 3 × uint32 + 2 × float32
TICK_FMT = ">IIIff"
TICK_SIZE = 20

URL_BASE = "https://datafeed.dukascopy.com/datafeed"


# ---- bi5 decoding ----------------------------------------------------------

def decompress_bi5(raw: bytes) -> bytes:
    """Dukascopy bi5 files are LZMA1 'alone' format. Empty payload → empty bytes."""
    if not raw:
        return b""
    try:
        return lzma.decompress(raw, format=lzma.FORMAT_ALONE)
    except lzma.LZMAError:
        # Some hours store the uncompressed payload directly (defensive fallback).
        return raw


def parse_ticks(decompressed: bytes, hour_start_utc: datetime, scale: float):
    """Yield (datetime_utc, bid, ask, bid_vol, ask_vol) tuples for one hour's ticks."""
    if not decompressed:
        return
    n = len(decompressed) // TICK_SIZE
    for i in range(n):
        offset = i * TICK_SIZE
        ms_offset, ask_raw, bid_raw, ask_vol, bid_vol = struct.unpack_from(
            TICK_FMT, decompressed, offset)
        ts = hour_start_utc + timedelta(milliseconds=ms_offset)
        yield ts, bid_raw / scale, ask_raw / scale, bid_vol, ask_vol


# ---- HTTP ------------------------------------------------------------------

def fetch_hour(instrument: str, hour_utc: datetime, retries: int = 3) -> bytes:
    """Fetch one hour's bi5 bytes from Dukascopy. Returns b'' for 404 (empty hour)."""
    url = (f"{URL_BASE}/{instrument}/{hour_utc.year}/{hour_utc.month - 1:02d}/"
           f"{hour_utc.day:02d}/{hour_utc.hour:02d}h_ticks.bi5")
    last_err: Exception | None = None
    for attempt in range(retries):
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
            with urllib.request.urlopen(req, timeout=30) as r:
                return r.read()
        except urllib.error.HTTPError as e:
            if e.code == 404:
                return b""              # empty hour — normal for weekends/holidays
            last_err = e
        except (urllib.error.URLError, TimeoutError) as e:
            last_err = e
        time.sleep(0.3 * (attempt + 1))
    raise RuntimeError(f"failed after {retries} retries: {url} ({last_err})")


def fetch_day(instrument: str, day_utc: datetime, scale: float, workers: int = 8):
    """Download all 24 hours for one day in parallel; return a list of tick tuples."""
    all_ticks = []
    with ThreadPoolExecutor(max_workers=workers) as ex:
        futures = {}
        for h in range(24):
            hour_start = day_utc.replace(hour=h, minute=0, second=0, microsecond=0)
            futures[ex.submit(fetch_hour, instrument, hour_start)] = hour_start
        for fut in as_completed(futures):
            hour_start = futures[fut]
            try:
                raw = fut.result()
            except Exception as e:
                print(f"  WARN hour {hour_start.isoformat()}: {e}", file=sys.stderr)
                continue
            decompressed = decompress_bi5(raw)
            all_ticks.extend(parse_ticks(decompressed, hour_start, scale))
    all_ticks.sort(key=lambda t: t[0])
    return all_ticks


# ---- aggregation + output --------------------------------------------------

def aggregate_to_minute(ticks):
    """Group ticks by UTC minute; return list of (ms_of_day, count, bid_vol, ask_vol, last_bid, last_ask)."""
    if not ticks:
        return []
    out = []
    cur_minute = None
    count = 0
    bid_vol_sum = 0.0
    ask_vol_sum = 0.0
    last_bid = 0.0
    last_ask = 0.0
    day_start = ticks[0][0].replace(hour=0, minute=0, second=0, microsecond=0)

    for ts, bid, ask, bv, av in ticks:
        minute = ts.replace(second=0, microsecond=0)
        if minute != cur_minute:
            if cur_minute is not None:
                ms = int((cur_minute - day_start).total_seconds() * 1000)
                out.append((ms, count, bid_vol_sum, ask_vol_sum, last_bid, last_ask))
            cur_minute = minute
            count = 0
            bid_vol_sum = 0.0
            ask_vol_sum = 0.0
        count += 1
        bid_vol_sum += bv
        ask_vol_sum += av
        last_bid = bid
        last_ask = ask

    if cur_minute is not None:
        ms = int((cur_minute - day_start).total_seconds() * 1000)
        out.append((ms, count, bid_vol_sum, ask_vol_sum, last_bid, last_ask))
    return out


def write_minute_csv(out_dir: Path, day_utc: datetime, rows):
    out_dir.mkdir(parents=True, exist_ok=True)
    path = out_dir / f"{day_utc.strftime('%Y%m%d')}.csv"
    with open(path, "w", newline="") as f:
        w = csv.writer(f, lineterminator="\n")
        for ms, count, bv, av, lb, la in rows:
            w.writerow([ms, count, f"{bv:.6f}", f"{av:.6f}", f"{lb:.5f}", f"{la:.5f}"])


def write_ticks_gz(out_dir: Path, day_utc: datetime, ticks):
    out_dir.mkdir(parents=True, exist_ok=True)
    path = out_dir / f"{day_utc.strftime('%Y%m%d')}.csv.gz"
    day_start = day_utc.replace(hour=0, minute=0, second=0, microsecond=0)
    with gzip.open(path, "wt", newline="") as f:
        w = csv.writer(f, lineterminator="\n")
        for ts, bid, ask, bv, av in ticks:
            ms = int((ts - day_start).total_seconds() * 1000)
            w.writerow([ms, f"{bid:.5f}", f"{ask:.5f}", f"{bv:.6f}", f"{av:.6f}"])


# ---- main ------------------------------------------------------------------

def daterange(start: datetime, end: datetime):
    """All UTC dates in [start, end) — INCLUDES weekends (Dukascopy returns empty hours)."""
    d = start
    while d < end:
        yield d
        d += timedelta(days=1)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--start", required=True, help="YYYY-MM-DD inclusive")
    ap.add_argument("--end",   required=True, help="YYYY-MM-DD exclusive")
    ap.add_argument("--pairs", default=",".join(DEFAULT_PAIRS))
    ap.add_argument("--keep-ticks", action="store_true",
                    help="also write raw tick CSV.gz alongside per-minute aggregates")
    ap.add_argument("--workers", type=int, default=8,
                    help="parallel hour downloads per day (default 8)")
    args = ap.parse_args()

    script_dir = Path(__file__).resolve().parent
    lean_root = script_dir.parent
    minute_root = lean_root / "data" / "forex" / "dukascopy" / "minute_volume_delta"
    tick_root   = lean_root / "data" / "forex" / "dukascopy" / "tick"

    start = datetime.strptime(args.start, "%Y-%m-%d").replace(tzinfo=timezone.utc)
    end   = datetime.strptime(args.end,   "%Y-%m-%d").replace(tzinfo=timezone.utc)
    pairs = [p.strip().upper() for p in args.pairs.split(",") if p.strip()]

    total_days = sum(1 for _ in daterange(start, end))
    print(f"Dukascopy fetch: {len(pairs)} pairs x {total_days} UTC days "
          f"= {len(pairs) * total_days} day-files")
    print(f"Window: {args.start} (incl) -> {args.end} (excl). keep-ticks={args.keep_ticks}")

    fetched = skipped = empty = errors = 0
    for pair in pairs:
        instrument = pair.upper()
        scale = SCALE.get(pair, DEFAULT_SCALE)
        minute_dir = minute_root / pair.lower()
        tick_dir   = tick_root / pair.lower()
        for day in daterange(start, end):
            yyyymmdd = day.strftime("%Y%m%d")
            minute_path = minute_dir / f"{yyyymmdd}.csv"
            if minute_path.exists() and (not args.keep_ticks or
                                         (tick_dir / f"{yyyymmdd}.csv.gz").exists()):
                skipped += 1
                continue
            try:
                ticks = fetch_day(instrument, day, scale, workers=args.workers)
                if not ticks:
                    empty += 1
                    continue
                rows = aggregate_to_minute(ticks)
                if not minute_path.exists():
                    write_minute_csv(minute_dir, day, rows)
                if args.keep_ticks and not (tick_dir / f"{yyyymmdd}.csv.gz").exists():
                    write_ticks_gz(tick_dir, day, ticks)
                fetched += 1
                if fetched % 10 == 0:
                    print(f"  fetched {fetched} day-files... "
                          f"(latest: {pair} {yyyymmdd}, {len(ticks)} ticks -> {len(rows)} minutes)")
            except Exception as e:
                errors += 1
                print(f"  ERR {pair} {yyyymmdd}: {e}", file=sys.stderr)

    print()
    print(f"Done. fetched={fetched} skipped(existing)={skipped} empty={empty} errors={errors}")
    if errors:
        sys.exit(1)


if __name__ == "__main__":
    main()
