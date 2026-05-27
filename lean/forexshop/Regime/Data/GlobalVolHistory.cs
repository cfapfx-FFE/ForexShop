using System.Globalization;
using ForexShop.Regime.Math;

namespace ForexShop.Regime.Data;

/// <summary>
/// In-memory daily history of a global volatility index (^VIX by default). Loaded once at
/// algorithm start from the CSV produced by <c>tools/fetch_global_vol.py</c>.
///
/// Lookups:
///  - <see cref="GetForDate"/> returns the most recent close at-or-before a given UTC date.
///    This handles weekends/holidays (FX trades on weekends in some venues; VIX doesn't).
///  - <see cref="PercentileOf"/> ranks a level against the trailing N trading days.
/// </summary>
public sealed class GlobalVolHistory
{
    private readonly DateTime[] _datesSorted;
    private readonly double[] _closes;

    public int Count => _datesSorted.Length;
    public DateTime? FirstDate => _datesSorted.Length > 0 ? _datesSorted[0] : null;
    public DateTime? LastDate => _datesSorted.Length > 0 ? _datesSorted[^1] : null;

    private GlobalVolHistory(DateTime[] dates, double[] closes)
    {
        _datesSorted = dates;
        _closes = closes;
    }

    /// <summary>
    /// Returns the close for the latest date &lt;= <paramref name="utc"/>'s date, or null if
    /// the date is before any data we have.
    /// </summary>
    public double? GetForDate(DateTime utc)
    {
        if (_datesSorted.Length == 0) return null;
        var target = utc.Date;
        int i = Array.BinarySearch(_datesSorted, target);
        if (i >= 0) return _closes[i];
        i = ~i - 1;   // last index strictly less than target
        if (i < 0) return null;
        return _closes[i];
    }

    /// <summary>Percentile rank of <paramref name="level"/> vs the last <paramref name="window"/>
    /// daily closes ending at-or-before <paramref name="utc"/>. Returns null if the trailing
    /// window isn't full.</summary>
    public double? PercentileOf(DateTime utc, double level, int window)
    {
        if (_datesSorted.Length == 0 || window < 2) return null;
        var target = utc.Date;
        int hi = Array.BinarySearch(_datesSorted, target);
        if (hi < 0) hi = ~hi - 1;
        if (hi < 0) return null;
        int lo = hi - window + 1;
        if (lo < 0) return null;        // window not full
        var slice = new double[window];
        Array.Copy(_closes, lo, slice, 0, window);
        return Stats.MidrankPercentile(slice, level);
    }

    public static GlobalVolHistory LoadFromCsv(string path)
    {
        var dates = new List<DateTime>();
        var closes = new List<double>();
        using var reader = new StreamReader(path);
        string? line = reader.ReadLine();  // skip header
        if (line is null || !line.StartsWith("date_utc", StringComparison.OrdinalIgnoreCase))
            throw new FormatException($"{path}: expected header 'date_utc,close'");

        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var comma = trimmed.IndexOf(',');
            if (comma < 0) continue;
            if (!DateTime.TryParseExact(trimmed.AsSpan(0, comma), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var d)) continue;
            if (!double.TryParse(trimmed.AsSpan(comma + 1), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var v)) continue;
            dates.Add(DateTime.SpecifyKind(d.Date, DateTimeKind.Utc));
            closes.Add(v);
        }
        // Ensure sorted ascending by date (Yahoo returns ascending, but defend anyway).
        var idx = Enumerable.Range(0, dates.Count).OrderBy(i => dates[i]).ToArray();
        var dArr = idx.Select(i => dates[i]).ToArray();
        var cArr = idx.Select(i => closes[i]).ToArray();
        return new GlobalVolHistory(dArr, cArr);
    }

    public static string? ResolveCsvPath()
    {
        var candidates = new[]
        {
            "/Lean/Data/alternative/global_vol/vix_daily.csv",
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(),
                "data", "alternative", "global_vol", "vix_daily.csv")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(),
                "..", "data", "alternative", "global_vol", "vix_daily.csv")),
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }
}
