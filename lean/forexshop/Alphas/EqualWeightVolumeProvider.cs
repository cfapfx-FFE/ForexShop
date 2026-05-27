using QuantConnect;

namespace ForexShop.Alphas;

/// <summary>
/// Degenerate <see cref="IBarVolumeProvider"/> used when no tick-volume sidecar is
/// available at startup. Reports IsAvailable=false for every symbol so
/// <see cref="VwapReversionAlpha"/> takes its per-symbol equal-weight fallback
/// path (logged once at universe-add). Lets the alpha wire up unconditionally
/// instead of being skipped entirely when the sidecar is missing.
/// </summary>
public sealed class EqualWeightVolumeProvider : IBarVolumeProvider
{
    public string Name => "equal-weight";
    public bool IsAvailable(Symbol symbol) => false;
    public double GetBarVolume(Symbol symbol, DateTime fromUtc, DateTime toUtc) => 0.0;
}
