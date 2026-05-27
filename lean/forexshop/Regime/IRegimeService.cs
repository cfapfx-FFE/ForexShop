using QuantConnect;
using QuantConnect.Data.Market;

namespace ForexShop.Regime;

/// <summary>
/// Shared-state interface injected into alpha and risk models.
/// READ path is lock-free and side-effect free.
/// WRITE path is owned by the algorithm; alphas/RMM must never call it.
/// </summary>
public interface IRegimeService
{
    // --- READ path (alphas + RMM) ------------------------------------------------
    bool TryGet(Symbol symbol, out RegimeSnapshot snapshot);
    IReadOnlyDictionary<Symbol, RegimeSnapshot> Latest { get; }

    /// <summary>
    /// Latest cross-pair |corr| matrix across trading pairs. Null until RefreshAll has fired
    /// at least once. RMM cluster-risk logic reads this for live cluster definitions.
    /// </summary>
    CrossCorrelationMatrix? LatestCrossCorrelation { get; }

    /// <summary>
    /// Latest daily global-vol-environment reading (^VIX). Null until the first daily lookup
    /// succeeds. Daily resolution — only changes when the UTC date advances and the history
    /// file has a value for the new date.
    /// </summary>
    GlobalVolSnapshot? LatestGlobalVol { get; }

    // --- WRITE path (algorithm only) ---------------------------------------------
    /// <summary>Feed a freshly closed M15 bar for a trading-pair or DXY-only symbol.</summary>
    void OnM15Bar(Symbol symbol, QuoteBar bar);

    /// <summary>Recompute all snapshots. Called from a 15-min scheduled event after OnM15Bar.</summary>
    void RefreshAll(DateTime utcNow);

    // --- Observability -----------------------------------------------------------
    /// <summary>Fired once per symbol per RefreshAll. CSV exporter subscribes here.</summary>
    event Action<RegimeSnapshot>? SnapshotPublished;

    /// <summary>Fired once per RefreshAll, AFTER all SnapshotPublished events for that refresh.</summary>
    event Action<CrossCorrelationMatrix>? CrossCorrelationMatrixPublished;

    /// <summary>Fired only when a NEW UTC date has produced a global-vol reading (≤ 1/day).</summary>
    event Action<GlobalVolSnapshot>? GlobalVolPublished;
}
