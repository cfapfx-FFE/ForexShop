using System.Security.Cryptography;
using ForexShop.Regime;
using ForexShop.Regime.Csv;
using ForexShop.Regime.Data;
using ForexShop.Regime.News;
using QuantConnect;
using QuantConnect.Data.Market;
using SHA = System.Security.Cryptography.SHA256;

namespace ForexShop.Tests;

/// <summary>
/// End-to-end determinism + warmup check for RegimeService.
///
/// Construction: build a fixed synthetic stream of M15 QuoteBars for all 9 symbols
/// (7 trading + USDCAD + USDSEK for DXY synthesis). Feed it through two fresh
/// <see cref="RegimeService"/> instances, dump each to CSV via <see cref="RegimeCsvExporter"/>,
/// SHA-256 both files, assert equality.
///
/// Two assertions:
///  1. **Determinism** — byte-identical CSVs across the two runs.
///  2. **Warmup** — at least one published snapshot ends in `,0` (IsStale=false),
///     proving the orchestration warms all indicators end-to-end, not just compiles.
/// </summary>
public static class DeterminismFixture
{
    private const int BarsPerSymbol = 2400;   // ~25 UTC days; RangeExpansion needs 20 completed days

    public static void Run()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "forexshop_determinism");
        Directory.CreateDirectory(tmpDir);
        var pathA = Path.Combine(tmpDir, "run_a.csv");
        var pathB = Path.Combine(tmpDir, "run_b.csv");

        RunOnce(pathA);
        RunOnce(pathB);

        var hashA = HashFile(pathA);
        var hashB = HashFile(pathB);
        if (hashA != hashB)
            throw new Exception($"Determinism failed on regime CSV: run_a={hashA} run_b={hashB}");

        var crossHashA = HashFile(pathA + ".cross.csv");
        var crossHashB = HashFile(pathB + ".cross.csv");
        if (crossHashA != crossHashB)
            throw new Exception($"Determinism failed on cross-corr CSV: run_a={crossHashA} run_b={crossHashB}");

        var lines = File.ReadAllLines(pathA);
        if (lines.Length < 2)
            throw new Exception("CSV has no data rows");

        int warmCount = 0;
        foreach (var line in lines.Skip(1))
            if (line.EndsWith(",0", StringComparison.Ordinal)) warmCount++;
        if (warmCount == 0)
            throw new Exception($"No non-stale snapshots in {lines.Length - 1} rows — warmup never completed");

        Console.WriteLine($"  determinism: regime SHA-256 = {hashA}");
        Console.WriteLine($"               cross  SHA-256 = {crossHashA}");
        Console.WriteLine($"  warmup:      {warmCount}/{lines.Length - 1} snapshots non-stale");
        Console.WriteLine($"  output dir:  {tmpDir}");
    }

    private static void RunOnce(string outPath)
    {
        var cfg = RegimeConfig.Default;
        var news = new NewsBlackout(
            new EconomicCalendar(Array.Empty<EconomicEvent>()),
            cfg.NewsBlackoutHalfWindow);

        // Build a deterministic synthetic tick-volume store so TickVolumePercentile can warm.
        // Same shape as production: per-minute UTC entries per ticker. Values vary by minute-of-day
        // (sinusoidal) so percentile rankings have meaningful variance.
        var volume = BuildSyntheticVolumeStore();
        var dukaVolume = BuildSyntheticDukascopyStore();

        var regime = new RegimeService(cfg, news, volume, globalVol: null, dukaVolume: dukaVolume);
        using var exporter = new RegimeCsvExporter(outPath);
        using var crossExporter = new CrossCorrCsvExporter(outPath + ".cross.csv");
        regime.SnapshotPublished += exporter.Append;
        regime.CrossCorrelationMatrixPublished += crossExporter.Append;

        // 9 tickers: 7 trading + 2 DXY-only.
        var allTickers = cfg.TradingPairs
            .Concat(new[] { "USDCAD", "USDSEK" })
            .Distinct()
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToArray();

        var symbols = allTickers.ToDictionary(
            t => t,
            t => Symbol.Create(t, SecurityType.Forex, Market.Oanda));

        // Build all bars upfront into a (time, ticker)-sorted schedule so feed order is
        // independent of dictionary enumeration order in either run.
        var startUtc = new DateTime(2025, 1, 6, 7, 0, 0, DateTimeKind.Utc);   // a Monday
        var schedule = new SortedDictionary<(DateTime time, string ticker), QuoteBar>(
            Comparer<(DateTime, string)>.Create((a, b) =>
            {
                int c = a.Item1.CompareTo(b.Item1);
                return c != 0 ? c : string.CompareOrdinal(a.Item2, b.Item2);
            }));

        for (int ti = 0; ti < allTickers.Length; ti++)
        {
            var ticker = allTickers[ti];
            var rng = new Random(0xBEEF + ti);   // index-based seed = stable across runs and .NET versions
            double price = 1.0 + ti * 0.01;      // unique non-zero starting price per ticker
            for (int i = 0; i < BarsPerSymbol; i++)
            {
                var t = startUtc.AddMinutes(15 * i);
                double drift = (rng.NextDouble() - 0.5) * 0.002;
                double rangePct = 0.0005 + rng.NextDouble() * 0.0010;
                double mid = price * (1 + drift);
                double high = System.Math.Max(price, mid) * (1 + rangePct);
                double low  = System.Math.Min(price, mid) * (1 - rangePct);
                double half = price * 0.00001;

                var bid = new Bar(
                    (decimal)(price - half),
                    (decimal)(high  - half),
                    (decimal)(low   - half),
                    (decimal)(mid   - half));
                var ask = new Bar(
                    (decimal)(price + half),
                    (decimal)(high  + half),
                    (decimal)(low   + half),
                    (decimal)(mid   + half));

                var bar = new QuoteBar(t, symbols[ticker], bid, 0, ask, 0, TimeSpan.FromMinutes(15));
                schedule[(t, ticker)] = bar;
                price = mid;
            }
        }

        // Feed: per timestamp, push all tickers (ordinal-sorted), then RefreshAll.
        DateTime? batchTime = null;
        foreach (var ((t, ticker), bar) in schedule)
        {
            if (batchTime.HasValue && t != batchTime.Value)
            {
                regime.RefreshAll(batchTime.Value);
            }
            regime.OnM15Bar(symbols[ticker], bar);
            batchTime = t;
        }
        if (batchTime.HasValue) regime.RefreshAll(batchTime.Value);
    }

    private static TickVolumeStore BuildSyntheticVolumeStore()
    {
        // Write to a temp dir and load via the real LoadFromDirectory path — exercises the loader.
        var tmp = Path.Combine(Path.GetTempPath(), "forexshop_determinism_volume");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        Directory.CreateDirectory(tmp);

        var cfg = RegimeConfig.Default;
        var tickers = cfg.TradingPairs.Concat(new[] { "USDCAD", "USDSEK" })
                                      .Distinct()
                                      .OrderBy(t => t, StringComparer.Ordinal)
                                      .ToArray();
        var startUtc = new DateTime(2025, 1, 6, 7, 0, 0, DateTimeKind.Utc);
        // Bars: 2400 M15 windows. Each M15 = 15 M1 entries. Cap at one calendar day per file.
        var maxMinutes = BarsPerSymbol * 15;

        foreach (var ticker in tickers)
        {
            var dir = Path.Combine(tmp, ticker.ToLowerInvariant());
            Directory.CreateDirectory(dir);

            DateTime currentDay = DateTime.MinValue;
            StreamWriter? w = null;
            try
            {
                for (int i = 0; i < maxMinutes; i++)
                {
                    var t = startUtc.AddMinutes(i);
                    if (t.Date != currentDay)
                    {
                        w?.Flush(); w?.Dispose();
                        currentDay = t.Date;
                        var file = Path.Combine(dir, currentDay.ToString("yyyyMMdd") + ".csv");
                        w = new StreamWriter(file) { NewLine = "\n" };
                    }
                    var minuteOfDay = t.Hour * 60 + t.Minute;
                    var hash = (ticker.GetHashCode() ^ minuteOfDay).GetHashCode();   // deterministic enough
                    var baseV = 50 + System.Math.Abs(hash % 100);
                    var ms = (int)(t - t.Date).TotalMilliseconds;
                    w!.WriteLine($"{ms},{baseV}");
                }
            }
            finally { w?.Flush(); w?.Dispose(); }
        }
        return TickVolumeStore.LoadFromDirectory(tmp, tickers);
    }

    /// <summary>
    /// Mirrors <see cref="BuildSyntheticVolumeStore"/> but emits Dukascopy-format rows
    /// (ms,tick_count,bid_vol_sum,ask_vol_sum,last_bid,last_ask) with a deterministic
    /// per-(ticker,MOD) bid/ask split so OrderFlowImbalance warms with non-degenerate values.
    /// </summary>
    private static DukascopyVolumeStore BuildSyntheticDukascopyStore()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "forexshop_determinism_duka");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        Directory.CreateDirectory(tmp);

        var cfg = RegimeConfig.Default;
        var tickers = cfg.TradingPairs.Concat(new[] { "USDCAD", "USDSEK" })
                                      .Distinct()
                                      .OrderBy(t => t, StringComparer.Ordinal)
                                      .ToArray();
        var startUtc = new DateTime(2025, 1, 6, 7, 0, 0, DateTimeKind.Utc);
        var maxMinutes = BarsPerSymbol * 15;

        foreach (var ticker in tickers)
        {
            var dir = Path.Combine(tmp, ticker.ToLowerInvariant());
            Directory.CreateDirectory(dir);
            DateTime currentDay = DateTime.MinValue;
            StreamWriter? w = null;
            try
            {
                for (int i = 0; i < maxMinutes; i++)
                {
                    var t = startUtc.AddMinutes(i);
                    if (t.Date != currentDay)
                    {
                        w?.Flush(); w?.Dispose();
                        currentDay = t.Date;
                        var file = Path.Combine(dir, currentDay.ToString("yyyyMMdd") + ".csv");
                        w = new StreamWriter(file) { NewLine = "\n" };
                    }
                    var minuteOfDay = t.Hour * 60 + t.Minute;
                    // Deterministic split: base around 1.0 per side, perturb by a stable
                    // (ticker,MOD,day) hash so |OFI| has meaningful variance across days.
                    var seed = (ticker.Length * 131) ^ (minuteOfDay * 17) ^ (i / 1440 * 7);
                    var perturb = ((seed & 0xFF) / 255.0) - 0.5;          // [-0.5, 0.5]
                    var bid = 1.0 + perturb;
                    var ask = 1.0 - perturb;
                    var ms = (int)(t - t.Date).TotalMilliseconds;
                    w!.WriteLine($"{ms},1,{bid.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)}," +
                                 $"{ask.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)},0.00000,0.00000");
                }
            }
            finally { w?.Flush(); w?.Dispose(); }
        }
        return DukascopyVolumeStore.LoadFromDirectory(tmp, tickers);
    }

    private static string HashFile(string path)
    {
        using var fs = File.OpenRead(path);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash);
    }
}
