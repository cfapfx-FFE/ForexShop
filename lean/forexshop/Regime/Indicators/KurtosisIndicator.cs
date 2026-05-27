using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// Rolling raw kurtosis of log-returns over a fixed window. Reported as the 4th central
/// moment divided by variance², so a normal distribution gives ≈ 3 (NOT "excess kurtosis").
///
/// Higher values = fatter tails = recent returns include outsized moves. Useful as a
/// "the market is jumpy right now" gate for position sizing and stop placement.
/// Returns NaN until the window is full or if variance is zero.
/// </summary>
public sealed class KurtosisIndicator
{
    private readonly CircularBuffer _returns;

    public KurtosisIndicator(int window)
    {
        if (window < 4) throw new ArgumentOutOfRangeException(nameof(window));
        _returns = new CircularBuffer(window);
    }

    public bool IsReady => _returns.IsFull;
    public double Current { get; private set; } = double.NaN;

    public void Update(double logReturn)
    {
        _returns.Push(logReturn);
        if (!_returns.IsFull) { Current = double.NaN; return; }
        Current = ComputeKurtosis(_returns.ToArrayOldestFirst());
    }

    public static double ComputeKurtosis(double[] xs)
    {
        if (xs.Length < 4) return double.NaN;
        double mean = 0;
        for (int i = 0; i < xs.Length; i++) mean += xs[i];
        mean /= xs.Length;

        double m2 = 0, m4 = 0;
        for (int i = 0; i < xs.Length; i++)
        {
            var d = xs[i] - mean;
            var d2 = d * d;
            m2 += d2;
            m4 += d2 * d2;
        }
        m2 /= xs.Length;
        m4 /= xs.Length;
        if (m2 <= 0) return double.NaN;
        return m4 / (m2 * m2);
    }

    public static void SelfCheck()
    {
        var rng = new Random(13);

        // 1. ~Normal returns → kurtosis ≈ 3 (small-sample bias makes this lower; tol 1.5).
        var normal = new double[400];
        for (int i = 0; i < normal.Length; i++)
        {
            // Box-Muller for a deterministic normal sample.
            double u1 = (rng.NextDouble() + 1e-12);
            double u2 = rng.NextDouble();
            normal[i] = System.Math.Sqrt(-2 * System.Math.Log(u1))
                      * System.Math.Cos(2 * System.Math.PI * u2);
        }
        var kN = KurtosisIndicator.ComputeKurtosis(normal);
        if (System.Math.Abs(kN - 3.0) > 1.5)
            throw new Exception($"Kurtosis on normal: got {kN:F2}, expected ~3.0±1.5");

        // 2. Heavy-tailed: a few outliers in an otherwise small series → kurtosis > 5.
        var heavy = new double[100];
        for (int i = 0; i < heavy.Length; i++) heavy[i] = (rng.NextDouble() - 0.5) * 0.1;
        heavy[10] = 5.0;  heavy[40] = -5.0;  heavy[70] = 6.0;
        var kH = KurtosisIndicator.ComputeKurtosis(heavy);
        if (kH < 5.0)
            throw new Exception($"Kurtosis on heavy-tailed: got {kH:F2}, expected >5.0");

        // 3. Uniform-ish (alternating ±constant) → kurtosis ≈ 1 (platykurtic).
        var alt = new double[100];
        for (int i = 0; i < alt.Length; i++) alt[i] = i % 2 == 0 ? 1 : -1;
        var kA = KurtosisIndicator.ComputeKurtosis(alt);
        if (System.Math.Abs(kA - 1.0) > 0.1)
            throw new Exception($"Kurtosis on ±1 alternating: got {kA:F2}, expected ~1.0");
    }
}
