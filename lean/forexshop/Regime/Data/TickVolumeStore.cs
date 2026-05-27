using System.Globalization;

namespace ForexShop.Regime.Data;

/// <summary>
/// In-memory lookup of M1 tick volume by (ticker, minute-UTC). Loaded once at algorithm start
/// from the sidecar CSVs at <c>data/forex/oanda/minute_volume/&lt;pair&gt;/&lt;yyyymmdd&gt;.csv</c>.
///
/// IMPORTANT semantics: this is OANDA's price-update tick count for a minute — an activity /
/// liquidity proxy. It does NOT carry directional information (no buy/sell split — see
/// ARCHITECTURE.md). Consumers should treat it as a liquidity signal only.
///
/// Memory footprint at our scale: 9 pairs × 130 trading days × 1440 minutes/day ≈ 1.7M entries
/// × ~24 bytes each ≈ ~40MB. Single-shot load; no runtime disk I/O after Initialize.
/// </summary>
public sealed class TickVolumeStore
{
    private readonly Dictionary<string, SortedDictionary<DateTime, int>> _byTicker
        = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> LoadedTickers => _byTicker.Keys;
    public int TotalEntries { get; private set; }

    /// <summary>
    /// Sum of M1 tick counts for <paramref name="ticker"/> over [fromUtc, toUtc).
    /// Returns 0 if no data for that ticker (caller should treat as "stale" upstream).
    /// </summary>
    public int SumOver(string ticker, DateTime fromUtc, DateTime toUtc)
    {
        if (!_byTicker.TryGetValue(ticker, out var hist) || hist.Count == 0) return 0;
        int sum = 0;
        // SortedDictionary doesn't expose a range view; iterate ordered keys.
        // For an M15 query (15 entries), this is 15 lookups — fine.
        var cursor = fromUtc;
        while (cursor < toUtc)
        {
            if (hist.TryGetValue(cursor, out var v)) sum += v;
            cursor = cursor.AddMinutes(1);
        }
        return sum;
    }

    /// <summary>
    /// Load all <c>&lt;pair&gt;/&lt;yyyymmdd&gt;.csv</c> files under <paramref name="root"/>.
    /// Each row is "ms_since_midnight,volume". The yyyymmdd day is parsed from the filename.
    /// Returns the number of loaded entries.
    /// </summary>
    public static TickVolumeStore LoadFromDirectory(string root, IEnumerable<string> tickers)
    {
        var store = new TickVolumeStore();
        if (!Directory.Exists(root)) return store;

        foreach (var ticker in tickers)
        {
            var pairDir = Path.Combine(root, ticker.ToLowerInvariant());
            if (!Directory.Exists(pairDir)) continue;

            var hist = new SortedDictionary<DateTime, int>();
            foreach (var file in Directory.EnumerateFiles(pairDir, "????????.csv"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (!DateTime.TryParseExact(stem, "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var day))
                {
                    continue;
                }
                day = DateTime.SpecifyKind(day.Date, DateTimeKind.Utc);

                foreach (var line in File.ReadLines(file))
                {
                    var comma = line.IndexOf(',');
                    if (comma < 0) continue;
                    if (!int.TryParse(line.AsSpan(0, comma), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out var ms)) continue;
                    if (!int.TryParse(line.AsSpan(comma + 1), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out var v)) continue;
                    hist[day.AddMilliseconds(ms)] = v;
                }
            }
            if (hist.Count > 0)
            {
                store._byTicker[ticker] = hist;
                store.TotalEntries += hist.Count;
            }
        }
        return store;
    }

    /// <summary>
    /// Try the known container mount first (matches `lean.json` `data-folder: "data"` → mounted
    /// at /Lean/Data/), then host-dev fallbacks. Returns null if nothing resolves.
    /// </summary>
    public static string? ResolveDataRoot()
    {
        var candidates = new[]
        {
            "/Lean/Data/forex/oanda/minute_volume",
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(),
                "data", "forex", "oanda", "minute_volume")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(),
                "..", "data", "forex", "oanda", "minute_volume")),
        };
        foreach (var c in candidates)
            if (Directory.Exists(c)) return c;
        return null;
    }
}
