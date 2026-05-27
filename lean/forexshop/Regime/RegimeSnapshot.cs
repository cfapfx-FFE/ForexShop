using QuantConnect;

namespace ForexShop.Regime;

/// <summary>
/// Immutable per-symbol regime fact-sheet published on each M15 close.
/// Alpha models consume this read-only. Never contains trade/no-trade decisions.
/// </summary>
public sealed record RegimeSnapshot(
    Symbol Symbol,
    DateTime AsOf,                  // UTC, bar end-time

    decimal AtrPercentile,          // 0..1 vs trailing AtrPercentileWindow
    AtrBucket AtrBucket,
    decimal VolOfVol,               // population std of last N AtrPercentile values; regime-shift signal

    decimal HurstExponent,          // [0,1], DFA-1 over HurstWindow

    decimal Adx,                    // 0..100, Wilder ADX over AdxPeriod (trend strength)

    decimal Lag1AutoCorr,           // [-1,1] over Lag1AutoCorrWindow

    decimal ReturnKurtosis,         // raw 4th moment / variance^2 (normal ≈ 3) over Lag1 window

    decimal RangeExpansionRatio,    // today's TR / mean daily TR over RangeExpansionDays

    Session Session,
    DayOfWeek DayOfWeek,

    decimal DxyCorrAbs,             // |corr| over DxyCorrWindow vs synthetic DXY

    decimal SpreadPercentile,       // 0..1 vs trailing SpreadPercentileDays at same minute-of-day

    decimal TickVolumePercentile,   // 0..1 vs trailing TickVolumeDays at same MOD; LIQUIDITY only (no direction)

    decimal OrderFlowImbalancePercentile, // 0..1 |OFI| midrank vs trailing OrderFlowImbalanceDays @ same MOD
    int OrderFlowImbalanceSign,           // -1 bid-heavy | 0 balanced/stale | +1 ask-heavy (Dukascopy)

    bool NewsBlackout,              // ±NewsBlackoutHalfWindow of a Tier-1 event

    bool IsStale,                   // any input under-warm or non-finite

    RegimeKind Kind                 // classifier output, single source of truth for alpha gating
);
