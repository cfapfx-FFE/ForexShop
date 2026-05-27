namespace ForexShop.Alphas;

/// <summary>
/// All knobs for <see cref="VwapReversionAlpha"/>. Defaults match the brief; every
/// regime-gate threshold is exposed so walk-forward can sweep them. No magic numbers
/// in the alpha body — anything that's a candidate for optimization lives here.
/// </summary>
public sealed record VwapReversionConfig
{
    // --- Bar timeframe (M5 or M15) ----------------------------------------------
    // Default M15 per the brief. M5 reacts faster but eats more spread.
    public TimeSpan BarPeriod { get; init; } = TimeSpan.FromMinutes(15);

    // --- VWAP anchor + trading window (UTC) ------------------------------------
    // Frankfurt open = 07:00 UTC. VWAP resets each day at this time.
    // TradingWindowEndUtc bounds the insight auto-expiry: per the brief, positions
    // exit at session close (21:00 UTC). Entry-side "is the market open?" gating
    // is the regime classifier's job (Session == OutsideHours), NOT this field.
    public TimeSpan VwapAnchorUtc { get; init; } = new(7, 0, 0);
    public TimeSpan TradingWindowEndUtc { get; init; } = new(21, 0, 0);

    // --- Entry trigger ----------------------------------------------------------
    // σ-band threshold for the "extended" leg before the confirmation candle.
    public decimal EntrySigmaMultiple { get; init; } = 2.0m;

    // Confirmation candle: close must lie in the half of the candle's range
    // pointing back toward VWAP, AND body/range ratio must be ≥ this.
    public decimal ConfirmationMinBodyToRangeRatio { get; init; } = 0.4m;

    // --- Stop / target ----------------------------------------------------------
    // Stop = whichever-is-farther-from-entry(
    //          armed-extreme ± StopBufferAtrFraction*ATR ,
    //          entry         ± MinStopDistanceAtr   *ATR )
    // ATR is computed locally in the alpha (RegimeSnapshot only exposes
    // AtrPercentile/Bucket, not a raw ATR level). The floor was added after the
    // first Phase-2 analysis showed 86% of trades hit their stop with median
    // loser MAE = -0.99R — the structural buffer alone (0.1 ATR past the wick)
    // was too tight on small trigger candles.
    public decimal StopBufferAtrFraction { get; init; } = 0.50m;
    public decimal MinStopDistanceAtr    { get; init; } = 1.0m;

    // --- Breakeven shift (post-fill stop management) ----------------------------
    // Once the position's peak MFE in R-units crosses this threshold, the algorithm
    // mutates OpenPosition.StopPrice to the entry price and re-syncs the bracket
    // (Main.cs Schedule.On 1-min Tick → SyncBracketStop). Set to 0 to disable.
    // Default 1.0 after the +0.5R experiment showed amputation cost ≈ scratch
    // savings (signal-flip winners halved from 69→34 because winners' paths
    // routinely retrace through entry before resolving). Phase-2 decomposition:
    //   • At +0.5R: 80/204 stops convert to scratches, but 35 winners amputated → wash
    //   • At +1.0R: 57/204 stops convert, fewer winners hit BE on the way up
    //     (winners' median MFE is +2.43R, so a +1R retrace tolerance is well
    //     inside the winner envelope).
    // This is post-fill management, NOT a delay on the initial stop (which is
    // placed atomically with entry per OnOrderEvent → SyncBracketStop).
    public decimal BreakevenTriggerMfeR { get; init; } = 1.0m;

    // Period for the local ATR (simple-mean TR). Default matches the regime
    // config default (20) so the two definitions stay aligned.
    public int AtrPeriod { get; init; } = 20;

    // Target picker: VWAP-touch OR 2R, whichever gives better R:R at entry.
    // Multiple is configurable in case we want to A/B 1.5R / 3R later.
    public decimal RewardMultipleR { get; init; } = 2.0m;

    // --- Regime gating (alpha consults RegimeSnapshot; does not recompute) -----
    // Skip entry if the snapshot reports any of:
    //   • NewsBlackout
    //   • AtrPercentile > SkipIfAtrPercentileAbove  (vol too extreme for mean reversion)
    //   • Kind != MeanReverting                     (centralized in RegimeService;
    //       threshold lives on RegimeConfig.HurstMeanRevertingBelow)
    //   • SpreadPercentile > SkipIfSpreadPercentileAbove
    //   • IsStale
    //
    // ATR uses the RAW snapshot percentile (not AtrBucket) so this alpha can be
    // walk-forward-tuned independently of the global AtrBucketHigh threshold that
    // other consumers rely on. Default 0.66 matches the regime config's bucket
    // boundary so the out-of-the-box behavior is unchanged.
    public decimal SkipIfAtrPercentileAbove { get; init; } = 0.66m;
    public decimal SkipIfSpreadPercentileAbove { get; init; } = 0.80m;
    public bool RespectNewsBlackout { get; init; } = true;
    public bool SkipOnStaleRegime { get; init; } = true;

    // --- OFI (Order-Flow Imbalance) modulation ---------------------------------
    // Reads RegimeSnapshot.OrderFlowImbalanceSign + OrderFlowImbalancePercentile.
    // Alignment semantics: for a LONG reversion (extension below VWAP, target up),
    // bid-heavy posted liquidity (sign = -1) is CONFIRMING; ask-heavy (sign = +1)
    // is CONFLICTING. Mirrored for shorts. sign = 0 means balanced or stale → no info.
    //
    // Confidence: base + boost·pct (confirming) or base - penalty·pct (conflicting),
    // clamped to [ConfidenceFloor, 1.0]. When sign = 0, confidence = Base.
    public decimal OfiBaseConfidence { get; init; } = 0.7m;
    public decimal OfiConfidenceBoost { get; init; } = 0.3m;
    public decimal OfiConfidencePenalty { get; init; } = 0.5m;
    public decimal OfiConfidenceFloor { get; init; } = 0.1m;

    // Optional hard skip: drop the trade entirely if OFI is strongly conflicting.
    // Trips only when sign conflicts AND percentile > this threshold. Default 1.01
    // = effectively off (percentile is in [0,1]); set 0.9 to enable a strict gate.
    public decimal OfiHardSkipPercentileAbove { get; init; } = 1.01m;

    // --- Insight ----------------------------------------------------------------
    // SourceModel string the RMM dispatches per-strategy caps on (ARCHITECTURE.md).
    public const string SourceModelName = "VwapReversion";

    // Insight.Period is computed per-emission as (TradingWindowEndUtc - bar.EndTime)
    // so the insight auto-expires at session close (21:00 UTC), matching the brief's
    // "exit on session close if neither stop nor target hit" rule. This ceiling caps
    // it for degenerate cases (clock skew, late-day entries that would otherwise
    // produce zero/negative periods).
    public TimeSpan MaxInsightPeriod { get; init; } = TimeSpan.FromHours(14);

    public static VwapReversionConfig Default { get; } = new();
}
