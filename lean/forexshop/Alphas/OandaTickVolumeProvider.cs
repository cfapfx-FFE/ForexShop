using ForexShop.Regime.Data;
using QuantConnect;

namespace ForexShop.Alphas;

/// <summary>
/// VWAP weighting from OANDA's M1 tick-count sidecar. Tick count = number of
/// price updates per minute — the standard FX practitioner proxy for "volume"
/// when no executed-volume feed is available. Same broker as execution, so the
/// activity profile that drives the VWAP matches what the live book would have seen.
/// </summary>
public sealed class OandaTickVolumeProvider : IBarVolumeProvider
{
    private readonly TickVolumeStore _store;
    private readonly HashSet<string> _loaded;

    public OandaTickVolumeProvider(TickVolumeStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _loaded = new HashSet<string>(store.LoadedTickers, StringComparer.Ordinal);
    }

    public string Name => "oanda-tick";

    public bool IsAvailable(Symbol symbol) => _loaded.Contains(symbol.Value);

    public double GetBarVolume(Symbol symbol, DateTime fromUtc, DateTime toUtc)
        => _store.SumOver(symbol.Value, fromUtc, toUtc);
}
