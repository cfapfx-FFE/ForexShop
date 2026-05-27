using ForexShop.Alphas;
using ForexShop.Analysis;
using ForexShop.Execution;
using ForexShop.Regime;
using ForexShop.Regime.Csv;
using ForexShop.Regime.Data;
using ForexShop.Regime.News;
using ForexShop.Supervisor;
using QuantConnect;
using QuantConnect.Algorithm;
using QuantConnect.Brokerages;
using QuantConnect.Data.Consolidators;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Scheduling;

namespace ForexShop;

/// <summary>
/// Pipeline owner. Subclasses QCAlgorithm so alpha/risk models can access shared state via
/// constructor-injected interfaces (no statics, no singletons — per ARCHITECTURE.md).
///
/// Subscribes the 7 trading pairs + the 2 DXY-only pairs and wires a per-symbol M15
/// consolidator into RegimeService. RegimeService.RefreshAll is fired from the M15
/// consolidator handler once every expected ticker has delivered its bar for that
/// EndTime, so all symbols' bars are ingested before snapshots are published.
///
/// Full pipeline wired here: Regime → {VwapReversionAlpha, TrendPullbackAlpha}
/// → VolScaledPcm → SupervisorRmm → LEAN default ImmediateExecutionModel.
/// </summary>
public class ForexShopAlgorithm : QCAlgorithm
{
    public IRegimeService Regime { get; private set; } = null!;
    public RiskState Risk { get; private set; } = null!;

    private readonly RegimeConfig _cfg = RegimeConfig.Default;
    // Selected in Initialize() — Default for live, Backtest (loosened kill switches)
    // for backtest so a single bad week doesn't freeze a multi-month edge measurement.
    private SupervisorConfig _supCfg = SupervisorConfig.Default;
    private readonly Dictionary<Symbol, QuoteBarConsolidator> _consolidators = new();
    private RegimeCsvExporter? _regimeCsv;
    private CrossCorrCsvExporter? _crossCsv;
    private GlobalVolCsvExporter? _volCsv;
    private CsvSupervisorAudit? _audit;
    private TradeJournalRecorder? _journal;
    private TradeJournalCsvExporter? _journalCsv;

    // M15-boundary refresh trigger: RefreshAll fires when the last expected ticker has
    // emitted its consolidated bar for a given EndTime. Replaces the earlier Schedule.On
    // approximation, which raced consolidator emits.
    private readonly HashSet<string> _expectedTickers = new(StringComparer.Ordinal);
    private readonly SortedDictionary<DateTime, HashSet<string>> _tickedAt = new();

    // Symbols that feed RegimeService for DXY synthesis only — excluded from trading.
    // USDCAD is intentionally NOT in this list: it's a full trading pair (in
    // RegimeConfig.TradingPairs) and the DXY synthesizer picks up its subscription
    // from there. Per ARCHITECTURE.md §External data decisions.
    private static readonly string[] DxyOnlyPairs = { "USDSEK" };

    // PCM reference held so OnOrderEvent can look up sized-but-unfilled entries
    // and promote them to RiskState.OpenPositions on the first Fill.
    private VolScaledPcm? _pcm;

    // Active broker-side stop orders, one per held symbol. Submitted on the first
    // entry Fill at PendingEntry.StopPrice and cancelled when the position goes flat
    // (either because the stop itself filled or because an opposing signal closed
    // the position first). Tracked here — not in RiskState — so risk math stays a
    // pure read of equity/PnL and ticket lifecycle is owned by the algorithm.
    private readonly Dictionary<Symbol, OrderTicket> _activeStops = new();

    public override void Initialize()
    {
        // Phase-2 diagnostic window: full continuous data block on disk
        // (2025-10-01 → 2026-03-31, ~6 months / ~125 trading days). Wide enough
        // to span multiple regime epochs so the classifier-vs-alpha diagnosis
        // isn't dominated by one month of conditions.
        //
        // Walk-forward override: if `forexshop/wf_window.json` exists (written
        // by `tools/walk_forward.py`), it pins (start,end) for THIS run. The
        // file is project-mounted into the LEAN container so env vars aren't
        // needed. Absent / unparseable → hardcoded defaults below.
        var (wfStart, wfEnd) = TryReadWalkForwardWindow();
        if (wfStart is DateTime s && wfEnd is DateTime e)
        {
            SetStartDate(s);
            SetEndDate(e);
            Log($"WalkForward: window override {s:yyyy-MM-dd} -> {e:yyyy-MM-dd}");
        }
        else
        {
            SetStartDate(2025, 10, 1);
            SetEndDate(2026, 3, 31);
        }
        SetCash(100_000);
        SetTimeZone(TimeZones.Utc);
        SetBrokerageModel(BrokerageName.OandaBrokerage, AccountType.Margin);

        // Warm-up covers the longest rolling window across all indicators:
        //   • Regime: ATR percentile 252 M15 bars (~2.6d), Hurst/Lag1/Kurtosis 100 M15 (~1d),
        //     RangeExpansion 20 trading days, SpreadPct/TickVolPct 20-day same-MOD.
        //   • VwapReversion: ATR(20) on M15 = trivial vs regime needs.
        //   • TrendPullback: H4 EMA(20) + slope lookback 3 = 23 H4 bars ≈ 3.8d,
        //     H1 ADX(14) ≈ 14h, M15 swing lookback 20 bars = 5h.
        // 10 calendar days is the binding constraint (20-day same-MOD percentiles
        // ideally want a full 20 trading days but those gate diagnostics, not entries;
        // they'll simply mark IsStale=true until full). For a 1-month smoke this is fine.
        SetWarmUp(TimeSpan.FromDays(25), Resolution.Minute);

        // News calendar: project-local CSV. Working dir inside the LEAN container is
        // `/Lean/Launcher/bin/Debug`, not the project root, so a bare relative path doesn't
        // resolve. Try the known container mount (`/LeanCLI`) first, then host-dev fallbacks.
        // Empty-calendar fallback keeps backtests running even if the file is missing.
        var calendarPath = ResolveCalendarPath();
        var calendar = calendarPath is not null
            ? EconomicCalendar.LoadFromCsv(calendarPath)
            : new EconomicCalendar(Array.Empty<EconomicEvent>());
        var news = new NewsBlackout(calendar, _cfg.NewsBlackoutHalfWindow);
        Log(calendarPath is not null
            ? $"Regime: loaded {calendar.Count} Tier-1 calendar events from {calendarPath}"
            : "Regime: economic_calendar.csv NOT FOUND — running with empty calendar (NewsBlackout always false)");

        // Tick volume sidecar: optional. If absent, TickVolumePercentile stays NaN → IsStale=true
        // for affected snapshots. RegimeService construction stays valid either way.
        var volumeRoot = TickVolumeStore.ResolveDataRoot();
        TickVolumeStore? volume = null;
        if (volumeRoot is not null)
        {
            var allTickers = _cfg.TradingPairs.Concat(DxyOnlyPairs).Distinct().ToArray();
            volume = TickVolumeStore.LoadFromDirectory(volumeRoot, allTickers);
            Log($"Regime: tick volume loaded {volume.TotalEntries} M1 entries from {volumeRoot}");
        }
        else
        {
            Log("Regime: tick volume sidecar directory NOT FOUND — TickVolumePercentile will stay stale");
        }

        // Dukascopy bid/ask volume sidecar: optional. Drives OrderFlowImbalance indicator.
        // If absent, OFI stays NaN -> IsStale=true for affected snapshots.
        var dukaRoot = DukascopyVolumeStore.ResolveDataRoot();
        DukascopyVolumeStore? dukaVolume = null;
        if (dukaRoot is not null)
        {
            var allTickers = _cfg.TradingPairs.Concat(DxyOnlyPairs).Distinct().ToArray();
            dukaVolume = DukascopyVolumeStore.LoadFromDirectory(dukaRoot, allTickers);
            Log($"Regime: Dukascopy bid/ask volume loaded {dukaVolume.TotalEntries} M1 entries from {dukaRoot}");
        }
        else
        {
            Log("Regime: Dukascopy minute_volume_delta NOT FOUND -- OrderFlowImbalance will stay stale");
        }

        // Global vol (^VIX) — optional, daily resolution. If absent, LatestGlobalVol stays null.
        var vixPath = GlobalVolHistory.ResolveCsvPath();
        GlobalVolHistory? globalVol = null;
        if (vixPath is not null)
        {
            globalVol = GlobalVolHistory.LoadFromCsv(vixPath);
            Log($"Regime: global vol loaded {globalVol.Count} daily rows " +
                $"({globalVol.FirstDate:yyyy-MM-dd}..{globalVol.LastDate:yyyy-MM-dd}) from {vixPath}");
        }
        else
        {
            Log("Regime: vix_daily.csv NOT FOUND -- global vol will stay null");
        }

        var regime = new RegimeService(_cfg, news, volume, globalVol, dukaVolume);
        Regime = regime;

        // Dump regime snapshots + cross-pair correlation matrix to CSV. ObjectStore.GetFilePath
        // gives a path inside LEAN's storage root that survives across runs.
        var csvPath = ObjectStore.GetFilePath("regime_log.csv");
        _regimeCsv = new RegimeCsvExporter(csvPath);
        regime.SnapshotPublished += _regimeCsv.Append;

        var crossPath = ObjectStore.GetFilePath("cross_corr_log.csv");
        _crossCsv = new CrossCorrCsvExporter(crossPath);
        regime.CrossCorrelationMatrixPublished += _crossCsv.Append;

        var volPath = ObjectStore.GetFilePath("global_vol_log.csv");
        _volCsv = new GlobalVolCsvExporter(volPath);
        regime.GlobalVolPublished += _volCsv.Append;

        Log($"Regime: CSV logs -> {csvPath}, {crossPath}, {volPath}");

        foreach (var ticker in _cfg.TradingPairs)
        {
            SubscribeForRegime(ticker);
            _expectedTickers.Add(ticker);
        }

        foreach (var ticker in DxyOnlyPairs)
        {
            SubscribeForRegime(ticker);
            _expectedTickers.Add(ticker);
        }

        // ---- Portfolio Risk Supervisor (PCM + RMM) -------------------------------
        // Per ARCHITECTURE.md §LEAN pipeline mapping: PCM does positive sizing, RMM does
        // negative sizing. Order matters — SetPortfolioConstruction must precede
        // SetRiskManagement so the framework wires them in the right slot of the
        // Universe → Alpha → PCM → RMM → Execution pipeline.
        _supCfg = LiveMode ? SupervisorConfig.Default : SupervisorConfig.Backtest;
        Log($"Supervisor: preset={(LiveMode ? "Default(live)" : "Backtest(loosened-kills)")} " +
            $"weeklyKillBps={_supCfg.MaxWeeklyDrawdownBps} dailyKillBps={_supCfg.MaxDailyLossBps} " +
            $"intradayDdBps={_supCfg.KillSwitchDrawdownBps}");
        Risk = new RiskState(_supCfg);
        // One audit file per run — appending across runs makes post-hoc analysis ambiguous.
        // Filename pins the algorithm's first UtcTime so re-runs of the same window are distinguishable.
        var auditStamp = UtcTime.ToString("yyyyMMdd_HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var auditPath = ObjectStore.GetFilePath($"supervisor_audit_{auditStamp}.csv");
        _audit = new CsvSupervisorAudit(auditPath);
        Log($"Supervisor: audit CSV -> {auditPath}");

        // Phase-2 trade journal. One closed-trade row per close, with regime context
        // captured at entry AND exit so analysis can stratify on either side and
        // detect drift. Same per-run stamping as the supervisor audit.
        var journalPath = ObjectStore.GetFilePath($"trade_journal_{auditStamp}.csv");
        _journalCsv = new TradeJournalCsvExporter(journalPath);
        _journal = new TradeJournalRecorder(Regime, Risk, _journalCsv.Write);
        Log($"TradeJournal: CSV -> {journalPath}");

        _pcm = new VolScaledPcm(Regime, Risk, _supCfg, _audit);
        var rmm = new SupervisorRmm(Regime, Risk, news, _supCfg, _audit, _pcm);
        SetPortfolioConstruction(_pcm);
        SetRiskManagement(rmm);
        // Replace the default ImmediateExecutionModel: it counts open order tickets
        // (including our protective bracket stops) toward "in-flight position size"
        // when computing the order delta. Combined with an Insight that stays active
        // for hours, that causes the entry market order to re-fire every bar — the
        // bracket stop nets the position to zero in the default's view, the still-live
        // PCM target looks unmet, and another entry slip goes through. Our custom
        // model ignores risk-stop tickets in that calc. See
        // forexshop/Execution/RiskAwareImmediateExecutionModel.cs.
        SetExecution(new RiskAwareImmediateExecutionModel());

        // ---- Alpha models -------------------------------------------------------
        // VwapReversion needs an IBarVolumeProvider. Prefer the OANDA tick-volume
        // sidecar (same broker as execution); if the sidecar is absent, fall back
        // to EqualWeightVolumeProvider so the alpha still wires and each symbol
        // degrades individually to equal-weight VWAP (logged at universe-add).
        IBarVolumeProvider volumeProvider = volume is not null
            ? new OandaTickVolumeProvider(volume)
            : new EqualWeightVolumeProvider();
        if (volume is null)
            Log("VwapReversion: no tick-volume sidecar — VWAP will be equal-weight on all pairs.");

        // Defense-in-depth allowlist: alphas reject any symbol not in TradingPairs,
        // so DXY-only subscriptions (USDSEK) can't accidentally produce insights even
        // if a future code change broadens the AddForex set.
        var allowedTickers = new HashSet<string>(_cfg.TradingPairs, StringComparer.Ordinal);
        var vwapAlpha = new VwapReversionAlpha(Regime, volumeProvider, allowedTickers);
        AddAlpha(vwapAlpha);

        // TrendPullback PROVISIONALLY DISABLED (2026-05-27, Phase-2 diagnostic).
        // 6-month run (2025-10-01 → 2026-03-31, n=35): PF 0.33, win 9%, E[R] -0.68.
        // No regime-metric quartile separates winners from losers. Re-enable only
        // after a redesigned entry trigger demonstrates positive expectancy on a
        // held-out fold — see ARCHITECTURE.md §Alphas. Code kept in tree for
        // revival; construction omitted so it doesn't burn warmup or CPU.
        // var trendAlpha = new TrendPullbackAlpha(Regime, allowedTickers);
        // AddAlpha(trendAlpha);
        Log($"Alphas wired: {vwapAlpha.Name} " +
            $"(allowed: {string.Join(',', allowedTickers)}) " +
            $"[TrendPullback disabled pending edge revalidation]");

        // 1-min Risk tick — keeps PnL/DD figures fresh between alpha updates so
        // kill switches don't lag a full M15 boundary. Triggered every minute during
        // the trading day; off-hours ticks are cheap (just nav reads).
        Schedule.On(DateRules.EveryDay(), TimeRules.Every(TimeSpan.FromMinutes(1)), () =>
        {
            Risk.Tick(this, UtcTime);
            Risk.RecomputeOpenRisk(this);
            _journal?.OnTick(this);
            MaybeBreakevenShift();
        });
    }

    public override void OnOrderEvent(OrderEvent orderEvent)
    {
        var sym = orderEvent.Symbol;
        var isFillish = orderEvent.Status == OrderStatus.Filled
                     || orderEvent.Status == OrderStatus.PartiallyFilled;

        // Promote the freshest sizing decision into RiskState.OpenPositions on every
        // Fill/Partial that has a matching Pending. Unconditional overwrite — handles
        // new entries, adds, AND direction flips (where a single market fill takes
        // the position from +N to -M atomically and the old OpenPosition record would
        // otherwise persist with stale quantity & stop). Must run BEFORE Risk.OnOrderEvent.
        PendingEntry? pendingAtOpen = null;
        if (isFillish && _pcm is not null && Risk is not null
            && _pcm.Pending.TryGetValue(sym, out var pending))
        {
            pendingAtOpen = pending;
            Risk.TrackEntryFilled(sym, pending.SourceModel, pending.Quantity,
                                  pending.EntryPrice, pending.StopPrice,
                                  pending.RiskAtStopAccountCcy,
                                  pending.BreakevenTriggerMfeR);
            _pcm.ClearPending(sym);
        }

        Risk?.OnOrderEvent(this, orderEvent);

        // Trade journal sees the fill AFTER Risk.OnOrderEvent so OpenPositions
        // reflects the post-fill state. pendingAtOpen carries the freshly-promoted
        // plan when this fill opened (or flipped into) a position.
        if (Risk is not null)
            _journal?.OnFill(this, orderEvent, pendingAtOpen,
                             Risk.OpenPositions.TryGetValue(sym, out var pos) ? pos : null);

        // Sync the broker-side stop to the current holding on every fill. The active
        // stop ticket (if any) must match: side = -Portfolio.Quantity, price =
        // OpenPosition.StopPrice. Anything else → cancel and resubmit. Flat → cancel.
        // Running on every fill (not just first-fill of a new position) is what makes
        // adds, flips, and framework-generated exits all end up correctly bracketed.
        if (isFillish) SyncBracketStop(sym);
    }

    private void SyncBracketStop(Symbol symbol)
    {
        var holding = Portfolio[symbol];
        if (!holding.Invested)
        {
            CancelStop(symbol);
            return;
        }
        if (Risk is null || !Risk.OpenPositions.TryGetValue(symbol, out var pos))
            return; // no recorded stop price (e.g. defensive "Unknown" fill) — don't guess
        // Always cancel + resubmit. StopMarket triggers a market order on touch; that's
        // the right choice for FX where stop-limit can miss through gaps. OANDA supports
        // stop-loss natively. Churn is bounded: forex fills are atomic and rare, partials
        // exceedingly so.
        CancelStop(symbol);
        var closingQty = -holding.Quantity;
        if (closingQty == 0m) return;
        var ticket = StopMarketOrder(symbol, closingQty, pos.StopPrice,
                                     tag: RiskAwareImmediateExecutionModel.RiskStopTag);
        _activeStops[symbol] = ticket;
    }

    private void CancelStop(Symbol symbol)
    {
        if (!_activeStops.Remove(symbol, out var ticket)) return;
        if (ticket.Status is OrderStatus.Submitted or OrderStatus.New or OrderStatus.PartiallyFilled)
            ticket.Cancel("position-flat");
    }

    /// <summary>
    /// Per-tick stop-management for the breakeven shift. For each tracked open
    /// position, computes the current favorable excursion in R-units against the
    /// ORIGINAL stop (frozen at entry), maintains the running peak, and once that
    /// peak crosses the alpha-supplied trigger, mutates StopPrice to entry and
    /// re-syncs the bracket. Fires exactly once per position lifecycle (gated by
    /// BeShifted). Initial stop is unaffected — placement remains atomic with
    /// entry in OnOrderEvent. This is strictly post-fill management.
    /// </summary>
    private void MaybeBreakevenShift()
    {
        if (Risk is null) return;
        List<Symbol>? toShift = null;
        foreach (var pos in Risk.OpenPositions.Values)
        {
            if (pos.BeShifted || pos.BreakevenTriggerMfeR <= 0m) continue;

            var sec = Securities[pos.Symbol];
            var price = sec.Price;
            if (price <= 0m) continue;

            // R-denominator: distance from entry to the ORIGINAL stop. After a BE
            // shift StopPrice == EntryPrice, so we cannot derive R from current state.
            var riskDist = System.Math.Abs(pos.EntryPrice - pos.OriginalStopPrice);
            if (riskDist <= 0m) continue;

            var favorable = pos.Quantity > 0m
                ? (price - pos.EntryPrice)        // long: up is good
                : (pos.EntryPrice - price);       // short: down is good
            var excursionR = favorable / riskDist;
            if (excursionR > pos.PeakFavorableExcursionR)
                pos.PeakFavorableExcursionR = excursionR;

            if (pos.PeakFavorableExcursionR >= pos.BreakevenTriggerMfeR)
                (toShift ??= new()).Add(pos.Symbol);
        }
        if (toShift is null) return;

        // Apply outside the foreach to avoid mutating the dictionary mid-iteration.
        // The new record copies all members (including the just-updated peak), then
        // we flip BeShifted on the replacement and re-sync the broker bracket.
        foreach (var sym in toShift)
        {
            var pos = Risk.OpenPositions[sym];
            var shifted = pos with { StopPrice = pos.EntryPrice };
            shifted.BeShifted = true;
            Risk.OpenPositions[sym] = shifted;
            SyncBracketStop(sym);
            Log($"BE-shift {sym.Value} {pos.SourceModel} " +
                $"peakMFE={pos.PeakFavorableExcursionR:F2}R trigger={pos.BreakevenTriggerMfeR:F2}R " +
                $"stop {pos.OriginalStopPrice} -> {pos.EntryPrice}");
        }
    }

    private void SubscribeForRegime(string ticker)
    {
        var forex = AddForex(ticker, Resolution.Minute, Market.Oanda);
        var symbol = forex.Symbol;

        var consolidator = new QuoteBarConsolidator(TimeSpan.FromMinutes(15));
        consolidator.DataConsolidated += (_, bar) => OnM15Consolidated(symbol, (QuoteBar)bar);
        SubscriptionManager.AddConsolidator(symbol, consolidator);
        _consolidators[symbol] = consolidator;
    }

    /// <summary>
    /// One consolidated M15 bar handler shared across all symbols. Feeds the bar to
    /// RegimeService, then checks whether all expected tickers have delivered their bar for
    /// this EndTime — when the set is complete, fires RefreshAll once and garbage-collects
    /// any older incomplete boundaries (a data gap on one symbol shouldn't stall future
    /// refreshes indefinitely).
    /// </summary>
    private void OnM15Consolidated(Symbol symbol, QuoteBar bar)
    {
        Regime.OnM15Bar(symbol, bar);

        var endUtc = bar.EndTime.ToUniversalTime();
        if (!_tickedAt.TryGetValue(endUtc, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _tickedAt[endUtc] = set;
        }
        set.Add(symbol.Value);

        if (set.SetEquals(_expectedTickers))
        {
            Regime.RefreshAll(endUtc);
            // GC: this boundary + every older incomplete one (data gaps).
            var stale = _tickedAt.Keys.Where(k => k <= endUtc).ToArray();
            foreach (var k in stale) _tickedAt.Remove(k);
        }
    }

    public override void OnEndOfAlgorithm()
    {
        // Any still-open trades close as "end-of-run" using last-known prices, so the
        // journal has a row for every position the algorithm ever opened.
        _journal?.FlushOpen(this);
        _journalCsv?.Dispose();
        _regimeCsv?.Dispose();
        _crossCsv?.Dispose();
        _volCsv?.Dispose();
        _audit?.Dispose();
    }

    /// <summary>
    /// Walk-forward override file. The Python driver writes
    /// `forexshop/wf_window.json` with `{"start":"yyyy-MM-dd","end":"yyyy-MM-dd"}`
    /// before each fold's `lean backtest forexshop` call. The project dir is
    /// mounted into the LEAN container at `/LeanCLI`, so the same path resolution
    /// trick used for the economic calendar works here. Returns (null,null) when
    /// the file is absent or malformed — caller falls back to hardcoded defaults.
    /// </summary>
    private (DateTime?, DateTime?) TryReadWalkForwardWindow()
    {
        var asmDir = Path.GetDirectoryName(typeof(ForexShopAlgorithm).Assembly.Location) ?? "";
        var candidates = new[]
        {
            "/LeanCLI/wf_window.json",
            Path.Combine(Directory.GetCurrentDirectory(), "wf_window.json"),
            Path.Combine(asmDir, "wf_window.json"),
            Path.Combine(asmDir, "..", "..", "..", "wf_window.json"),
        };
        foreach (var c in candidates)
        {
            var abs = Path.GetFullPath(c);
            if (!File.Exists(abs)) continue;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(abs));
                var startStr = doc.RootElement.GetProperty("start").GetString();
                var endStr = doc.RootElement.GetProperty("end").GetString();
                var start = DateTime.ParseExact(startStr!, "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture);
                var end = DateTime.ParseExact(endStr!, "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture);
                Debug($"WalkForward: window resolved -> {abs}");
                return (start, end);
            }
            catch (Exception ex)
            {
                Log($"WalkForward: failed to parse {abs}: {ex.Message} — using defaults");
                return (null, null);
            }
        }
        return (null, null);
    }

    /// <summary>
    /// Find the project-local economic_calendar.csv across both container and host-dev layouts.
    /// Returns the first existing absolute path, or null. Logs every candidate it checks so a
    /// missing file produces actionable output instead of a silent empty calendar.
    /// </summary>
    private string? ResolveCalendarPath()
    {
        var asmDir = Path.GetDirectoryName(typeof(ForexShopAlgorithm).Assembly.Location) ?? "";
        var candidates = new[]
        {
            "/LeanCLI/Data/economic_calendar.csv",                     // docker: project mount
            Path.Combine(Directory.GetCurrentDirectory(), "Data", "economic_calendar.csv"),
            Path.Combine(asmDir, "Data", "economic_calendar.csv"),     // next to the dll
            Path.Combine(asmDir, "..", "..", "..", "Data", "economic_calendar.csv"),
        };
        foreach (var c in candidates)
        {
            var abs = Path.GetFullPath(c);
            if (File.Exists(abs))
            {
                Debug($"Regime: calendar resolved → {abs}");
                return abs;
            }
            Debug($"Regime: calendar candidate not found → {abs}");
        }
        return null;
    }
}
