namespace ForexShop.Regime;

/// <summary>
/// Snapshot of the rolling absolute Pearson correlation matrix across the trading pairs.
/// Symmetric, diagonal = 1. Tickers are ordinal-sorted for stable indexing.
///
/// Lives on <see cref="IRegimeService.LatestCrossCorrelation"/> — published once per
/// <c>RefreshAll</c> alongside the per-symbol snapshots. RMM cluster-risk logic and any
/// alpha that wants to gate on "which pairs are currently moving together" reads it here
/// instead of recomputing.
/// </summary>
public sealed record CrossCorrelationMatrix(
    DateTime AsOf,
    IReadOnlyList<string> Tickers,
    IReadOnlyList<IReadOnlyList<decimal>> AbsCorr)
{
    /// <summary>|corr(a, b)| where a, b are ticker symbols. Returns 0 if either is unknown
    /// or the bucket isn't warm. Diagonal returns 1.</summary>
    public decimal AbsCorrOf(string tickerA, string tickerB)
    {
        var ia = IndexOf(tickerA);
        var ib = IndexOf(tickerB);
        if (ia < 0 || ib < 0) return 0m;
        return AbsCorr[ia][ib];
    }

    private int IndexOf(string ticker)
    {
        for (int i = 0; i < Tickers.Count; i++)
            if (string.Equals(Tickers[i], ticker, StringComparison.Ordinal)) return i;
        return -1;
    }
}
