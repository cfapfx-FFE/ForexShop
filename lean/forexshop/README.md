# ForexShop algorithm — runtime configuration

This README covers how to run the algorithm in backtest vs. live mode. The architectural design lives in [`../ARCHITECTURE.md`](../ARCHITECTURE.md); this file only documents the **operational config** needed to launch.

## Backtest mode (default)

```powershell
cd C:\Users\User\Documents\ForexShop\lean
lean backtest forexshop
```

LEAN reads `forexshop/config.json` and `lean.json` from the project root. No credentials are required; LEAN's `DefaultDataProvider` serves price data from `lean/data/forex/oanda/minute/<pair>/`.

**Backtest window** is set in `Main.cs.Initialize`:
```csharp
SetStartDate(2025, 10, 1);
SetEndDate(2026, 3, 31);
```
Currently set to the continuous data block on disk (2025-10-01 → 2026-03-31). To extend further back, download additional OANDA history first via the LEAN CLI (`lean data download --dataset "OANDA QuoteBar Minute"`) — the algorithm itself has no date hardcoded.

**Backtest-specific risk preset** is auto-selected in `Main.cs.Initialize` when `!LiveMode`:
```csharp
var supervisorCfg = LiveMode ? SupervisorConfig.Default : SupervisorConfig.Backtest;
```
The Backtest preset (in `Supervisor/SupervisorConfig.cs`) loosens kill switches so a single bad week can't freeze a multi-month evaluation:
- `MaxDailyLossBps` 200 → 500
- `KillSwitchDrawdownBps` 300 → 600
- `MaxWeeklyDrawdownBps` 400 → 1000
- `AutoResetWeeklyKill` false → **true** (clears on the Monday roll; production stays sticky/manual)

All other risk knobs (per-trade risk, heat cap, per-strategy caps) are **identical** between presets so PF/expectancy stay apples-to-apples with live.

## Live mode — OANDA brokerage

Live mode requires three things in addition to the backtest config:

### 1. OANDA credentials (NEVER commit)

Set environment variables before launching `lean live` — these are read by LEAN's OANDA brokerage handler:

```powershell
$env:OANDA_ACCESS_TOKEN = "<your token>"     # Personal Access Token from OANDA dashboard
$env:OANDA_ACCOUNT_ID   = "<your account id>" # e.g. 101-001-1234567-001
$env:OANDA_ENVIRONMENT  = "Practice"          # or "Trade" for real money
```

Equivalently, populate the LEAN CLI brokerage section once via `lean live deploy forexshop --brokerage "OANDA Brokerage"` and follow the interactive prompts; the credentials get cached in `lean.json` under a per-environment block.

### 2. Brokerage already wired in code

`Main.cs.Initialize` calls:
```csharp
SetBrokerageModel(BrokerageName.OandaBrokerage, AccountType.Margin);
```
No change needed between backtest and live.

### 3. Launch command

```powershell
cd C:\Users\User\Documents\ForexShop\lean
lean live deploy forexshop --brokerage "OANDA Brokerage" --data-feed "OANDA"
```

LEAN swaps `DefaultDataProvider` for the OANDA live data feed and connects the brokerage. `LiveMode` becomes `true` inside the algorithm, which selects `SupervisorConfig.Default` (production risk thresholds).

## What's where

| concern | file |
|---|---|
| Pipeline wiring | `Main.cs` |
| Risk thresholds (live + backtest presets) | `Supervisor/SupervisorConfig.cs` |
| Pairs traded + DXY-only contributors | `Main.cs.DxyOnlyPairs` + `RegimeConfig.TradingPairs` |
| Regime classifier knobs | `Regime/RegimeConfig.cs` |
| Alpha-specific knobs | `Alphas/VwapReversionConfig.cs`, `Alphas/TrendPullbackConfig.cs` |
| Run artifacts (CSVs) | `lean/storage/` |
| Analysis output | `lean/reports/<stamp>/` |

## Outputs every run produces

Inside `lean/storage/`:
- `trade_journal_<stamp>.csv` — one row per closed trade, 57 columns (entry/exit prices, R-multiple, MFE/MAE, full regime tag at entry+exit, exit reason)
- `supervisor_audit_<stamp>.csv` — every PCM/RMM decision (sized / veto / kill) with reason
- `regime_log.csv` — per-bar regime snapshot per symbol (overwritten each run; copy out if needed)

Inside `lean/forexshop/backtests/<timestamp>/`:
- LEAN's standard outputs: `*.json` (full equity curve, orders, holdings, statistics), `log.txt`, `code/` (snapshot of source)

Generate the analysis report with `python tools/analyze_run.py` (per-trade analysis) and `python tools/analyze_regime.py` (classifier evaluation).

## Walk-forward (no parameter optimization)

```powershell
cd C:\Users\User\Documents\ForexShop
python tools/walk_forward.py                                  # monthly folds over the default window
python tools/walk_forward.py --start 2024-04-01 --end 2026-03-31 --fold-days 90
python tools/walk_forward.py --folds "2025-10-01:2025-12-31,2026-01-01:2026-03-31"
python tools/walk_forward.py --dry-run                        # print fold plan, don't run
python tools/walk_forward.py --skip-analyze                   # skip per-fold analyze_run.py
```

The driver writes `forexshop/wf_window.json` per fold (read by `Main.cs.TryReadWalkForwardWindow`), runs `lean backtest forexshop`, harvests the per-stamp CSVs out of `lean/storage/`, and emits `lean/reports/wf/<run-stamp>/summary.md` with one row per fold plus a pooled aggregate. **Same algorithm/regime/risk config in every fold** — this is a cross-window stability readout, not a parameter sweep. Wider ranges require running `lean data download --dataset "OANDA QuoteBar Minute"` first so the test windows have data.
