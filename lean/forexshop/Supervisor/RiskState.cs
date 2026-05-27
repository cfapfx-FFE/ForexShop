using QuantConnect;
using QuantConnect.Algorithm;
using QuantConnect.Orders;

namespace ForexShop.Supervisor;

/// <summary>
/// Mutable portfolio-risk state, shared across PCM + RMM via constructor injection.
/// Per ARCHITECTURE.md §State-sharing rules: only SupervisorRmm and the algorithm's
/// OnOrderEvent handler mutate this. PCM reads only.
///
/// All bps are quoted vs current account equity. "Daily" buckets roll over at
/// 07:00 UTC (start of the trading window) per SupervisorConfig.DailyResetUtc.
/// "Weekly" HWM resets every Monday 00:00 UTC and on manual call to ResetWeekly().
/// </summary>
public sealed class RiskState
{
    private readonly SupervisorConfig _cfg;

    public RiskState(SupervisorConfig cfg) { _cfg = cfg; }

    // ---- Time bookkeeping --------------------------------------------------------
    public DateTime LastDailyResetUtc { get; private set; } = DateTime.MinValue;
    public DateTime LastWeeklyResetUtc { get; private set; } = DateTime.MinValue;

    // ---- PnL / drawdown ----------------------------------------------------------
    public decimal StartOfDayEquity { get; private set; }
    public decimal PeakNavToday     { get; private set; }
    public decimal WeekHwmNav       { get; private set; }
    public decimal DailyPnLBps      { get; private set; }   // (NavNow - StartOfDayEquity)/StartOfDayEquity * 1e4
    public decimal IntradayDrawdownBps { get; private set; } // (Peak - NavNow)/Peak * 1e4
    public decimal WeeklyDrawdownBps   { get; private set; } // (WeekHwm - NavNow)/WeekHwm * 1e4

    // ---- Open-risk bookkeeping ---------------------------------------------------
    /// <summary>Sum of per-position risk-at-stop, in bps of CURRENT equity.</summary>
    public decimal OpenRiskBps { get; private set; }
    public int OpenPositionCount { get; private set; }

    /// <summary>For per-pair cap. Updated on order fill (open) and flat (close).</summary>
    public Dictionary<Symbol, OpenPosition> OpenPositions { get; } = new();

    /// <summary>For per-strategy daily-trade caps. Counts APPROVED entries since daily reset.</summary>
    public Dictionary<string, int> TradesTodayByStrategy { get; } =
        new(StringComparer.Ordinal);

    // ---- Kill-switch flags -------------------------------------------------------
    public bool DailyKilled   { get; private set; }   // daily-loss OR intraday DD; auto-reset at 07:00 UTC
    public bool WeeklyKilled  { get; private set; }   // manual reset only
    public string? KillReason { get; private set; }

    public int ConsecutiveLosses { get; private set; }

    // -----------------------------------------------------------------------------
    // Mutation API — only the algorithm + SupervisorRmm should call these.
    // -----------------------------------------------------------------------------

    /// <summary>
    /// Called on the 1-min schedule AND at the top of every RMM pass. Recomputes
    /// derived PnL/DD figures from current NAV and trips kill switches.
    /// </summary>
    public void Tick(QCAlgorithm algo, DateTime utcNow)
    {
        var nav = algo.Portfolio.TotalPortfolioValue;
        MaybeRollDaily(utcNow, nav);
        MaybeRollWeekly(utcNow, nav);

        if (nav > PeakNavToday) PeakNavToday = nav;
        if (nav > WeekHwmNav)   WeekHwmNav   = nav;

        DailyPnLBps         = SafeBps(nav - StartOfDayEquity, StartOfDayEquity);
        IntradayDrawdownBps = SafeBps(PeakNavToday - nav, PeakNavToday);
        WeeklyDrawdownBps   = SafeBps(WeekHwmNav - nav, WeekHwmNav);

        // Kill-switch evaluation. Weekly is sticky (manual reset). Daily auto-resets
        // at the daily roll. Once set, RMM will block new entries and (on first
        // detection) the algorithm will flatten via SupervisorRmm.ApplyKillSwitch.
        if (!WeeklyKilled && WeeklyDrawdownBps >= _cfg.MaxWeeklyDrawdownBps)
        {
            WeeklyKilled = true;
            KillReason   = $"weekly-dd>={_cfg.MaxWeeklyDrawdownBps}bps";
        }
        if (!DailyKilled && DailyPnLBps <= -_cfg.MaxDailyLossBps)
        {
            DailyKilled = true;
            KillReason ??= $"daily-loss>={_cfg.MaxDailyLossBps}bps";
        }
        if (!DailyKilled && IntradayDrawdownBps >= _cfg.KillSwitchDrawdownBps)
        {
            DailyKilled = true;
            KillReason ??= $"intraday-dd>={_cfg.KillSwitchDrawdownBps}bps";
        }
    }

    /// <summary>
    /// Re-compute open-risk total in CURRENT-equity bps. Called inside PCM before
    /// it sizes a new trade, and inside RMM Tick. O(positions).
    /// </summary>
    public void RecomputeOpenRisk(QCAlgorithm algo)
    {
        var nav = algo.Portfolio.TotalPortfolioValue;
        decimal total = 0m;
        int count = 0;
        foreach (var p in OpenPositions.Values)
        {
            total += p.RiskAtStopAccountCcy;
            count++;
        }
        OpenRiskBps = SafeBps(total, nav);
        OpenPositionCount = count;
    }

    /// <summary>
    /// Order-fill hook. Wired from the algorithm's OnOrderEvent. Maintains
    /// OpenPositions + ConsecutiveLosses. PnL is read from algo.Portfolio so we
    /// don't double-count partial fills.
    /// </summary>
    public void OnOrderEvent(QCAlgorithm algo, OrderEvent evt)
    {
        if (evt.Status != OrderStatus.Filled && evt.Status != OrderStatus.PartiallyFilled)
            return;

        var sym = evt.Symbol;
        var holding = algo.Portfolio[sym];

        if (holding.Invested)
        {
            // Opened or added to a position. The algorithm's OnOrderEvent runs first
            // and calls TrackEntryFilled (looking up PCM.Pending) to populate
            // OpenPositions with the frozen risk-at-stop. This fallback only fires
            // for fills with no corresponding pending entry (manual orders, flatten).
            if (!OpenPositions.ContainsKey(sym))
            {
                // Defensive: if a fill arrives without a pre-recorded entry (e.g. manual order),
                // fall back to a zero-risk record so cleanup still happens on flat.
                OpenPositions[sym] = new OpenPosition(sym, "Unknown",
                    holding.Quantity, holding.AveragePrice, holding.AveragePrice, 0m)
                {
                    OriginalStopPrice = holding.AveragePrice,
                };
            }
        }
        else
        {
            // Flat: position closed. Account PnL realized by LEAN already.
            if (OpenPositions.Remove(sym))
            {
                if (holding.LastTradeProfit < 0) ConsecutiveLosses++;
                else if (holding.LastTradeProfit > 0) ConsecutiveLosses = 0;
            }
        }
    }

    /// <summary>
    /// Called by RMM at approval time — increments the per-strategy daily counter
    /// (which gates MaxPerStrategyTradesPerDay) but does NOT populate OpenPositions.
    /// "Approved" is the right unit for the cap: it counts submitted intent so a
    /// burst of approvals can't all squeeze through before any fill arrives.
    /// </summary>
    public void TrackEntryApproved(string sourceModel)
    {
        if (!TradesTodayByStrategy.TryAdd(sourceModel, 1))
            TradesTodayByStrategy[sourceModel]++;
    }

    /// <summary>
    /// Called by the algorithm's OnOrderEvent on the FIRST Fill of a new position.
    /// Populates OpenPositions with the frozen risk-at-stop from the pending entry
    /// so OpenRiskBps reflects only positions the broker actually filled — not
    /// approved-but-never-filled targets (which would leak phantom heat forever).
    /// </summary>
    public void TrackEntryFilled(Symbol symbol, string sourceModel, decimal quantity,
                                 decimal entry, decimal stop, decimal riskAtStopAccountCcy,
                                 decimal breakevenTriggerMfeR = 0m)
    {
        OpenPositions[symbol] = new OpenPosition(symbol, sourceModel,
            quantity, entry, stop, riskAtStopAccountCcy)
        {
            OriginalStopPrice = stop,
            BreakevenTriggerMfeR = breakevenTriggerMfeR,
        };
    }

    /// <summary>Manual reset for the weekly kill switch.</summary>
    public void ResetWeekly(QCAlgorithm algo)
    {
        WeeklyKilled = false;
        if (!DailyKilled) KillReason = null;
        WeekHwmNav = algo.Portfolio.TotalPortfolioValue;
        LastWeeklyResetUtc = algo.UtcTime;
    }

    private void MaybeRollDaily(DateTime utcNow, decimal nav)
    {
        // Roll when we cross the configured time-of-day boundary.
        var boundaryToday = utcNow.Date.Add(_cfg.DailyResetUtc);
        var lastBoundary = LastDailyResetUtc == DateTime.MinValue
            ? DateTime.MinValue
            : LastDailyResetUtc.Date.Add(_cfg.DailyResetUtc);

        if (utcNow >= boundaryToday && lastBoundary < boundaryToday)
        {
            StartOfDayEquity = nav;
            PeakNavToday     = nav;
            DailyKilled      = false;
            if (!WeeklyKilled) KillReason = null;
            TradesTodayByStrategy.Clear();
            LastDailyResetUtc = boundaryToday;
        }
        else if (StartOfDayEquity == 0m)
        {
            // First tick ever — seed.
            StartOfDayEquity = nav;
            PeakNavToday     = nav;
            LastDailyResetUtc = boundaryToday;
        }
    }

    private void MaybeRollWeekly(DateTime utcNow, decimal nav)
    {
        // Week starts Monday 00:00 UTC.
        var daysSinceMon = ((int)utcNow.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        var weekStart    = utcNow.Date.AddDays(-daysSinceMon);
        if (LastWeeklyResetUtc < weekStart)
        {
            WeekHwmNav = nav;
            LastWeeklyResetUtc = weekStart;
            // Weekly kill is sticky in production. Backtests opt-in to auto-clear
            // via SupervisorConfig.AutoResetWeeklyKill so one bad week doesn't
            // silently veto every subsequent signal for the rest of the run.
            if (_cfg.AutoResetWeeklyKill && WeeklyKilled)
            {
                WeeklyKilled = false;
                if (!DailyKilled) KillReason = null;
            }
        }
        else if (WeekHwmNav == 0m)
        {
            WeekHwmNav = nav;
            LastWeeklyResetUtc = weekStart;
        }
    }

    private static decimal SafeBps(decimal num, decimal den)
        => den <= 0m ? 0m : num / den * 10000m;
}

/// <summary>
/// One entry per currently-open symbol. <see cref="RiskAtStopAccountCcy"/> is the
/// per-position contribution to the "open risk heat" — computed once at entry and
/// frozen, so RiskState totals don't drift as price moves (the stop level is fixed).
/// </summary>
public sealed record OpenPosition(
    Symbol Symbol,
    string SourceModel,
    decimal Quantity,
    decimal EntryPrice,
    decimal StopPrice,
    decimal RiskAtStopAccountCcy
)
{
    // Original stop at fill time. Frozen — never mutated. Used to denominate
    // MFE in R-units after a BE shift moves StopPrice to entry (at which point
    // |Entry - StopPrice| would be zero and R-math would explode).
    public decimal OriginalStopPrice { get; init; }

    // Post-fill stop-management trigger, carried verbatim from the alpha's
    // Insight tag through PendingEntry. 0 = disabled.
    public decimal BreakevenTriggerMfeR { get; init; }

    // Running peak favorable excursion in R-units. Updated by Main.cs Tick.
    // Once it crosses BreakevenTriggerMfeR (and the trigger is > 0), the algorithm
    // mutates StopPrice to EntryPrice, re-syncs the bracket, and flips BeShifted
    // so the shift fires exactly once per position lifecycle.
    public decimal PeakFavorableExcursionR { get; set; }
    public bool BeShifted { get; set; }
}
