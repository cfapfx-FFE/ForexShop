using ForexShop.Regime.Math;

namespace ForexShop.Regime.Indicators;

/// <summary>
/// True Range over an N-bar window (simple mean — NOT Wilder smoothing, for clean warmup),
/// then rank that ATR value against a trailing distribution of ATR observations.
///
/// Why simple-mean ATR instead of Wilder: Wilder is recursive, so its "current" value depends
/// on every prior value back to algorithm start, making determinism harder to argue and warmup
/// length effectively infinite. Simple mean is fully warm after AtrPeriod bars, has bounded
/// influence-of-history, and the percentile rank we ultimately publish washes out the level
/// difference between the two formulations anyway.
///
/// TR for forex (no overnight gaps in practice but we still compute the proper definition):
///     TR = max(high - low, |high - prevClose|, |low - prevClose|)
/// </summary>
public sealed class AtrPercentileIndicator
{
    private readonly int _atrPeriod;
    private readonly int _pctWindow;
    private readonly CircularBuffer _trWindow;     // last AtrPeriod TRs → current ATR
    private readonly CircularBuffer _atrWindow;    // last pctWindow ATRs → distribution
    private double? _prevClose;

    public AtrPercentileIndicator(int atrPeriod, int percentileWindow)
    {
        _atrPeriod = atrPeriod;
        _pctWindow = percentileWindow;
        _trWindow = new CircularBuffer(atrPeriod);
        _atrWindow = new CircularBuffer(percentileWindow);
    }

    public bool IsReady => _atrWindow.IsFull;
    public double CurrentAtr { get; private set; } = double.NaN;
    public double CurrentPercentile { get; private set; } = double.NaN;

    public void Update(double high, double low, double close)
    {
        double tr = high - low;
        if (_prevClose is double pc)
        {
            var trHigh = System.Math.Abs(high - pc);
            var trLow  = System.Math.Abs(low  - pc);
            if (trHigh > tr) tr = trHigh;
            if (trLow  > tr) tr = trLow;
        }
        _prevClose = close;
        _trWindow.Push(tr);

        if (!_trWindow.IsFull) return;
        var trArr = _trWindow.ToArrayOldestFirst();
        CurrentAtr = Stats.Mean(trArr);
        _atrWindow.Push(CurrentAtr);

        if (_atrWindow.IsFull)
        {
            var atrArr = _atrWindow.ToArrayOldestFirst();
            CurrentPercentile = Stats.MidrankPercentile(atrArr, CurrentAtr);
        }
    }

    public static AtrBucket BucketOf(double percentile, double low, double high) =>
        percentile < low  ? AtrBucket.Low  :
        percentile > high ? AtrBucket.High :
                            AtrBucket.Normal;

    public static void SelfCheck()
    {
        // Constant-range bars → ATR constant → percentile sits at the midrank (every observation
        // is equal, so MidrankPercentile yields 0.5 exactly).
        var ind = new AtrPercentileIndicator(atrPeriod: 5, percentileWindow: 20);
        double price = 1.0000;
        for (int i = 0; i < 30; i++)
        {
            ind.Update(high: price + 0.0010, low: price - 0.0010, close: price);
        }
        if (!ind.IsReady) throw new Exception("ATR not ready after 30 bars");
        if (System.Math.Abs(ind.CurrentPercentile - 0.5) > 1e-9)
            throw new Exception($"Constant-range ATR percentile expected 0.5, got {ind.CurrentPercentile}");

        // Sudden range expansion on final bar → percentile should jump to the top.
        ind.Update(high: price + 0.0100, low: price - 0.0100, close: price);
        if (ind.CurrentPercentile < 0.9)
            throw new Exception($"Post-expansion percentile expected >0.9, got {ind.CurrentPercentile}");
    }
}
