using ForexShop.Regime.Math;

namespace ForexShop.Regime;

/// <summary>
/// Owns rolling |Pearson| of M15 log-returns between every unordered pair of trading
/// tickers. Cheap at n=7 trading pairs (21 unique pairs × 60-bar buffer = ~1300 doubles).
///
/// Pairing rule: two tickers' returns are pushed into their shared buffer ONLY when both
/// tickers have a return at the same bar EndTime. Looser than the DXY-synced requirement
/// (no need for USDCAD/USDSEK to have ticked) — cross-pair correlation between e.g.
/// EURUSD and GBPUSD is well-defined even on a bar where USDSEK is missing.
/// </summary>
internal sealed class CrossPairCorrelationTracker
{
    private readonly string[] _tickers;
    private readonly int _window;
    // Per ordered pair (i,j) with i<j: two synchronized buffers.
    private readonly Dictionary<(int i, int j), (CircularBuffer a, CircularBuffer b)> _buffers = new();
    private DateTime _lastProcessed = DateTime.MinValue;

    public CrossPairCorrelationTracker(IEnumerable<string> tradingTickers, int window)
    {
        if (window < 3) throw new ArgumentOutOfRangeException(nameof(window));
        _window = window;
        _tickers = tradingTickers.OrderBy(t => t, StringComparer.Ordinal).ToArray();
        for (int i = 0; i < _tickers.Length; i++)
            for (int j = i + 1; j < _tickers.Length; j++)
                _buffers[(i, j)] = (new CircularBuffer(window), new CircularBuffer(window));
    }

    public IReadOnlyList<string> Tickers => _tickers;

    /// <summary>
    /// Walk forward from <see cref="_lastProcessed"/>. For every timestamp strictly after
    /// it, push synchronized returns into each (i,j) buffer where both tickers have a value.
    /// </summary>
    public void Advance(Dictionary<string, SortedDictionary<DateTime, double>> retsByTicker)
    {
        var candidates = new SortedSet<DateTime>();
        foreach (var t in _tickers)
            if (retsByTicker.TryGetValue(t, out var hist))
                foreach (var k in hist.Keys)
                    if (k > _lastProcessed) candidates.Add(k);

        foreach (var t in candidates)
        {
            // Pre-resolve each ticker's return at this timestamp, in stable index order.
            var present = new bool[_tickers.Length];
            var values  = new double[_tickers.Length];
            for (int i = 0; i < _tickers.Length; i++)
            {
                if (retsByTicker.TryGetValue(_tickers[i], out var hist) &&
                    hist.TryGetValue(t, out var v))
                {
                    present[i] = true;
                    values[i]  = v;
                }
            }

            for (int i = 0; i < _tickers.Length; i++)
            {
                if (!present[i]) continue;
                for (int j = i + 1; j < _tickers.Length; j++)
                {
                    if (!present[j]) continue;
                    var (a, b) = _buffers[(i, j)];
                    a.Push(values[i]);
                    b.Push(values[j]);
                }
            }
            _lastProcessed = t;
        }
    }

    public CrossCorrelationMatrix Snapshot(DateTime asOf)
    {
        int n = _tickers.Length;
        var rows = new decimal[n][];
        for (int i = 0; i < n; i++)
        {
            rows[i] = new decimal[n];
            rows[i][i] = 1m;
        }
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                var (a, b) = _buffers[(i, j)];
                decimal v = 0m;
                if (a.IsFull && b.IsFull)
                {
                    var r = Stats.Pearson(a.ToArrayOldestFirst(), b.ToArrayOldestFirst());
                    if (double.IsFinite(r)) v = (decimal)System.Math.Abs(r);
                }
                rows[i][j] = v;
                rows[j][i] = v;
            }
        }
        var ro = new IReadOnlyList<decimal>[n];
        for (int i = 0; i < n; i++) ro[i] = rows[i];
        return new CrossCorrelationMatrix(asOf, _tickers, ro);
    }

    public bool AllBucketsReady
    {
        get
        {
            foreach (var (_, buf) in _buffers)
                if (!buf.a.IsFull || !buf.b.IsFull) return false;
            return true;
        }
    }

    public static void SelfCheck()
    {
        var tracker = new CrossPairCorrelationTracker(new[] { "AAA", "BBB", "CCC" }, 50);

        // Build synthetic returns: AAA and BBB perfectly correlated; CCC anti-correlated to AAA.
        var rets = new Dictionary<string, SortedDictionary<DateTime, double>>
        {
            ["AAA"] = new(),
            ["BBB"] = new(),
            ["CCC"] = new(),
        };
        var rng = new Random(99);
        var t0 = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 80; i++)
        {
            var x = (rng.NextDouble() - 0.5) * 0.01;
            var ts = t0.AddMinutes(15 * i);
            rets["AAA"][ts] = x;
            rets["BBB"][ts] = x;        // perfectly correlated
            rets["CCC"][ts] = -x;       // perfectly anti-correlated
        }
        tracker.Advance(rets);
        if (!tracker.AllBucketsReady) throw new Exception("CrossCorr not warm");

        var m = tracker.Snapshot(t0.AddMinutes(15 * 79));
        var abc = m.AbsCorrOf("AAA", "BBB");
        var aac = m.AbsCorrOf("AAA", "CCC");
        if (System.Math.Abs((double)abc - 1.0) > 1e-9)
            throw new Exception($"AAA~BBB |corr| expected 1.0, got {abc}");
        if (System.Math.Abs((double)aac - 1.0) > 1e-9)
            throw new Exception($"AAA~CCC |corr| (anti) expected 1.0, got {aac}");
        if (System.Math.Abs((double)m.AbsCorrOf("AAA", "AAA") - 1.0) > 1e-9)
            throw new Exception("Diagonal should be 1.0");

        // Unknown ticker → 0.
        if (m.AbsCorrOf("AAA", "ZZZ") != 0m)
            throw new Exception("Unknown ticker should return 0");
    }
}
