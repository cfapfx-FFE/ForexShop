using QuantConnect;

namespace ForexShop.Alphas;

/// <summary>
/// Volume weighting source for anchored-VWAP alphas. Abstracts over the two
/// available feeds (OANDA tick count and Dukascopy bid+ask posted volume) so
/// the alpha can A/B them with a single constructor swap.
///
/// Both feeds report broker-specific activity (FX has no consolidated tape), so
/// "volume" here is a relative-weight proxy, not market-wide turnover. See
/// ARCHITECTURE.md's external-data section for the full caveat list.
/// </summary>
public interface IBarVolumeProvider
{
    /// <summary>
    /// Short identifier used in logs / Tag fields. e.g. "oanda-tick", "dukascopy-total".
    /// </summary>
    string Name { get; }

    /// <summary>
    /// True iff this provider holds any data for <paramref name="symbol"/>. The alpha
    /// queries this once per symbol on OnSecuritiesChanged so a missing sidecar for one
    /// pair triggers equal-weight fallback for THAT pair only, not the whole strategy.
    /// </summary>
    bool IsAvailable(Symbol symbol);

    /// <summary>
    /// Sum of bar-weight units over the half-open interval [fromUtc, toUtc).
    /// Returns 0.0 when no data lies in the range (caller treats 0-weight bars as
    /// non-contributing to the weighted VWAP — see SymbolState.UpdateVwapAndAtr).
    /// </summary>
    double GetBarVolume(Symbol symbol, DateTime fromUtc, DateTime toUtc);
}
