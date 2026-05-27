namespace ForexShop.Regime;

/// <summary>
/// Daily global-volatility-environment reading. Published by <see cref="IRegimeService"/>
/// at most once per UTC date (the underlying source — ^VIX — only updates daily).
///
/// <see cref="Level"/> is the raw VIX close (annualized vol %).
/// <see cref="Percentile"/> is the rank vs the trailing <c>GlobalVolPercentileWindow</c>
/// trading days (default 252 ≈ 1 year), midrank in [0, 1].
///
/// This is a CROSS-ASSET signal, not FX-specific. ARCHITECTURE.md documents the substitution
/// rationale (CBOE discontinued ^EVZ in March 2025; ^VIX is the realistic free proxy).
/// </summary>
public sealed record GlobalVolSnapshot(
    DateTime AsOf,        // UTC date this reading is for
    decimal Level,        // raw index close
    decimal Percentile);  // 0..1 vs trailing window
