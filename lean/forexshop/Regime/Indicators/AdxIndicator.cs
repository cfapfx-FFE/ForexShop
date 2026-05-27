namespace ForexShop.Regime.Indicators;

/// <summary>
/// Average Directional Index (Welles Wilder, 1978). Measures TREND STRENGTH irrespective
/// of direction; pairs with the Hurst exponent (long-range memory) and Lag1 autocorrelation
/// (short-range memory) to give the regime layer a complete picture of price-action character.
///
/// Conventional reading:
///   ADX &lt; 20:  no trend, ranging
///   ADX 20-40: trending
///   ADX &gt; 40: strong trend
///
/// Implementation follows Wilder's original formulation, which uses the smoothing
///   smoothed[i] = smoothed[i-1] * (n-1)/n + value[i]      (after seed)
/// rather than a true SMA. Warmup = 2 × period bars (period for the +DM/-DM/TR seed,
/// then period more for the ADX seed). Returns NaN until warm.
/// </summary>
public sealed class AdxIndicator
{
    private readonly int _period;

    private double _prevHigh, _prevLow, _prevClose;
    private bool _hasPrev;
    private int _barsSeen;

    private double _smoothPlusDm, _smoothMinusDm, _smoothTr;
    private double _adx;
    private bool _adxSeeded;

    public AdxIndicator(int period = 14)
    {
        if (period < 2) throw new ArgumentOutOfRangeException(nameof(period));
        _period = period;
    }

    public bool IsReady => _adxSeeded && _barsSeen >= 2 * _period;
    public double Current { get; private set; } = double.NaN;

    public void Update(double high, double low, double close)
    {
        if (!_hasPrev)
        {
            _prevHigh = high; _prevLow = low; _prevClose = close;
            _hasPrev = true;
            return;
        }

        double tr = high - low;
        var tH = System.Math.Abs(high - _prevClose);
        var tL = System.Math.Abs(low  - _prevClose);
        if (tH > tr) tr = tH;
        if (tL > tr) tr = tL;

        var upMove   = high - _prevHigh;
        var downMove = _prevLow - low;
        var plusDm   = (upMove   > downMove && upMove   > 0) ? upMove   : 0;
        var minusDm  = (downMove > upMove   && downMove > 0) ? downMove : 0;

        _barsSeen++;

        // Seed phase (first _period bars): running sum.
        if (_barsSeen <= _period)
        {
            _smoothPlusDm  += plusDm;
            _smoothMinusDm += minusDm;
            _smoothTr      += tr;
        }
        else
        {
            // Wilder smoothing: new = old * (n-1)/n + value
            _smoothPlusDm  = _smoothPlusDm  - _smoothPlusDm  / _period + plusDm;
            _smoothMinusDm = _smoothMinusDm - _smoothMinusDm / _period + minusDm;
            _smoothTr      = _smoothTr      - _smoothTr      / _period + tr;
        }

        if (_barsSeen >= _period && _smoothTr > 0)
        {
            var plusDi  = 100 * _smoothPlusDm  / _smoothTr;
            var minusDi = 100 * _smoothMinusDm / _smoothTr;
            var sum     = plusDi + minusDi;
            var dx      = sum > 0 ? 100 * System.Math.Abs(plusDi - minusDi) / sum : 0;

            if (!_adxSeeded)
            {
                // Seed ADX as the simple average of the first _period DX values.
                // Equivalent to: running mean over the seed window.
                _adx = (_adx * (_barsSeen - _period) + dx) / (_barsSeen - _period + 1);
                if (_barsSeen >= 2 * _period) _adxSeeded = true;
            }
            else
            {
                _adx = (_adx * (_period - 1) + dx) / _period;
            }

            if (_adxSeeded) Current = _adx;
        }

        _prevHigh = high; _prevLow = low; _prevClose = close;
    }

    public static void SelfCheck()
    {
        // 1. Strongly trending series → ADX should be high (>40).
        var ind = new AdxIndicator(14);
        double price = 1.0;
        for (int i = 0; i < 60; i++)
        {
            price += 0.001;   // monotonic up
            ind.Update(price + 0.0005, price - 0.0005, price);
        }
        if (!ind.IsReady) throw new Exception("ADX not ready after 60 bars");
        if (ind.Current < 40)
            throw new Exception($"ADX on monotonic trend expected >40, got {ind.Current:F1}");

        // 2. Flat series → ADX should be very low (<10).
        var ind2 = new AdxIndicator(14);
        for (int i = 0; i < 60; i++)
            ind2.Update(1.0005, 0.9995, 1.0000);
        if (ind2.Current > 10)
            throw new Exception($"ADX on flat series expected <10, got {ind2.Current:F1}");

        // 3. Alternating (no net direction) → ADX low (<25).
        var ind3 = new AdxIndicator(14);
        for (int i = 0; i < 60; i++)
        {
            double p = 1.0 + (i % 2 == 0 ? 0.001 : -0.001);
            ind3.Update(p + 0.0005, p - 0.0005, p);
        }
        if (ind3.Current > 25)
            throw new Exception($"ADX on alternating expected <25, got {ind3.Current:F1}");
    }
}
