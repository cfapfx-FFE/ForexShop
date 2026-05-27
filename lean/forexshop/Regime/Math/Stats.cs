namespace ForexShop.Regime.Math;

/// <summary>
/// Pure-function statistics helpers. No state. No allocations beyond what's necessary.
/// All inputs are arrays-of-double in chronological order. NaN propagates as NaN.
/// </summary>
public static class Stats
{
    /// <summary>Sample mean. Returns NaN on empty input.</summary>
    public static double Mean(ReadOnlySpan<double> xs)
    {
        if (xs.Length == 0) return double.NaN;
        double s = 0;
        for (int i = 0; i < xs.Length; i++) s += xs[i];
        return s / xs.Length;
    }

    /// <summary>Population variance (denominator n). Returns NaN if n &lt; 1.</summary>
    public static double VariancePop(ReadOnlySpan<double> xs)
    {
        if (xs.Length < 1) return double.NaN;
        var m = Mean(xs);
        double s = 0;
        for (int i = 0; i < xs.Length; i++) { var d = xs[i] - m; s += d * d; }
        return s / xs.Length;
    }

    /// <summary>
    /// Pearson correlation between two equal-length series. Returns NaN if either series has
    /// zero variance, or lengths differ, or n &lt; 2.
    /// </summary>
    public static double Pearson(ReadOnlySpan<double> xs, ReadOnlySpan<double> ys)
    {
        if (xs.Length != ys.Length || xs.Length < 2) return double.NaN;
        var mx = Mean(xs);
        var my = Mean(ys);
        double sxy = 0, sxx = 0, syy = 0;
        for (int i = 0; i < xs.Length; i++)
        {
            var dx = xs[i] - mx;
            var dy = ys[i] - my;
            sxy += dx * dy;
            sxx += dx * dx;
            syy += dy * dy;
        }
        var denom = System.Math.Sqrt(sxx * syy);
        if (denom == 0) return double.NaN;
        var r = sxy / denom;
        // Clamp tiny FP overshoot.
        if (r > 1) r = 1;
        if (r < -1) r = -1;
        return r;
    }

    /// <summary>OLS slope from a least-squares fit of y = a + b*x. Returns NaN if degenerate.</summary>
    public static double OlsSlope(ReadOnlySpan<double> xs, ReadOnlySpan<double> ys)
    {
        if (xs.Length != ys.Length || xs.Length < 2) return double.NaN;
        var mx = Mean(xs);
        var my = Mean(ys);
        double num = 0, den = 0;
        for (int i = 0; i < xs.Length; i++)
        {
            var dx = xs[i] - mx;
            num += dx * (ys[i] - my);
            den += dx * dx;
        }
        if (den == 0) return double.NaN;
        return num / den;
    }

    /// <summary>
    /// Midrank percentile of <paramref name="value"/> within <paramref name="population"/>,
    /// in [0,1]. Returns 0.5 for the empty case (caller should gate on IsReady instead).
    /// </summary>
    public static double MidrankPercentile(ReadOnlySpan<double> population, double value)
    {
        if (population.Length == 0) return 0.5;
        int less = 0, equal = 0;
        for (int i = 0; i < population.Length; i++)
        {
            var v = population[i];
            if (v < value) less++;
            else if (v == value) equal++;
        }
        return (less + 0.5 * equal) / population.Length;
    }
}
