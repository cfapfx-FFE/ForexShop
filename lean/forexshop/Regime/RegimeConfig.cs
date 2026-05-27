namespace ForexShop.Regime;

/// <summary>
/// All regime-classifier knobs in one place. No magic numbers in indicator code.
/// Defaults are the values agreed in ARCHITECTURE.md + the reconciliation discussion.
/// </summary>
public sealed record RegimeConfig
{
    // ATR
    public int AtrPeriod { get; init; } = 20;
    public int AtrPercentileWindow { get; init; } = 252;     // M15 bars
    public decimal AtrBucketLow { get; init; } = 0.33m;
    public decimal AtrBucketHigh { get; init; } = 0.66m;

    // Hurst (DFA-1)
    public int HurstWindow { get; init; } = 100;
    public int[] HurstScales { get; init; } = new[] { 8, 10, 13, 16, 20, 25, 32, 40, 50 };
    // RegimeKind partition. Hurst < below → MeanReverting, > above → Trending,
    // strictly between → Choppy (no trading). Must satisfy below ≤ above; below == above
    // collapses the Choppy band entirely (no grey zone).
    public decimal HurstMeanRevertingBelow { get; init; } = 0.45m;
    public decimal HurstTrendingAbove      { get; init; } = 0.55m;

    // ADX (Wilder, trend strength)
    public int AdxPeriod { get; init; } = 14;

    // Trending Kind requires BOTH high Hurst (persistence) AND high ADX
    // (directional strength). The Phase-2 forward-VR analysis showed ADX was the
    // single strongest forward-VR predictor (Q5 lifts median VR from 0.21 -> 1.04
    // — a 0.83 spread, ~2.4x Hurst's 0.34 spread); without an ADX gate, Hurst-only
    // Trending labels caught weak/transient persistence that didn't translate into
    // forward trending behavior.
    // Threshold tuning: 25 (the Wilder classic) gave Trending purity ~50%; 30
    // (≈40th percentile of ADX, top ~60% of bars) lifts purity to ~55% while
    // retaining ~80% of the Trending sample. Conditional analysis showed an
    // additional +13pp purity available at ADX≥41 (Q5) but at the cost of
    // shrinking the bucket too far (~300/pair) — postponed pending trade-side
    // evidence from a revived TrendPullback.
    public decimal AdxTrendingMin { get; init; } = 30m;

    // MeanReverting Kind sub-gate: require LOW ADX in addition to low Hurst.
    // A market that is anti-persistent (low Hurst) AND directionally weak
    // (low ADX) is the purest mean-reverting case; an anti-persistent BUT
    // directionally strong market is "trending with frequent pullbacks" —
    // not what VwapReversion exploits. Conditional analysis: MR ∩ ADX-Q1
    // (within-MR bottom 20% = ADX<=15) lifts MR purity from 77% to 87%;
    // ADX<20 captures roughly Q1+Q2 (~40% of current MR sample, ~85% purity)
    // — the right purity/sample trade-off given VwapReversion's trade volume.
    public decimal AdxMeanRevertingMax { get; init; } = 20m;

    // Vol-of-vol: rolling std of recent AtrPercentile values
    public int VolOfVolWindow { get; init; } = 20;

    // Global vol: trailing window for percentile rank of ^VIX daily close
    public int GlobalVolPercentileWindow { get; init; } = 252;

    // Lag-1 autocorrelation + Kurtosis share the same returns window.
    public int Lag1AutoCorrWindow { get; init; } = 100;
    public int KurtosisWindow { get; init; } = 100;

    // Cross-pair correlation
    public int CrossPairCorrWindow { get; init; } = 60;

    // Range expansion: today's true range / mean(daily TR over N days)
    public int RangeExpansionDays { get; init; } = 20;

    // DXY |correlation| of log-returns
    public int DxyCorrWindow { get; init; } = 60;

    // Spread percentile: trailing N days, keyed by (HH:MM-of-day) bucket
    public int SpreadPercentileDays { get; init; } = 20;

    // Tick-volume percentile: same shape, separate window so they can diverge if needed
    public int TickVolumeDays { get; init; } = 20;

    // Order-Flow Imbalance percentile (Dukascopy bid/ask volume split). Same MOD-keyed shape.
    public int OrderFlowImbalanceDays { get; init; } = 20;

    // News blackout (±15 min around Tier-1 event; see ARCHITECTURE.md §Risk limits).
    // Applied at alpha pre-filter (RegimeSnapshot.NewsBlackout) AND RMM re-check.
    public TimeSpan NewsBlackoutHalfWindow { get; init; } = TimeSpan.FromMinutes(15);

    // Trading window (UTC). Bars outside this window are still ingested but Session=OutsideHours.
    public TimeSpan TradingWindowStartUtc { get; init; } = new(7, 0, 0);
    public TimeSpan TradingWindowEndUtc   { get; init; } = new(21, 0, 0);

    // Pairs we trade. USDCAD doubles as both a DXY contributor and a trading pair
    // (RegimeService publishes a snapshot for it; the DXY synthesizer still consumes
    // its returns). USDSEK is the only pure data-only DXY contributor — configured
    // separately on the algorithm so the universe filter can exclude it.
    public string[] TradingPairs { get; init; } = new[]
    {
        "EURUSD", "GBPUSD", "AUDUSD", "USDJPY", "USDCHF", "EURGBP", "EURJPY", "USDCAD"
    };

    // ICE DXY weights. Sum = 1.000 (within rounding).
    public IReadOnlyDictionary<string, decimal> DxyWeights { get; init; } =
        new Dictionary<string, decimal>
        {
            ["EURUSD"] = 0.576m,
            ["USDJPY"] = 0.136m,
            ["GBPUSD"] = 0.119m,
            ["USDCAD"] = 0.091m,
            ["USDSEK"] = 0.042m,
            ["USDCHF"] = 0.036m,
        };

    public static RegimeConfig Default { get; } = new();
}
