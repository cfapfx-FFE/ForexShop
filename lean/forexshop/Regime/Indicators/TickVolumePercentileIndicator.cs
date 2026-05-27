using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// Percentile rank of the current M15 bar's tick volume against the trailing distribution at
/// the SAME minute-of-day over the last N days. Same shape as <see cref="SpreadPercentileIndicator"/>:
/// tick activity has strong intraday seasonality (Asian session dead, London/NY peaks), so a
/// flat trailing window mixes regimes and produces misleading percentiles.
///
/// This is a LIQUIDITY signal, not an order-flow signal — OANDA's tick count is aggregate price
/// updates, with no buy/sell aggressor split (see ARCHITECTURE.md). Use to gate "is the market
/// actually moving right now?" — not "is buying or selling pressure dominating?"
/// </summary>
public sealed class TickVolumePercentileIndicator
{
    private readonly int _daysWindow;
    private readonly int _minSamplesForReady;
    private readonly Dictionary<int, CircularBuffer> _byMinute = new();

    public TickVolumePercentileIndicator(int daysWindow, int minSamplesForReady = 5)
    {
        if (daysWindow < 2) throw new ArgumentOutOfRangeException(nameof(daysWindow));
        if (minSamplesForReady < 2 || minSamplesForReady > daysWindow)
            throw new ArgumentOutOfRangeException(nameof(minSamplesForReady));
        _daysWindow = daysWindow;
        _minSamplesForReady = minSamplesForReady;
    }

    public bool IsReady { get; private set; }
    public double Current { get; private set; } = double.NaN;

    /// <summary>Push one bar's tick volume keyed by the bar's UTC end-time minute-of-day.</summary>
    public void Update(DateTime barEndUtc, double tickVolume)
    {
        var key = barEndUtc.Hour * 60 + barEndUtc.Minute;
        if (!_byMinute.TryGetValue(key, out var buf))
        {
            buf = new CircularBuffer(_daysWindow);
            _byMinute[key] = buf;
        }

        if (buf.Count >= _minSamplesForReady)
        {
            Current = Stats.MidrankPercentile(buf.ToArrayOldestFirst(), tickVolume);
            IsReady = true;
        }
        else
        {
            Current = double.NaN;
            IsReady = false;
        }

        // Push AFTER ranking so today's bar doesn't bias against itself.
        buf.Push(tickVolume);
    }

    public static void SelfCheck()
    {
        var ind = new TickVolumePercentileIndicator(daysWindow: 20, minSamplesForReady: 5);
        // 10 days of identical 800-tick volume at the same minute.
        var t = new DateTime(2025, 1, 1, 13, 30, 0, DateTimeKind.Utc);
        for (int d = 0; d < 10; d++)
        {
            ind.Update(t, 800);
            t = t.AddDays(1);
        }
        if (!ind.IsReady) throw new Exception("TickVolume not ready after 10 same-minute samples");
        if (System.Math.Abs(ind.Current - 0.5) > 1e-9)
            throw new Exception($"Equal-volume percentile expected 0.5, got {ind.Current}");

        // Spike → percentile = 1.0.
        ind.Update(t, 5000);
        if (System.Math.Abs(ind.Current - 1.0) > 1e-9)
            throw new Exception($"Spike percentile expected 1.0, got {ind.Current}");

        // Different minute → cold-start.
        var t2 = new DateTime(2025, 1, 1, 14, 0, 0, DateTimeKind.Utc);
        ind.Update(t2, 800);
        if (!double.IsNaN(ind.Current))
            throw new Exception("New minute bucket should be cold-start NaN");
    }
}
