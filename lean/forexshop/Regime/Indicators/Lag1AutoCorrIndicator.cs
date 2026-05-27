using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// Rolling Pearson correlation between r[t] and r[t-1] over the last N log-returns.
/// Recomputed from the window each bar — cheap at n=100 and avoids the numerical drift of
/// incremental Welford-on-pairs. NaN until the window is full.
/// </summary>
public sealed class Lag1AutoCorrIndicator
{
    private readonly CircularBuffer _returns;

    public Lag1AutoCorrIndicator(int window)
    {
        if (window < 3) throw new ArgumentOutOfRangeException(nameof(window));
        _returns = new CircularBuffer(window);
    }

    public bool IsReady => _returns.IsFull;
    public double Current { get; private set; } = double.NaN;

    public void Update(double logReturn)
    {
        _returns.Push(logReturn);
        if (!_returns.IsFull) { Current = double.NaN; return; }

        var arr = _returns.ToArrayOldestFirst();
        var a = arr.AsSpan(1);            // r[1..n-1]
        var b = arr.AsSpan(0, arr.Length - 1);  // r[0..n-2]
        Current = Stats.Pearson(a, b);
    }

    public static void SelfCheck()
    {
        var rng = new Random(7);

        // 1. IID noise → autocorr ≈ 0 (tolerance 0.20 at n=100).
        var ind = new Lag1AutoCorrIndicator(100);
        for (int i = 0; i < 100; i++) ind.Update((rng.NextDouble() - 0.5) * 2);
        if (!ind.IsReady) throw new Exception("Lag1AC not ready");
        if (System.Math.Abs(ind.Current) > 0.20)
            throw new Exception($"Lag1AC on IID: got {ind.Current:F3}, expected ~0");

        // 2. AR(1) with ρ=0.5 → autocorr ≈ 0.5 (tolerance 0.15).
        var ind2 = new Lag1AutoCorrIndicator(200);
        double prev = 0;
        for (int i = 0; i < 200; i++)
        {
            var eps = (rng.NextDouble() - 0.5) * 2;
            var x = 0.5 * prev + eps;
            ind2.Update(x);
            prev = x;
        }
        if (System.Math.Abs(ind2.Current - 0.5) > 0.15)
            throw new Exception($"Lag1AC on AR(1,0.5): got {ind2.Current:F3}, expected ~0.5");
    }
}
