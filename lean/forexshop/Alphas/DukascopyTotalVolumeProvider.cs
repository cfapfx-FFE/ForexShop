using ForexShop.Regime.Data;
using QuantConnect;

namespace ForexShop.Alphas;

/// <summary>
/// VWAP weighting from Dukascopy's M1 bid+ask posted-volume sidecar. Returns
/// total posted liquidity (bid_vol + ask_vol) — the directional split is kept
/// for the OFI signal exposed on RegimeSnapshot and is intentionally NOT mixed
/// into the VWAP weight, which is a pure activity measure.
///
/// Cross-broker note: Dukascopy is an ECN feed; OANDA is retail. The two activity
/// profiles can diverge, especially during news. Use this provider primarily to
/// A/B against the OANDA tick-count provider so we can quantify the divergence
/// before relying on either in production.
/// </summary>
public sealed class DukascopyTotalVolumeProvider : IBarVolumeProvider
{
    private readonly DukascopyVolumeStore _store;
    private readonly HashSet<string> _loaded;

    public DukascopyTotalVolumeProvider(DukascopyVolumeStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _loaded = new HashSet<string>(store.LoadedTickers, StringComparer.Ordinal);
    }

    public string Name => "dukascopy-total";

    public bool IsAvailable(Symbol symbol) => _loaded.Contains(symbol.Value);

    public double GetBarVolume(Symbol symbol, DateTime fromUtc, DateTime toUtc)
    {
        var v = _store.SumOver(symbol.Value, fromUtc, toUtc);
        return v.BidVol + v.AskVol;
    }
}
