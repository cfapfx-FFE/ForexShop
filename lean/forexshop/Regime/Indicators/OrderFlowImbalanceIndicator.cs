using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// Order-Flow Imbalance, computed from Dukascopy's posted bid/ask volumes:
///   OFI = ask_vol_sum - bid_vol_sum   over the M15 bar
/// Reported as TWO numbers:
///   * <see cref="CurrentPercentile"/> ∈ [0,1] — midrank of |OFI| vs trailing N days at the SAME
///     minute-of-day. Tells you "how unusual is the magnitude of one-sidedness right now".
///   * <see cref="CurrentSign"/> ∈ {-1,0,+1} — sign of OFI. Tells you which side (buyers/sellers)
///     is posting more liquidity / paying up.
/// Split this way so the snapshot stays directionally honest (a magnitude alone hides which
/// side is loaded; a raw value mixes magnitude and direction in a percentile that can't rank
/// meaningfully across days).
///
/// Same-minute-of-day baselining mirrors <see cref="SpreadPercentileIndicator"/> and
/// <see cref="TickVolumePercentileIndicator"/>: posted-volume seasonality is severe (Tokyo lunch,
/// London fix, NY cash open all distort flat percentiles). 20-day window keyed by (HH:MM).
///
/// IMPORTANT semantic caveat (documented in ARCHITECTURE.md): Dukascopy's bid/ask "volume" is
/// top-of-book POSTED liquidity, not executed aggressor volume. OFI here is a "lean of resting
/// liquidity" proxy — strongly correlated with aggressor flow at M15 horizons but not identical.
/// Treat as a regime gate, not a trade signal on its own.
/// </summary>
public sealed class OrderFlowImbalanceIndicator
{
    private readonly int _daysWindow;
    private readonly int _minSamplesForReady;
    private readonly Dictionary<int, CircularBuffer> _byMinute = new();

    public OrderFlowImbalanceIndicator(int daysWindow, int minSamplesForReady = 5)
    {
        if (daysWindow < 2) throw new ArgumentOutOfRangeException(nameof(daysWindow));
        if (minSamplesForReady < 2 || minSamplesForReady > daysWindow)
            throw new ArgumentOutOfRangeException(nameof(minSamplesForReady));
        _daysWindow = daysWindow;
        _minSamplesForReady = minSamplesForReady;
    }

    public bool IsReady { get; private set; }
    public double CurrentPercentile { get; private set; } = double.NaN;
    public int CurrentSign { get; private set; }

    /// <summary>Push one M15 bar's bid/ask volume aggregates, keyed by bar end-time MOD.</summary>
    public void Update(DateTime barEndUtc, double bidVolSum, double askVolSum)
    {
        if (!double.IsFinite(bidVolSum) || !double.IsFinite(askVolSum)) return;

        var ofi = askVolSum - bidVolSum;
        var absOfi = System.Math.Abs(ofi);
        var key = barEndUtc.Hour * 60 + barEndUtc.Minute;
        if (!_byMinute.TryGetValue(key, out var buf))
        {
            buf = new CircularBuffer(_daysWindow);
            _byMinute[key] = buf;
        }

        if (buf.Count >= _minSamplesForReady)
        {
            CurrentPercentile = Stats.MidrankPercentile(buf.ToArrayOldestFirst(), absOfi);
            CurrentSign = ofi > 0 ? 1 : ofi < 0 ? -1 : 0;
            IsReady = true;
        }
        else
        {
            CurrentPercentile = double.NaN;
            CurrentSign = 0;
            IsReady = false;
        }

        // Push AFTER ranking so today's bar doesn't bias against itself.
        buf.Push(absOfi);
    }

    public static void SelfCheck()
    {
        var ind = new OrderFlowImbalanceIndicator(daysWindow: 20, minSamplesForReady: 5);
        var t = new DateTime(2025, 1, 1, 13, 30, 0, DateTimeKind.Utc);

        // 10 days of identical balanced 1.0/1.0 → |OFI| = 0 each, percentile = 0.5, sign = 0.
        for (int d = 0; d < 10; d++)
        {
            ind.Update(t, bidVolSum: 1.0, askVolSum: 1.0);
            t = t.AddDays(1);
        }
        if (!ind.IsReady) throw new Exception("OFI not ready after 10 same-minute samples");
        if (System.Math.Abs(ind.CurrentPercentile - 0.5) > 1e-9)
            throw new Exception($"Balanced |OFI| percentile expected 0.5, got {ind.CurrentPercentile}");
        if (ind.CurrentSign != 0)
            throw new Exception($"Balanced OFI sign expected 0, got {ind.CurrentSign}");

        // Strong ask-side spike → |OFI| max, percentile = 1.0, sign = +1.
        ind.Update(t, bidVolSum: 1.0, askVolSum: 50.0);
        if (System.Math.Abs(ind.CurrentPercentile - 1.0) > 1e-9)
            throw new Exception($"Spike |OFI| percentile expected 1.0, got {ind.CurrentPercentile}");
        if (ind.CurrentSign != 1)
            throw new Exception($"Ask-side spike sign expected +1, got {ind.CurrentSign}");

        // Strong bid-side spike on next day's same minute → sign = -1.
        t = t.AddDays(1);
        ind.Update(t, bidVolSum: 50.0, askVolSum: 1.0);
        if (ind.CurrentSign != -1)
            throw new Exception($"Bid-side spike sign expected -1, got {ind.CurrentSign}");

        // Different minute-of-day → cold-start.
        var t2 = new DateTime(2025, 1, 1, 14, 0, 0, DateTimeKind.Utc);
        ind.Update(t2, 1.0, 1.0);
        if (!double.IsNaN(ind.CurrentPercentile))
            throw new Exception("New minute bucket should be cold-start NaN");
        if (ind.CurrentSign != 0)
            throw new Exception("Cold-start sign should be 0");
    }
}
