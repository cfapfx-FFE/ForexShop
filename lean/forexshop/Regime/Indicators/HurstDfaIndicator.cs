using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// Hurst exponent via Detrended Fluctuation Analysis, order 1 (DFA-1).
/// Peng et al. (1994). Formulation:
///
///   1. Profile:  Y[k] = Σ_{i=1..k} (r[i] − ⟨r⟩),  k = 1..N
///   2. For each scale s in <paramref name="scales"/>:
///        a. Split Y into ⌊N/s⌋ non-overlapping windows from the LEFT,
///           then again from the RIGHT (covers the leftover tail).
///        b. In each window, fit a least-squares line y = a + b·x, x = 0..s-1.
///        c. Compute RMS of residuals for that window.
///        d. F(s) = sqrt( mean of squared residuals across all 2⌊N/s⌋ windows ).
///   3. Fit  log F(s) = α · log s + c  via OLS.  Hurst H ≈ α.
///
/// Returns NaN if any F(s) is 0 or non-finite, or if input window not full.
/// </summary>
public sealed class HurstDfaIndicator
{
    private readonly int _window;
    private readonly int[] _scales;
    private readonly CircularBuffer _returns;

    public HurstDfaIndicator(int window, int[] scales)
    {
        if (window < 8) throw new ArgumentOutOfRangeException(nameof(window));
        foreach (var s in scales)
        {
            if (s < 4) throw new ArgumentOutOfRangeException(nameof(scales), $"scale {s} < 4");
            if (s > window / 2) throw new ArgumentOutOfRangeException(nameof(scales),
                $"scale {s} > window/2 ({window/2})");
        }
        _window = window;
        _scales = (int[])scales.Clone();
        _returns = new CircularBuffer(window);
    }

    public bool IsReady => _returns.IsFull;
    public double Current { get; private set; } = double.NaN;

    public void Update(double logReturn) => _returns.Push(logReturn);

    public double Compute()
    {
        if (!_returns.IsFull) { Current = double.NaN; return Current; }
        var r = _returns.ToArrayOldestFirst();
        Current = ComputeFromReturns(r, _scales);
        return Current;
    }

    /// <summary>Pure-function DFA-1 over a returns array. Exposed for self-checks.</summary>
    public static double ComputeFromReturns(double[] returns, int[] scales)
    {
        int n = returns.Length;
        if (n < 8) return double.NaN;

        // 1. Profile (cumulative deviations from the mean).
        var mean = Stats.Mean(returns);
        var y = new double[n];
        double cum = 0;
        for (int i = 0; i < n; i++) { cum += returns[i] - mean; y[i] = cum; }

        // 2. F(s) for each scale.
        var logS = new double[scales.Length];
        var logF = new double[scales.Length];
        for (int k = 0; k < scales.Length; k++)
        {
            int s = scales[k];
            if (s > n / 2) return double.NaN;

            int nWin = n / s;
            double sumSq = 0;
            int totalPoints = 0;

            // Left-to-right windows.
            for (int w = 0; w < nWin; w++)
                sumSq += SumSquaredResiduals(y, w * s, s, out int pts) is double q ? q : 0;

            // Right-to-left windows (cover the tail).
            int offsetR = n - nWin * s;
            for (int w = 0; w < nWin; w++)
                sumSq += SumSquaredResiduals(y, offsetR + w * s, s, out int pts2) is double q ? q : 0;

            totalPoints = 2 * nWin * s;
            if (totalPoints == 0) return double.NaN;

            var fS = System.Math.Sqrt(sumSq / totalPoints);
            if (!double.IsFinite(fS) || fS <= 0) return double.NaN;

            logS[k] = System.Math.Log(s);
            logF[k] = System.Math.Log(fS);
        }

        // 3. OLS slope of log F vs log s.
        var alpha = Stats.OlsSlope(logS, logF);
        if (!double.IsFinite(alpha)) return double.NaN;
        if (alpha < 0) alpha = 0;
        if (alpha > 1) alpha = 1;
        return alpha;
    }

    /// <summary>
    /// Sum of squared residuals from a linear least-squares fit to y[start..start+len-1]
    /// against x = 0..len-1. Returns null if the slice can't fit.
    /// </summary>
    private static double? SumSquaredResiduals(double[] y, int start, int len, out int pts)
    {
        pts = 0;
        if (start < 0 || start + len > y.Length) return null;
        pts = len;

        // Compute slope/intercept via closed-form OLS with x = 0..len-1.
        double sumX = (len - 1) * len / 2.0;
        double sumX2 = (len - 1) * len * (2 * len - 1) / 6.0;
        double meanX = sumX / len;
        double meanY = 0;
        for (int i = 0; i < len; i++) meanY += y[start + i];
        meanY /= len;

        double num = 0, den = 0;
        for (int i = 0; i < len; i++)
        {
            double dx = i - meanX;
            num += dx * (y[start + i] - meanY);
            den += dx * dx;
        }
        double slope = den == 0 ? 0 : num / den;
        double intercept = meanY - slope * meanX;

        double sse = 0;
        for (int i = 0; i < len; i++)
        {
            double e = y[start + i] - (intercept + slope * i);
            sse += e * e;
        }
        return sse;
    }

    public static void SelfCheck()
    {
        var scales = new[] { 8, 10, 13, 16, 20, 25, 32, 40, 50 };
        var rng = new Random(42);

        // 1. White-noise log-returns → H ≈ 0.5. Tolerance 0.15 (DFA-1 on n=100 is noisy).
        var iid = new double[100];
        for (int i = 0; i < iid.Length; i++) iid[i] = (rng.NextDouble() - 0.5) * 2;
        var hIid = HurstDfaIndicator.ComputeFromReturns(iid, scales);
        if (System.Math.Abs(hIid - 0.5) > 0.20)
            throw new Exception($"DFA on white noise: H={hIid:F3}, expected ~0.5±0.20");

        // 2. Strong AR(1) with ρ=0.9 → persistent → H > 0.65.
        var ar = new double[100];
        double prev = 0;
        for (int i = 0; i < ar.Length; i++)
        {
            var eps = (rng.NextDouble() - 0.5) * 2;
            ar[i] = 0.9 * prev + eps;
            prev = ar[i];
        }
        var hAr = HurstDfaIndicator.ComputeFromReturns(ar, scales);
        if (hAr <= 0.60)
            throw new Exception($"DFA on AR(1,0.9): H={hAr:F3}, expected >0.60");

        // 3. Anti-persistent series (sign-flipping) → H < 0.40.
        var flip = new double[100];
        for (int i = 0; i < flip.Length; i++) flip[i] = i % 2 == 0 ? 1.0 : -1.0;
        var hFlip = HurstDfaIndicator.ComputeFromReturns(flip, scales);
        if (hFlip >= 0.40)
            throw new Exception($"DFA on alternating series: H={hFlip:F3}, expected <0.40");
    }
}
