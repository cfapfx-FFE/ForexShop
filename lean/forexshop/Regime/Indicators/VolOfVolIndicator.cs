using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// Volatility-of-volatility: rolling population standard deviation of the most recent
/// <c>window</c> ATR-percentile values. Distinguishes "high but stable vol" (small VoV) from
/// "vol regime is shifting right now" (large VoV) — useful for sizing decisions that should
/// shrink during regime transitions.
///
/// Input is the AtrPercentile reading after each M15 bar. Window is bar-count, not days
/// (default 20 ≈ 5 hours of M15). Returns NaN until full.
/// </summary>
public sealed class VolOfVolIndicator
{
    private readonly CircularBuffer _buf;

    public VolOfVolIndicator(int window)
    {
        if (window < 3) throw new ArgumentOutOfRangeException(nameof(window));
        _buf = new CircularBuffer(window);
    }

    public bool IsReady => _buf.IsFull;
    public double Current { get; private set; } = double.NaN;

    public void Update(double atrPercentile)
    {
        if (!double.IsFinite(atrPercentile)) return;   // skip stale readings
        _buf.Push(atrPercentile);
        if (!_buf.IsFull) { Current = double.NaN; return; }
        var variance = Stats.VariancePop(_buf.ToArrayOldestFirst());
        Current = double.IsFinite(variance) && variance >= 0
            ? System.Math.Sqrt(variance)
            : double.NaN;
    }

    public static void SelfCheck()
    {
        // 1. Constant input → VoV = 0.
        var ind = new VolOfVolIndicator(20);
        for (int i = 0; i < 25; i++) ind.Update(0.5);
        if (!ind.IsReady) throw new Exception("VolOfVol not ready");
        if (System.Math.Abs(ind.Current) > 1e-12)
            throw new Exception($"Constant input VoV expected 0, got {ind.Current}");

        // 2. Alternating 0/1 over a 20-window → std ≈ 0.5.
        var ind2 = new VolOfVolIndicator(20);
        for (int i = 0; i < 25; i++) ind2.Update(i % 2 == 0 ? 0.0 : 1.0);
        if (System.Math.Abs(ind2.Current - 0.5) > 1e-12)
            throw new Exception($"Alternating VoV expected 0.5, got {ind2.Current}");

        // 3. Stale (NaN) inputs are ignored — VoV stays at last computed value.
        var ind3 = new VolOfVolIndicator(20);
        for (int i = 0; i < 25; i++) ind3.Update(0.5);
        var before = ind3.Current;
        ind3.Update(double.NaN);
        if (ind3.Current != before)
            throw new Exception("VoV should ignore NaN updates and preserve last value");
    }
}
