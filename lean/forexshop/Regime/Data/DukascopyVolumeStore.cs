using System.Globalization;

namespace ForexShop.Regime.Data;

/// <summary>
/// In-memory lookup of M1 bid/ask posted volume by (ticker, minute-UTC). Loaded once at
/// algorithm start from <c>data/forex/dukascopy/minute_volume_delta/&lt;pair&gt;/&lt;yyyymmdd&gt;.csv</c>.
///
/// Row layout (no header): <c>ms,tick_count,bid_vol_sum,ask_vol_sum,last_bid,last_ask</c>.
///
/// Unlike <see cref="TickVolumeStore"/>, this carries a bid/ask SPLIT — Dukascopy aggregates an
/// ECN feed and reports posted top-of-book liquidity on each side. The split lets us compute
/// Order-Flow Imbalance (ask_vol - bid_vol) at the M15 horizon. See ARCHITECTURE.md for the
/// "posted liquidity vs aggressor flow" caveat.
/// </summary>
public sealed class DukascopyVolumeStore
{
    public readonly record struct BidAskVolume(double BidVol, double AskVol)
    {
        public static BidAskVolume Zero => new(0, 0);
    }

    private readonly Dictionary<string, SortedDictionary<DateTime, (double Bid, double Ask)>> _byTicker
        = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> LoadedTickers => _byTicker.Keys;
    public int TotalEntries { get; private set; }

    /// <summary>
    /// Sum bid and ask posted volumes for <paramref name="ticker"/> over [fromUtc, toUtc).
    /// Returns <see cref="BidAskVolume.Zero"/> if no data for that ticker (caller treats as stale).
    /// </summary>
    public BidAskVolume SumOver(string ticker, DateTime fromUtc, DateTime toUtc)
    {
        if (!_byTicker.TryGetValue(ticker, out var hist) || hist.Count == 0)
            return BidAskVolume.Zero;
        double bid = 0, ask = 0;
        var cursor = fromUtc;
        while (cursor < toUtc)
        {
            if (hist.TryGetValue(cursor, out var v)) { bid += v.Bid; ask += v.Ask; }
            cursor = cursor.AddMinutes(1);
        }
        return new BidAskVolume(bid, ask);
    }

    public static DukascopyVolumeStore LoadFromDirectory(string root, IEnumerable<string> tickers)
    {
        var store = new DukascopyVolumeStore();
        if (!Directory.Exists(root)) return store;

        foreach (var ticker in tickers)
        {
            var pairDir = Path.Combine(root, ticker.ToLowerInvariant());
            if (!Directory.Exists(pairDir)) continue;

            var hist = new SortedDictionary<DateTime, (double, double)>();
            foreach (var file in Directory.EnumerateFiles(pairDir, "????????.csv"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!DateTime.TryParseExact(stem, "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var day))
                    continue;
                day = DateTime.SpecifyKind(day.Date, DateTimeKind.Utc);

                foreach (var line in File.ReadLines(file))
                {
                    // Columns: ms, tick_count, bid_vol_sum, ask_vol_sum, last_bid, last_ask
                    var parts = line.Split(',');
                    if (parts.Length < 4) continue;
                    if (!int.TryParse(parts[0], NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out var ms)) continue;
                    if (!double.TryParse(parts[2], NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var bv)) continue;
                    if (!double.TryParse(parts[3], NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var av)) continue;
                    hist[day.AddMilliseconds(ms)] = (bv, av);
                }
            }
            if (hist.Count > 0)
            {
                _byTickerAdd(store, ticker, hist);
            }
        }
        return store;
    }

    private static void _byTickerAdd(DukascopyVolumeStore s, string ticker,
                                     SortedDictionary<DateTime, (double, double)> hist)
    {
        s._byTicker[ticker] = hist;
        s.TotalEntries += hist.Count;
    }

    /// <summary>Mirror of <see cref="TickVolumeStore.ResolveDataRoot"/> for the Dukascopy tree.</summary>
    public static string? ResolveDataRoot()
    {
        var candidates = new[]
        {
            "/Lean/Data/forex/dukascopy/minute_volume_delta",
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(),
                "data", "forex", "dukascopy", "minute_volume_delta")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(),
                "..", "data", "forex", "dukascopy", "minute_volume_delta")),
        };
        foreach (var c in candidates)
            if (Directory.Exists(c)) return c;
        return null;
    }
}
