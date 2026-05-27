namespace ForexShop.Alphas;

/// <summary>
/// All knobs for <see cref="TrendPullbackAlpha"/>. Defaults match the strategy brief;
/// every regime-gate threshold and rejection-candle parameter is exposed so walk-forward
/// can sweep them. No magic numbers in the alpha body.
/// </summary>
public sealed record TrendPullbackConfig
{
    // --- Timeframes -------------------------------------------------------------
    // Entry trigger lives on M15; trend direction + strength filter on H1 and H4.
    // All three timeframes are consolidated from the base M1 OANDA subscription.
    public TimeSpan EntryBarPeriod { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan HtfFastPeriod { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan HtfSlowPeriod { get; init; } = TimeSpan.FromHours(4);

    // --- Trend filter (HTF) -----------------------------------------------------
    // 20 EMA on both H1 and H4. "Slope" = sign of (EMA_now - EMA_{SlopeLookback ago}).
    // Both HTFs must slope the SAME direction, AND H1 close must sit on the correct
    // side of its 20 EMA, for the trend gate to pass.
    public int HtfEmaPeriod { get; init; } = 20;

    // Number of HTF bars used to measure slope. 3 H1 bars = 3h direction; 3 H4 bars = 12h.
    public int HtfSlopeLookback { get; init; } = 3;

    // H1 ADX trend-strength threshold. Below this we consider the trend "weak" and skip.
    public int HtfAdxPeriod { get; init; } = 14;
    public decimal HtfAdxMin { get; init; } = 25m;

    // --- M15 entry trigger ------------------------------------------------------
    // Pullback to M15 20 EMA — "touch or cross" within this fraction of ATR.
    public int EntryEmaPeriod { get; init; } = 20;
    public decimal PullbackTouchAtrFraction { get; init; } = 0.25m;

    // Rejection candle definition. Both must hold on the entry bar:
    //   • Wick on the rejection side ≥ WickToBodyRatio × |body|.
    //   • Close in the top CloseLocationFraction of range for longs (bottom for shorts).
    public decimal RejectionWickToBodyRatio { get; init; } = 1.5m;
    public decimal RejectionCloseLocationFraction { get; init; } = 0.30m;

    // --- Stop / target ----------------------------------------------------------
    // Stop = whichever-is-farther-from-entry(
    //          rejection-extreme ± StopBufferAtrFraction*ATR ,
    //          entry             ± MinStopDistanceAtr   *ATR )
    // Mirrors VwapReversion's stop contract — see that config for the analysis
    // (Phase-2 first run: 86% stop-out rate, median loser MAE = -0.99R, structural
    // buffer too tight on small trigger candles).
    public int AtrPeriod { get; init; } = 20;
    public decimal StopBufferAtrFraction { get; init; } = 0.50m;
    public decimal MinStopDistanceAtr    { get; init; } = 1.0m;

    // Target picker: fixed R-multiple OR prior M15 swing high/low, whichever gives
    // BETTER R:R at entry (mirroring VwapReversion's two-option pattern).
    public decimal RewardMultipleR { get; init; } = 2.0m;
    // Look back this many M15 bars for the prior swing extreme.
    public int SwingLookbackBars { get; init; } = 20;

    // --- Trailing breakeven (the "silent killer of expectancy") ----------------
    // Default ON per the brief, but trivially A/B-testable: flip TrailToBreakevenAfter1R
    // to false in a config override and the alpha emits identical setups with no trail.
    // RMM/PCM don't see this knob — trailing is communicated to the executor via the
    // Insight tag ("trailBe1R": true/false).
    public bool TrailToBreakevenAfter1R { get; init; } = true;

    // --- Regime gating (alpha consults RegimeSnapshot; does not recompute) -----
    // Skip entry if the snapshot reports any of:
    //   • IsStale
    //   • NewsBlackout
    //   • AtrBucket == Low          (dead market — trend won't develop)
    //   • Kind != Trending          (centralized in RegimeService; threshold lives on
    //                                RegimeConfig.HurstTrendingAbove)
    //   • Session == OutsideHours
    //
    // ATR gate uses the BUCKET (not raw percentile) — TrendPullback wants "alive market",
    // which is a coarse distinction better expressed as the bucket. VwapReversion uses
    // the raw percentile because its gate is a continuous threshold sweep; the two
    // alphas intentionally differ on this.
    public bool RespectNewsBlackout { get; init; } = true;
    public bool SkipOnStaleRegime { get; init; } = true;
    public bool SkipIfAtrBucketLow { get; init; } = true;

    // --- Insight ----------------------------------------------------------------
    // SourceModel string the RMM dispatches per-strategy caps on (ARCHITECTURE.md).
    public const string SourceModelName = "TrendPullback";

    // Insight auto-expires at session close (21:00 UTC) — same convention as
    // VwapReversion. Ceiling caps late-day entries.
    public TimeSpan TradingWindowEndUtc { get; init; } = new(21, 0, 0);
    public TimeSpan MaxInsightPeriod { get; init; } = TimeSpan.FromHours(14);

    public static TrendPullbackConfig Default { get; } = new();
}
