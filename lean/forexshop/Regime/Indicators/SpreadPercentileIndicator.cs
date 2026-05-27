using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// Percentile rank of the current spread (ask − bid, in price units) against the trailing
/// distribution of spreads observed at the SAME minute-of-day over the last N days.
///
/// Spreads have strong intraday seasonality (Asian close, NY rollover widen them); a flat
/// trailing window mixes regimes and misranks bars. Keying by (HH:MM) avoids that.
///
/// Storage: Dictionary&lt;(HH,MM), CircularBuffer&gt;, one buffer per minute-of-day, capacity = N.
/// The dictionary insertion order doesn't matter — only one bucket is read per Update.
/// </summary>
public sealed class SpreadPercentileIndicator
{
    private readonly int _daysWindow;
    private readonly int _minSamplesForReady;
    private readonly Dictionary<int, CircularBuffer> _byMinute = new();

    public SpreadPercentileIndicator(int daysWindow, int minSamplesForReady = 5)
    {
        if (daysWindow < 2) throw new ArgumentOutOfRangeException(nameof(daysWindow));
        if (minSamplesForReady < 2 || minSamplesForReady > daysWindow)
            throw new ArgumentOutOfRangeException(nameof(minSamplesForReady));
        _daysWindow = daysWindow;
        _minSamplesForReady = minSamplesForReady;
    }

    public bool IsReady { get; private set; }
    public double Current { get; private set; } = double.NaN;

    /// <summary>Push one bar's spread keyed by the bar's UTC end-time minute-of-day.</summary>
    public void Update(DateTime barEndUtc, double spread)
    {
        var key = barEndUtc.Hour * 60 + barEndUtc.Minute;
        if (!_byMinute.TryGetValue(key, out var buf))
        {
            buf = new CircularBuffer(_daysWindow);
            _byMinute[key] = buf;
        }

        if (buf.Count >= _minSamplesForReady)
        {
            Current = Stats.MidrankPercentile(buf.ToArrayOldestFirst(), spread);
            IsReady = true;
        }
        else
        {
            Current = double.NaN;
            IsReady = false;
        }

        // Push AFTER ranking so today's bar doesn't bias against itself.
        buf.Push(spread);
    }

    public static void SelfCheck()
    {
        var ind = new SpreadPercentileIndicator(daysWindow: 20, minSamplesForReady: 5);
        // Seed 10 days of the same minute (08:00) with spread 1.0.
        var t = new DateTime(2025, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        for (int d = 0; d < 10; d++)
        {
            ind.Update(t, 1.0);
            t = t.AddDays(1);
        }
        if (!ind.IsReady) throw new Exception("Spread not ready after 10 same-minute samples");

        // Equal spread → midrank ≈ 0.5.
        if (System.Math.Abs(ind.Current - 0.5) > 1e-9)
            throw new Exception($"Equal-spread percentile expected 0.5, got {ind.Current}");

        // Extreme spread → percentile = 1.0.
        ind.Update(t, 10.0);
        if (System.Math.Abs(ind.Current - 1.0) > 1e-9)
            throw new Exception($"Extreme spread percentile expected 1.0, got {ind.Current}");

        // Different minute-of-day uses its own bucket → cold-start, NaN until 5 samples.
        var t2 = new DateTime(2025, 1, 1, 9, 0, 0, DateTimeKind.Utc);
        ind.Update(t2, 1.0);
        if (!double.IsNaN(ind.Current))
            throw new Exception("New minute bucket should be cold-start NaN");
    }
}
