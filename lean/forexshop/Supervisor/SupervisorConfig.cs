namespace ForexShop.Supervisor;

/// <summary>
/// All PCM + RMM knobs in one place. Defaults are the reconciled values in
/// ARCHITECTURE.md §Risk limits. No magic numbers in pipeline code.
/// </summary>
public sealed record SupervisorConfig
{
    // ---- Position sizing (PCM) ---------------------------------------------------
    public decimal MaxRiskPerTradeBps    { get; init; } = 50m;   // 0.5% of equity per trade
    public decimal MaxOpenRiskHeatBps    { get; init; } = 200m;  // 2% total open risk at stop
    public decimal MinRiskPerTradeBps    { get; init; } = 5m;    // below this after scaling -> reject
    public decimal CorrelationThreshold  { get; init; } = 0.7m;  // |ρ| above which discount applies
    public decimal CorrelationDiscount   { get; init; } = 0.5m;  // multiply size by this when triggered
    public decimal NullConfidenceDefault { get; init; } = 1.0m;  // TrendPullback emits null -> treat as full

    // ---- Concurrency caps (RMM) --------------------------------------------------
    public int MaxConcurrentPositions    { get; init; } = 5;     // tail backstop
    public int MaxPerPairConcurrent      { get; init; } = 1;     // no pyramiding

    // ---- Kill switches (RMM) -----------------------------------------------------
    public decimal MaxDailyLossBps             { get; init; } = 200m;  // realized; resets at 07:00 UTC
    public decimal KillSwitchDrawdownBps       { get; init; } = 300m;  // intraday peak-to-trough; resets at 07:00 UTC
    public decimal MaxWeeklyDrawdownBps        { get; init; } = 400m;  // from start-of-week HWM; MANUAL reset

    // Auto-clear the weekly kill on the Monday roll. Production: false (sticky =
    // a human looks at the account before trading resumes). Backtest: true, so
    // one bad week doesn't silently veto every subsequent signal for the rest of
    // the run (this is what masked 3+ months of Phase-2 data on the 2025-12-12 trip).
    public bool    AutoResetWeeklyKill         { get; init; } = false;

    // ---- Veto thresholds (RMM) ---------------------------------------------------
    public decimal SpreadPercentileVetoMax     { get; init; } = 0.9m;
    public bool    RecheckNewsAtFill           { get; init; } = true;
    public bool    RecheckRegimeStaleAtFill    { get; init; } = true;

    // ---- Per-strategy daily-trade caps -------------------------------------------
    // Key = Insight.SourceModel ("VwapReversion","TrendPullback"). Resets at 07:00 UTC.
    public IReadOnlyDictionary<string, int> MaxPerStrategyTradesPerDay { get; init; } =
        new Dictionary<string, int>
        {
            ["VwapReversion"] = 3,
            ["TrendPullback"] = 4,
        };

    // ---- Session ----------------------------------------------------------------
    // Daily-loss + intraday DD counters roll over at this UTC time-of-day.
    public TimeSpan DailyResetUtc { get; init; } = new(7, 0, 0);

    public static SupervisorConfig Default { get; } = new();

    /// <summary>
    /// Backtest preset. Loosens kill switches so a single bad week can't freeze a
    /// multi-month run before edge can be measured. Per ARCHITECTURE.md §Risk limits:
    /// production uses <see cref="Default"/>; backtests use this. All other knobs
    /// (sizing, heat cap, per-strategy caps) are identical so post-hoc PF/expectancy
    /// remains apples-to-apples with live.
    /// </summary>
    public static SupervisorConfig Backtest { get; } = new()
    {
        MaxDailyLossBps       = 500m,   // 5% daily (was 200) — only as last-resort
        KillSwitchDrawdownBps = 600m,   // 6% intraday (was 300)
        MaxWeeklyDrawdownBps  = 1000m,  // 10% weekly (was 400)
        AutoResetWeeklyKill   = true,   // backtest: clear on Monday roll
    };
}
