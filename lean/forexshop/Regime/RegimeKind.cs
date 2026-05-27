namespace ForexShop.Regime;

/// <summary>
/// Single source of truth for "what kind of regime is this pair in right now."
/// Computed once in <c>RegimeService</c> from <c>HurstExponent</c> and exposed via
/// <c>RegimeSnapshot.Kind</c>. Alphas gate on this enum rather than re-deriving
/// their own threshold checks — guarantees mutual exclusion (a pair cannot be in
/// both <see cref="MeanReverting"/> and <see cref="Trending"/> at the same bar)
/// so VwapReversion and TrendPullback can never fire opposing insights on the
/// same symbol at the same time.
///
/// Thresholds live on <c>RegimeConfig</c> (<c>HurstMeanRevertingBelow</c>,
/// <c>HurstTrendingAbove</c>) so they're calibrated in one place and the
/// <see cref="Choppy"/> band (between the two) is explicit, not accidental.
/// </summary>
public enum RegimeKind
{
    /// <summary>Snapshot under-warm or non-finite — neither alpha should trade.</summary>
    Unknown,
    /// <summary>Hurst &lt; <c>HurstMeanRevertingBelow</c>. VwapReversion only.</summary>
    MeanReverting,
    /// <summary>Between the two thresholds. Neither alpha trades.</summary>
    Choppy,
    /// <summary>Hurst &gt; <c>HurstTrendingAbove</c>. TrendPullback only.</summary>
    Trending,
}
