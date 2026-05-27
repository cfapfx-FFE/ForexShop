using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// Today's running true range divided by the mean true range of the last N completed days.
///
/// Driven by M15 bars. We accumulate the current UTC-day H/L/last-close, and when a bar's
/// UTC date advances past the day we're tracking, we close out the old day's TR into the
/// rolling window and start fresh. "Today's TR" exposed by <see cref="Current"/> uses
/// running H/L vs the prior day's close (or null prevClose if cold-start) — so it grows
/// monotonically through the trading day, which is exactly what a range-expansion signal
/// should look like.
/// </summary>
public sealed class RangeExpansionIndicator
{
    private readonly CircularBuffer _dailyTr;

    private DateTime _currentDayUtc = DateTime.MinValue;
    private double _dayHigh = double.NaN;
    private double _dayLow  = double.NaN;
    private double _dayClose = double.NaN;     // last seen close, becomes prevClose at rollover
    private double? _prevDayClose;

    public RangeExpansionIndicator(int days)
    {
        if (days < 2) throw new ArgumentOutOfRangeException(nameof(days));
        _dailyTr = new CircularBuffer(days);
    }

    public bool IsReady => _dailyTr.IsFull;
    public double Current { get; private set; } = double.NaN;

    public void Update(DateTime barEndUtc, double high, double low, double close)
    {
        var day = barEndUtc.Date;
        if (day != _currentDayUtc)
        {
            // Close out the previous day.
            if (_currentDayUtc != DateTime.MinValue && !double.IsNaN(_dayHigh))
            {
                var trYesterday = ComputeDailyTr(_dayHigh, _dayLow, _prevDayClose);
                _dailyTr.Push(trYesterday);
                _prevDayClose = _dayClose;
            }
            // Start fresh.
            _currentDayUtc = day;
            _dayHigh = high; _dayLow = low; _dayClose = close;
        }
        else
        {
            if (high > _dayHigh) _dayHigh = high;
            if (low  < _dayLow)  _dayLow  = low;
            _dayClose = close;
        }

        if (!_dailyTr.IsFull) { Current = double.NaN; return; }

        var todayTr = ComputeDailyTr(_dayHigh, _dayLow, _prevDayClose);
        var meanTr = Stats.Mean(_dailyTr.ToArrayOldestFirst());
        Current = meanTr > 0 ? todayTr / meanTr : double.NaN;
    }

    private static double ComputeDailyTr(double high, double low, double? prevClose)
    {
        var tr = high - low;
        if (prevClose is double pc)
        {
            var h = System.Math.Abs(high - pc);
            var l = System.Math.Abs(low  - pc);
            if (h > tr) tr = h;
            if (l > tr) tr = l;
        }
        return tr;
    }

    public static void SelfCheck()
    {
        // Build 21 days of identical-range bars (4 M15 bars per "day" for compactness).
        // Day 21's TR should equal the prior 20-day mean → ratio = 1.0.
        var ind = new RangeExpansionIndicator(days: 20);
        var t = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        double mid = 1.0000;
        for (int d = 0; d < 21; d++)
        {
            for (int b = 0; b < 4; b++)
            {
                ind.Update(t, high: mid + 0.0010, low: mid - 0.0010, close: mid);
                t = t.AddMinutes(15);
            }
            t = t.Date.AddDays(1);  // jump to next UTC day
        }
        if (!ind.IsReady) throw new Exception("RangeExpansion not ready");
        if (System.Math.Abs(ind.Current - 1.0) > 1e-6)
            throw new Exception($"Equal-range days: ratio expected 1.0, got {ind.Current}");

        // Day 22: double the range → ratio ≈ 2.0.
        for (int b = 0; b < 4; b++)
        {
            ind.Update(t, high: mid + 0.0020, low: mid - 0.0020, close: mid);
            t = t.AddMinutes(15);
        }
        if (System.Math.Abs(ind.Current - 2.0) > 1e-6)
            throw new Exception($"Doubled-range day: ratio expected 2.0, got {ind.Current}");
    }
}
