using System.Globalization;

namespace ForexShop.Regime.News;

/// <summary>
/// A single scheduled Tier-1 macro event. Time is the release timestamp in UTC.
/// Currency / Kind are informational only — blackout treats all loaded events equally.
/// </summary>
public sealed record EconomicEvent(DateTime TimeUtc, string Currency, string Kind);

/// <summary>
/// Immutable, sorted Tier-1 event timeline. Loaded once from a CSV at algorithm start.
///
/// CSV format (header required, comma-separated, UTC ISO-8601 timestamps):
///     time_utc,currency,kind
///     2014-05-08T11:45:00Z,EUR,ECB
///     2014-05-08T12:30:00Z,EUR,ECB_PRESS
///     ...
///
/// Lines starting with '#' and blank lines are ignored.
/// </summary>
public sealed class EconomicCalendar
{
    public IReadOnlyList<EconomicEvent> Events { get; }
    private readonly long[] _ticksSorted;

    public EconomicCalendar(IEnumerable<EconomicEvent> events)
    {
        Events = events
            .Where(e => e.TimeUtc.Kind == DateTimeKind.Utc)
            .OrderBy(e => e.TimeUtc)
            .ToArray();
        _ticksSorted = Events.Select(e => e.TimeUtc.Ticks).ToArray();
    }

    public int Count => Events.Count;

    /// <summary>
    /// Returns the index of the event nearest to <paramref name="utc"/>, or -1 if empty.
    /// O(log n) binary search.
    /// </summary>
    public int IndexOfNearest(DateTime utc)
    {
        if (_ticksSorted.Length == 0) return -1;
        var t = utc.Ticks;
        var i = Array.BinarySearch(_ticksSorted, t);
        if (i >= 0) return i;
        i = ~i;  // insertion point
        if (i == 0) return 0;
        if (i == _ticksSorted.Length) return _ticksSorted.Length - 1;
        var prev = _ticksSorted[i - 1];
        var next = _ticksSorted[i];
        return (t - prev) <= (next - t) ? i - 1 : i;
    }

    public static EconomicCalendar LoadFromCsv(string path)
    {
        var rows = new List<EconomicEvent>();
        using var reader = new StreamReader(path);
        string? line;
        int lineNo = 0;
        bool headerSeen = false;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNo++;
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            if (!headerSeen)
            {
                if (!trimmed.StartsWith("time_utc", StringComparison.OrdinalIgnoreCase))
                    throw new FormatException($"{path}: line 1 must be header 'time_utc,currency,kind'");
                headerSeen = true;
                continue;
            }
            var parts = trimmed.Split(',');
            if (parts.Length < 3)
                throw new FormatException($"{path}:{lineNo}: expected 3 columns, got {parts.Length}");
            if (!DateTime.TryParse(parts[0], CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var ts))
                throw new FormatException($"{path}:{lineNo}: invalid timestamp '{parts[0]}'");
            rows.Add(new EconomicEvent(DateTime.SpecifyKind(ts, DateTimeKind.Utc),
                                       parts[1].Trim(), parts[2].Trim()));
        }
        return new EconomicCalendar(rows);
    }
}
