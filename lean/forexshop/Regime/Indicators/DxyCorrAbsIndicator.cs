using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// |Pearson correlation| between a symbol's M15 log-returns and the synthetic DXY's M15
/// log-returns, over the last N synchronized observations.
///
/// "Synchronized" = both values were available at the same bar time. The caller (RegimeService)
/// is responsible for only pushing when a fully-formed DXY return existed for that bar.
/// </summary>
public sealed class DxyCorrAbsIndicator
{
    private readonly CircularBuffer _pair;
    private readonly CircularBuffer _dxy;

    public DxyCorrAbsIndicator(int window)
    {
        if (window < 3) throw new ArgumentOutOfRangeException(nameof(window));
        _pair = new CircularBuffer(window);
        _dxy  = new CircularBuffer(window);
    }

    public bool IsReady => _pair.IsFull && _dxy.IsFull;
    public double Current { get; private set; } = double.NaN;

    public void Update(double pairLogReturn, double dxyLogReturn)
    {
        _pair.Push(pairLogReturn);
        _dxy.Push(dxyLogReturn);
        if (!IsReady) { Current = double.NaN; return; }

        var r = Stats.Pearson(_pair.ToArrayOldestFirst(), _dxy.ToArrayOldestFirst());
        Current = double.IsNaN(r) ? double.NaN : System.Math.Abs(r);
    }

    public static void SelfCheck()
    {
        var rng = new Random(11);

        // 1. Identical series → |corr| = 1.
        var same = new DxyCorrAbsIndicator(60);
        for (int i = 0; i < 60; i++)
        {
            var x = (rng.NextDouble() - 0.5);
            same.Update(x, x);
        }
        if (System.Math.Abs(same.Current - 1.0) > 1e-9)
            throw new Exception($"Identical series |corr| expected 1.0, got {same.Current}");

        // 2. Sign-flipped series → |corr| still = 1.
        var flipped = new DxyCorrAbsIndicator(60);
        for (int i = 0; i < 60; i++)
        {
            var x = (rng.NextDouble() - 0.5);
            flipped.Update(x, -x);
        }
        if (System.Math.Abs(flipped.Current - 1.0) > 1e-9)
            throw new Exception($"Sign-flipped |corr| expected 1.0, got {flipped.Current}");

        // 3. Independent series → |corr| small (tolerance 0.30 at n=60).
        var indep = new DxyCorrAbsIndicator(60);
        for (int i = 0; i < 60; i++)
            indep.Update((rng.NextDouble() - 0.5), (rng.NextDouble() - 0.5));
        if (indep.Current > 0.30)
            throw new Exception($"Independent |corr| expected <0.30, got {indep.Current}");
    }
}
