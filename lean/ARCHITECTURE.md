# ForexShop — Architecture (paste into every session)

Multi-strategy systematic FX system on QuantConnect LEAN, C#, local Docker, OANDA brokerage.
Trading window: 07:00–21:00 UTC. Pairs (candidate set): EURUSD, GBPUSD, AUDUSD, USDJPY, USDCHF, EURGBP, EURJPY, USDCAD.

## LEAN pipeline mapping

```
Universe → Alpha(s) → PortfolioConstruction → RiskManagement → Execution
                ^                                  ^
                |                                  |
          RegimeService (shared, via algo)    RiskState (shared, via algo)
```

| Component                  | LEAN module                          | Responsibility                                                                 |
|---------------------------|--------------------------------------|--------------------------------------------------------------------------------|
| Regime Classifier         | `RegimeService` on `QCAlgorithm`     | Emits `RegimeSnapshot` per symbol. **Never trades.**                          |
| Strategy A (VWAP rev.)    | `VwapReversionAlpha : AlphaModel`    | Reads regime, emits `Insight` on M5/M15 reversion setups; VWAP anchored at 07:00 UTC (Frankfurt open), traded through 21:00 UTC. |
| Strategy B (Trend pullbk) | `TrendPullbackAlpha : AlphaModel`    | Reads regime, emits `Insight` on M15 20-EMA pullbacks aligned with H1+H4 20-EMA trend; H1 ADX>25 strength gate. **Provisionally disabled** (2026-05-27) — Phase-2 6-month run (n=35) showed PF 0.33, win 9%, no regime-metric quartile separating winners from losers. Code retained in `Alphas/TrendPullback*` but not wired via `AddAlpha` in `Main.cs`. Re-enable after a redesigned trigger demonstrates positive expectancy on a held-out fold. |
| Sizing                    | `VolScaledPcm : PortfolioConstructionModel` | Converts `Insight` → `PortfolioTarget` (positive sizing).             |
| Risk veto + kill switch   | `SupervisorRmm : RiskManagementModel`| Mutates/zeros `PortfolioTarget`s (negative sizing). Dispatches per-strategy daily-trade caps on `Insight.SourceModel`; consumes `LatestCrossCorrelation` for correlation-aware sizing. |
| Execution                 | `RiskAwareImmediateExecutionModel : ExecutionModel` | Drop-in for the default `ImmediateExecutionModel`. Excludes tickets tagged `risk-stop` from the open-order quantity when computing the order delta. The default sums *all* open tickets into in-flight position size to avoid double-ordering; for us that meant a bracket stop (qty = −Portfolio) netted the position to zero in its view, so the still-active PCM target kept re-firing the entry every bar until margin rejected (pyramided a single 50bps GBPUSD insight into a $8k loss on 24× planned size in one observed run). |

**Why this split:** LEAN's PCM does positive sizing, RMM does negative sizing. Don't fuse them.

## Shared contracts

### `RegimeSnapshot` (immutable)
```
Symbol Symbol; DateTime AsOf;
decimal AtrPercentile;        // 0..1, 20-period ATR ranked over trailing 252 M15 bars
AtrBucket AtrBucket;          // Low (<0.33) | Normal | High (>0.66)
decimal VolOfVol;             // population std of last 20 AtrPercentile values; regime-shift signal
decimal HurstExponent;        // [0,1] via DFA-1 over 100 M15 bars; ~0.5 = random walk
decimal Adx;                  // 0..100, Wilder ADX period=14; >25 trending
decimal Lag1AutoCorr;         // [-1,1] over 100 M15 log returns
decimal ReturnKurtosis;       // raw 4th moment / variance^2 over 100 returns; normal ≈ 3
Session Session;              // enum OutsideHours|FrankfurtOnly|LondonOnly|LondonNyOverlap|NyOnly
DayOfWeek DayOfWeek;
decimal RangeExpansionRatio;  // today's true range / 20-day mean TR
decimal DxyCorrAbs;           // |corr(returns, synthetic DXY)|, 60 M15 bars
decimal SpreadPercentile;     // 0..1 vs trailing 20d same minute-of-day
decimal TickVolumePercentile; // 0..1 vs trailing 20d same MOD; LIQUIDITY proxy, not flow
decimal OrderFlowImbalancePercentile; // 0..1 midrank of |ask_vol - bid_vol| vs trailing 20d @ same MOD (Dukascopy)
int     OrderFlowImbalanceSign;       // -1 bid-heavy | 0 balanced/stale | +1 ask-heavy
bool NewsBlackout;            // ±15 min of Tier-1 scheduled release (see §Risk limits)
bool IsStale;                 // true if any input under-warm or non-finite
RegimeKind Kind;              // Unknown | MeanReverting | Choppy | Trending
```
Refresh: fired by the algorithm from the M15 consolidator handler when the last expected ticker (trading pairs + DXY-only contributors) has delivered its bar for that `EndTime` — so all symbols' bars are ingested before snapshots are published. A data gap on one symbol drops that single boundary's refresh; the next complete boundary GCs the stale entry and resumes normally. Alpha models read but do not write.

**`Kind` is the alpha-gating contract.** Computed once in `RegimeService.ClassifyKind` from `HurstExponent` and `Adx`, with a symmetric two-condition gate on both directional labels (the Phase-2 forward-VR analysis showed ADX is the single strongest forward-VR predictor; Hurst-only labels were ~77% pure on the MR side but only ~38% pure on the Trending side, so both labels now require a Hurst-and-ADX agreement).
- `MeanReverting` ← `Hurst < HurstMeanRevertingBelow` (default 0.45) **AND** `Adx < AdxMeanRevertingMax` (default 20). Anti-persistent AND directionally weak. Adding the ADX sub-gate lifted MR forward-VR purity from 77% to ~85% by removing the "anti-persistent but trending-with-pullbacks" cohort that wasn't what VwapReversion exploits.
- `Trending` ← `Hurst > HurstTrendingAbove` (default 0.55) **AND** `Adx >= AdxTrendingMin` (default 30). Persistent AND directionally strong. ADX added the directional-strength filter; raising the threshold from 25 to 30 lifted Trending purity from ~50% to ~55% while retaining ~80% of the Trending sample.
- `Choppy` ← anything else; trading blocked.
- `Unknown` ← stale snapshot; trading blocked.

The partition is mutually exclusive by construction, so `VwapReversionAlpha` (gates on `Kind == MeanReverting`) and `TrendPullbackAlpha` (gates on `Kind == Trending`) cannot fire opposing insights on the same symbol at the same bar. Alphas DO NOT re-derive the classification from raw `HurstExponent` — that produced an overlap band in earlier code (VWAP allowed Hurst ≤ 0.55, Trend allowed Hurst ≥ 0.45 → both fired in 0.45–0.55). Per-strategy configs no longer carry `SkipIfHurstAbove`/`SkipIfHurstBelow`. `VolScaledPcm` writes `kind=<Kind>` to every sized audit row so Phase-2 analysis can stratify outcomes by regime cell.

### `CrossCorrelationMatrix` (immutable, shared)
Symmetric matrix of trailing 60-bar |Pearson| of M15 log-returns across all trading pairs, diagonal = 1. Published alongside per-symbol snapshots on every `RefreshAll` via `IRegimeService.CrossCorrelationMatrixPublished`. RMM cluster-risk reads `LatestCrossCorrelation` for live cluster definitions (which pairs are currently moving together) rather than maintaining its own correlation state.
```
DateTime AsOf;
IReadOnlyList<string> Tickers;                          // ordinal-sorted, stable
IReadOnlyList<IReadOnlyList<decimal>> AbsCorr;          // [n][n], 0..1
```
`AbsCorrOf(tickerA, tickerB)` is the convenience accessor.

### `GlobalVolSnapshot` (immutable, shared, daily)
Daily cross-asset volatility reading sourced from CBOE ^VIX (S&P 500 implied vol) via Yahoo Finance. Published at most once per UTC date through `IRegimeService.GlobalVolPublished`.
```
DateTime AsOf;             // UTC date
decimal Level;             // raw VIX close (annualized vol %)
decimal Percentile;        // 0..1 vs trailing 252 trading days
```
**Substitution rationale:** CBOE discontinued the FX-specific ^EVZ index on 2025-03-05 (along with JYVIX/BPVIX); ^VIX is the realistic free proxy. VIX is equity vol, not FX vol, but is highly correlated with FX vol during risk-off episodes — use it as a "global vol environment" gate, not an FX-specific reading.

### Alpha → PCM contract (`Insight`)
- `Insight.Price(symbol, period, direction)` constructor.
- `SourceModel` = `"VwapReversion"` | `"TrendPullback"` — RMM dispatches per-strategy caps on this.
- `Confidence` ∈ [0,1] — strategy's own conviction; PCM scales size by it. **`null` is treated as `1.0`** (full conviction) by `VolScaledPcm`; TrendPullback currently emits null by design (deferred conviction logic).
- `Weight` = null — PCM decides absolute size.
- `Period` = expected holding time; insight auto-expires.
- `Tag` = JSON string with strategy context the RMM may inspect. Common fields:
  `{"entry":1.0823,"stop":1.0805,"rr":2.5,"riskBps":15,"regimeOk":true,"kind":"MeanReverting"}`. The `kind` field pins the `RegimeKind` observed at alpha gate-time so post-hoc analysis isn't fooled by classification drift between insight emit and PCM sizing; PCM reads it back via `InsightTag.Kind` and writes it to the audit's notes column.
  Strategies MAY add their own fields (strategy-specific extensions) — RMM must ignore unknown keys.
  Current extensions:
  - **VwapReversion**: `"target"` (absolute target price), `"targetSrc"` ∈ `{"vwap","rr"}` (which condition won the R:R picker — VWAP-touch vs configured R-multiple), `"confidence"` (final OFI-modulated confidence in [floor,1]; mirrors `Insight.Confidence` for diagnostic logs), `"ofiSign"` ∈ `{-1,0,+1}` and `"ofiPct"` ∈ `[0,1]` (regime OFI sign + percentile at entry — preserved so post-hoc analysis can correlate OFI alignment with PnL), `"beMfeR"` (decimal — peak MFE in R-units at which `Main.cs.MaybeBreakevenShift` mutates the bracket stop to entry; `0` disables; flows through `InsightTag` → `PendingEntry` → `OpenPosition.BreakevenTriggerMfeR`).
  - **TrendPullback**: `"target"` (absolute target price), `"targetSrc"` ∈ `{"swing","rr"}` (prior M15 swing extreme vs configured R-multiple — whichever gives the better R:R at entry), `"trailBe1R"` (bool — executor should trail the stop to breakeven once 1R is achieved; default ON, A/B-testable via `TrendPullbackConfig.TrailToBreakevenAfter1R`).

### PCM → RMM contract (`PortfolioTarget`)
LEAN built-in. RMM receives `IPortfolioTarget[]` and `IAlgorithm` and returns a (possibly mutated/empty) `IPortfolioTarget[]`.

### `RiskState` (mutable, held on algo)
```
decimal DailyPnLBps;          // realized since 07:00 UTC; drives daily-loss kill
decimal PeakNavToday;         // intraday peak NAV; drives intraday peak-to-trough kill
decimal CurrentDrawdownBps;   // (PeakNavToday - NavNow) / NavNow * 10000
decimal WeekHwmNav;           // running NAV high-water mark since Monday 00:00 UTC; drives weekly kill
decimal OpenRiskBps;          // sum of |entry-stop|/entry * positionFraction across open positions
int     OpenPositionCount;
Dictionary<Symbol,bool>    HasOpenPosition;          // for per-pair cap
Dictionary<string,int>     TradesTodayByStrategy;    // "VwapReversion","TrendPullback"
Dictionary<string,decimal> NetCurrencyExposureBps;   // "USD","EUR","JPY"...
Dictionary<string,decimal> ClusterRiskBps;           // correlation buckets
int  ConsecutiveLosses;
bool DailyKilled;             // tripped by DailyPnLBps <= -MaxDailyLossBps or intraday DD; resets at 07:00 UTC
bool WeeklyKilled;            // tripped by weekly DD; MANUAL reset in production; auto-cleared on Monday roll when SupervisorConfig.AutoResetWeeklyKill (Backtest preset only)
```
Updated on `OnOrderEvent`, on `RefreshAll`, and on a 1-min schedule.

**Entry tracking is fill-driven, not approval-driven.** RMM only increments `TradesTodayByStrategy` when it approves a target (so per-strategy caps count submitted intent). `OpenPositions` is populated by `OnOrderEvent` on first Fill — the algorithm looks up the still-living `PendingEntry` from PCM, calls `RiskState.TrackEntryFilled`, then clears the pending slot. Prevents phantom `OpenRiskBps` heat when a target is approved but the broker never fills it. PCM also evicts pending entries older than `PendingEntryTtl` (default 2× `BarPeriod`) to bound the leak when neither a fill nor an overwriting insight ever arrives.

**Stops are broker-side, not synthetic — and synced on every fill.** After `Risk.OnOrderEvent` updates `OpenPositions`, `SyncBracketStop(sym)` runs on every `Filled`/`PartiallyFilled` event. It reads `Portfolio[sym]` and the recorded `OpenPosition.StopPrice` and cancels-and-resubmits a `StopMarketOrder(-Portfolio.Quantity, pos.StopPrice, tag="risk-stop")` tracked in `ForexShopAlgorithm._activeStops`. Sync-every-fill (not just first-fill) is required because LEAN can deliver entries through several paths — initial entry, partial fill, add-to-position, and direction flip (where one market fill takes a position from +N to −M atomically). Pinning the bracket only on first-fill misses every path after that. When the position next goes flat, `SyncBracketStop` cancels the dangling ticket. The promote-from-Pending step also runs unconditionally on each fill (no `!OpenPositions.ContainsKey` guard) so flips overwrite the stale entry with the fresh quantity/stop. Without this the `tag.Stop` value would be used only for *sizing* (`qty = riskCash / |entry−stop|`) and a losing position would bleed until either a fresh opposing insight or a kill switch flattened it, inflating realised loss far beyond the planned risk-at-stop budget.

**Post-fill breakeven shift.** `OpenPosition` carries three management fields beyond the entry record: `OriginalStopPrice` (frozen at fill — used as the R-denominator after BE shift collapses `StopPrice` to entry), `BreakevenTriggerMfeR` (alpha-supplied via the Insight tag's `beMfeR`), and a running `PeakFavorableExcursionR`. On the 1-min `Schedule.On` tick, `Main.cs.MaybeBreakevenShift` updates the peak from current `Securities[sym].Price` against `OriginalStopPrice`. Once the peak crosses the trigger, it `with`-clones the `OpenPosition` setting `StopPrice = EntryPrice` and `BeShifted = true`, replaces the dict entry (collected-then-applied to avoid mid-iteration mutation), and re-runs `SyncBracketStop(sym)` which cancels the original stop and submits a new one at entry. Fires exactly once per position lifecycle. **Initial stop placement is unaffected — it remains atomic with entry in `OnOrderEvent`.** This is strictly post-fill management; the Phase-2 6-month decomposition showed 80/204 stop-outs touched ≥+0.5R before reversing, and a BE shift at that threshold flips total R from −66 to +12 on paper.

## Risk limits (config, not code)
```
MaxRiskPerTradeBps          = 50        // base risk per trade (0.5% of equity)
MaxOpenRiskHeatBps          = 200       // total open risk at stop across all positions (2%)
MaxConcurrentPositions      = 5         // tail backstop; heat cap binds first under normal conditions
MaxPerPairConcurrent        = 1         // no pyramiding
MaxDailyLossBps             = 200       // realized-loss kill: flatten + disable until 07:00 UTC next day
KillSwitchDrawdownBps       = 300       // intraday peak-to-trough kill (third rail; flatten + disable to next day)
MaxWeeklyDrawdownBps        = 400       // catastrophic: 4% from start-of-week HWM → flatten + disable until MANUAL reset (production). Backtest preset raises to 1000 (10%) and sets AutoResetWeeklyKill=true so the kill clears on the next Monday roll — otherwise one bad week silently vetoes the rest of a multi-month evaluation
MaxCurrencyExposureBps      = 200       // per currency leg
MaxCorrelatedClusterRiskBps = 100
NewsBlackoutHalfWindowMin   = 15        // ±15 min of Tier-1 event; applied at alpha pre-filter AND RMM re-check
SpreadPercentileVetoMax     = 0.9       // RMM rejects if RegimeSnapshot.SpreadPercentile > this
CorrelationThreshold        = 0.7       // |ρ| above which the new-entry discount applies
CorrelationDiscountFactor   = 0.5       // size *= this when same-direction trade exists on a correlated pair
MaxPerStrategyTradesPerDay  = { VwapReversion: 3, TrendPullback: 4 }
```
**Kill-switch precedence:** weekly drawdown (manual reset) > daily loss (next-day reset) > intraday peak-to-trough (next-day reset). Any tripped switch flattens all positions and blocks new entries.

**Backtest vs live presets.** `SupervisorConfig.Default` (live) uses the values above. `SupervisorConfig.Backtest` loosens only the three kill switches — `MaxDailyLossBps=500`, `KillSwitchDrawdownBps=600`, `MaxWeeklyDrawdownBps=1000` — so a single bad week early in a multi-month backtest does not freeze the run before edge can be measured. All sizing, heat, and per-strategy caps are identical across presets so post-hoc PF / expectancy remains apples-to-apples with live. Selection is `LiveMode ? Default : Backtest` in `Initialize`.

**Audit file is per-run.** `supervisor_audit_<algoStartTime>.csv` is opened with `FileMode.Create` (not Append) so analysis scripts can slice by file without disambiguating rows across runs.

**News blackout window note:** the ±15 min half-window flows into `RegimeConfig.NewsBlackoutHalfWindow` and therefore into `RegimeSnapshot.NewsBlackout`. Alphas pre-filter on the snapshot; RMM re-checks at fill time against the same snapshot (defends against state drift between `emitUtc` and execution, not duplicate logic).

## State-sharing rules
- Subclass `QCAlgorithm` as `ForexShopAlgorithm`. Expose `Regime` and `Risk` as public properties.
- Inject `RegimeService` and `RiskState` into alpha/risk model **constructors**. No singletons. No statics.
- Alphas MAY take additional read-only data providers via constructor injection (e.g. `IBarVolumeProvider` for VWAP-style alphas that need bar-weighting from the OANDA / Dukascopy sidecars). Same rules apply: constructor-injected, no statics, no singletons. Providers do not mutate shared state.
- All time-of-day logic uses UTC. Convert to local sessions inside `RegimeService` only.
- Regime is read-only to alphas; only `RegimeService.RefreshAll()` mutates it.
- `RiskState` is mutated only by `SupervisorRmm` and `OnOrderEvent` handlers on the algorithm.

## Backtesting as one unit
Single `ForexShopAlgorithm` wires the whole pipeline in `Initialize()`. No separate harnesses. Run via local LEAN CLI with hand-stamped `lean.json` (Docker Desktop required, no QC org). C# project lives at `lean/forexshop/` (csproj + `config.json`); the Python `hello-world/` skeleton is reference only and not part of the trading system.

**Walk-forward driver (no optimization).** `tools/walk_forward.py` partitions a calendar range into back-to-back test folds and re-runs `lean backtest forexshop` once per fold. Mechanism: the script writes `forexshop/wf_window.json` (`{"start","end"}`) before each invocation; `Initialize` calls `TryReadWalkForwardWindow()` and pins `SetStartDate`/`SetEndDate` to those values when the file is present (the project dir is mounted into the LEAN container, so no env-var plumbing is needed). Absent or malformed file → fall back to the hardcoded defaults in `Main.cs`. Per-run CSVs (`trade_journal_<stamp>.csv`, `supervisor_audit_<stamp>.csv`, `regime_log.csv`, …) are harvested out of `lean/storage/` into `lean/reports/wf/<run-stamp>/fold_NN_<start>_<end>/` and `analyze_run.py` is invoked per fold. Aggregate stability table written to `summary.md`. The harness intentionally does NOT sweep parameters — every fold uses identical algorithm/regime/risk/alpha config, so the table is purely a cross-window edge-stability readout (parameter optimization is out-of-scope, see end of doc). The driver deletes `wf_window.json` on exit so a subsequent plain `lean backtest forexshop` falls back to the hardcoded window.

## Phase-2 analysis artifacts
Each run writes four CSVs into LEAN's `storage/` (path returned by `ObjectStore.GetFilePath`), all stamped with the algorithm-start UTC so re-runs of the same window are disambiguated:

- **`regime_log.csv`** — one row per pair per M15 publish. Full `RegimeSnapshot` fields. Use for: classifier-stability tests (Kind flip rate per pair per day), metric distribution sanity, regime-feature correlation matrices.
- **`cross_corr_log.csv`** — per M15 publish, pair-pair |Pearson| matrix used by PCM's correlation discount.
- **`supervisor_audit_<stamp>.csv`** — PCM/RMM decision log (sized | veto | kill). Notes column starts with `kind=<RegimeKind>` pinned at alpha gate-time so analysis isn't fooled by classifier drift between insight emit and PCM sizing.
- **`trade_journal_<stamp>.csv`** — one row per CLOSED trade. Wide: entry/exit prices, planned vs realized R, MFE/MAE in account ccy and in R, duration, exit reason (`stop|opposing-signal|kill|end-of-run`), and the full `RegimeContext` captured at BOTH entry and exit. Owned by `Analysis/TradeJournalRecorder`; MFE/MAE updated on the existing 1-min `Risk.Tick`; flip detection (single fill takes +N → −M) finalizes the prior trade and opens a new one in the same handler. End-of-run flushes anything still open with the last known price.

Joined on `entry_utc` / `symbol`, these four files let post-hoc Python answer: which regime metrics actually separate winners from losers within a Kind cell; how stable each pair's classification is; whether the alpha-Kind gating contract produces the expected outcome distribution.

## External data decisions
- **DXY**: OANDA does not quote DXY. Synthesized inside `RegimeService` from six OANDA USD pairs using ICE weights (EUR 57.6%, JPY 13.6%, GBP 11.9%, CAD 9.1%, SEK 4.2%, CHF 3.6%) from each pair's M15 log-return. `DxyCorrAbs` = |corr(symbol returns, synthetic DXY returns)| over 60 M15 bars. **USDSEK is subscribed data-only** (added via `AddForex` for the synthesizer; excluded from the trading universe so alphas/PCM never see it as a candidate). **USDCAD doubles as both a DXY contributor and a trading pair** — RegimeService publishes a snapshot for it because it's in `TradingPairs`, and the synthesizer still consumes its log-returns regardless.
- **Dukascopy bid/ask posted volume (Order-Flow Imbalance source)**: `tools/fetch_dukascopy_history.py` pulls hourly `.bi5` LZMA-compressed binary tick files (no signup, free) and writes per-minute aggregates with separate `bid_vol_sum` and `ask_vol_sum` at `data/forex/dukascopy/minute_volume_delta/<pair>/<yyyymmdd>.csv`, plus optional raw tick CSV.gz with `--keep-ticks`. **`DukascopyVolumeStore` loads these at algorithm start; `RegimeService` sums the per-M15 bid/ask volumes and feeds `OrderFlowImbalanceIndicator`, which publishes two snapshot fields:** `OrderFlowImbalancePercentile` (midrank of |ask − bid| vs trailing 20d at the same minute-of-day) and `OrderFlowImbalanceSign` (-1/0/+1). **Caveat:** Dukascopy's bid/ask "volume" is top-of-book POSTED liquidity (resting), not executed aggressor volume — FX has no consolidated tape, so true aggressor volume is unobservable on free feeds. OFI here is a "lean of resting liquidity" proxy, strongly correlated with aggressor flow at M15 horizons but not identical; use as a regime gate, not a trade signal on its own. Dukascopy spreads are ECN-tight and not directly comparable to OANDA's retail tick-volume sidecar — the two `*Percentile` fields measure different things and are kept separate intentionally. Raw `--keep-ticks` output remains available for future Lee-Ready / tick-rule research.
- **Tick volume**: OANDA's M1 candles carry a `volume` field = count of price updates that minute (OANDA's internal tick activity, NOT market-wide volume). The fetcher writes per-day sidecar CSVs at `data/forex/oanda/minute_volume/<pair>/<yyyymmdd>.csv` (rows: `ms_since_midnight,tick_count`). `TickVolumeStore` loads them at algorithm start into an in-memory `(ticker, minute) → count` map; `RegimeService` sums the M15 window and ranks via `TickVolumePercentile`. **Important caveat:** this is an ACTIVITY / LIQUIDITY signal only. OANDA's tick stream does NOT carry buy/sell aggressor information, so no volume delta or order-flow imbalance can be derived. Consumers should use it for "is the market alive right now?" gating, not "is buying pressure dominating?" — that data does not exist in retail FX without a paid institutional feed.
- **News blackout**: a project-local CSV of high-impact events (FOMC, NFP, CPI, ECB, BoE, BoJ) loaded once at `Initialize` into `EconomicCalendar`, queried by `NewsBlackout.IsBlackout(utc)` (binary search, O(log n)). Blackout window = event ± 15 min (`RegimeConfig.NewsBlackoutHalfWindow`). **Not** a `BaseData`/`AddData<T>` subscription: blackout is a point-in-time lookup, not a stream of events the algorithm needs to react to bar-by-bar, so the time-sliced data feed would be ceremony with no functional gain. CSV at `Data/economic_calendar.csv`; hand-curated for now, revisit if scope grows.

### Alpha-layer consumers of the above
- **VwapReversion**: reads the OANDA tick-volume sidecar (via `TickVolumeStore` wrapped in `OandaTickVolumeProvider`) for true VWAP weighting. Dukascopy total volume (`DukascopyTotalVolumeProvider`, sums `bid_vol + ask_vol`) is wired as an A/B alternative selectable at construction time. Per-symbol fallback to equal-weight when the chosen feed has no data for that pair; logged once at universe-add. OFI sign + percentile are consumed via `RegimeSnapshot` (no direct dependency on `DukascopyVolumeStore`).

## Out-of-scope (explicit)
- News-event trading (filter only).
- Tick-level execution logic (we use `RiskAwareImmediateExecutionModel`, a thin variant of the default `ImmediateExecutionModel` that ignores bracket-stop tickets in the delta calc — see LEAN pipeline mapping table; nothing tick-level beyond that).
- Cross-broker abstraction (OANDA only).
- ML / parameter optimization (manual grid first; revisit later).
