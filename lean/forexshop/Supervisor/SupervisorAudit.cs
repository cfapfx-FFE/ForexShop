using System.Globalization;
using QuantConnect;

namespace ForexShop.Supervisor;

/// <summary>
/// Reason codes for every PCM/RMM decision. Stable strings — kept short for log
/// volume but explicit so post-hoc grep is trivial. New codes go at the bottom.
/// </summary>
public static class AuditReason
{
    // Sizing outcomes (PCM)
    public const string Sized              = "sized";
    public const string SizingTagMissing   = "sizing-tag-missing";
    public const string SizingTagInvalid   = "sizing-tag-invalid";
    public const string SizingRiskTooSmall = "sizing-risk-too-small";  // post-discount/heat below min
    public const string SizingZeroEquity   = "sizing-zero-equity";

    // Veto outcomes (RMM)
    public const string VetoDailyKill           = "veto-daily-kill";
    public const string VetoWeeklyKill          = "veto-weekly-kill";
    public const string VetoIntradayDdKill      = "veto-intraday-dd";
    public const string VetoNewsBlackout        = "veto-news";
    public const string VetoSpread              = "veto-spread";
    public const string VetoRegimeStale         = "veto-regime-stale";
    public const string VetoConcurrencyCap      = "veto-concurrency";
    public const string VetoPerPairCap          = "veto-per-pair";
    public const string VetoPerStrategyCap      = "veto-per-strategy";
    public const string VetoNoSnapshot          = "veto-no-snapshot";

    // Kill-switch flatten-all
    public const string FlattenAll              = "flatten-all";
}

/// <summary>
/// One row per decision. Kept tiny and stringly-typed so the CSV writer is dumb.
/// </summary>
public readonly record struct AuditRecord(
    DateTime Utc,
    string Kind,            // "sizing" | "veto" | "kill"
    string Reason,          // AuditReason.*
    Symbol? Symbol,
    string SourceModel,     // "VwapReversion"/"TrendPullback"/""
    decimal Quantity,       // 0 for vetoes; signed for sized targets
    decimal RiskBps,        // this trade's risk-at-stop in bps of equity
    decimal OpenRiskBps,    // total open risk after this decision
    int     OpenPositions,
    decimal DailyPnLBps,
    decimal IntradayDdBps,
    decimal WeeklyDdBps,
    decimal Confidence,     // null → NullConfidenceDefault
    decimal CorrelationDiscount, // 1.0 = no discount; 0.5 = correlated cut
    string  Notes           // free-text for the unusual cases (e.g. spread pct, peer symbol)
);

public interface ISupervisorAudit
{
    void Write(in AuditRecord rec);
}

/// <summary>No-op sink. Useful for tests + when ObjectStore isn't available.</summary>
public sealed class NullSupervisorAudit : ISupervisorAudit
{
    public static readonly NullSupervisorAudit Instance = new();
    public void Write(in AuditRecord rec) { }
}

/// <summary>
/// CSV exporter. One file per run — caller (Main.Initialize) supplies a path
/// stamped with the algorithm start time so re-runs do not silently merge.
/// File handle stays open for the run; flushed on every write so the last
/// decision survives a crash. Header always written at construction.
/// </summary>
public sealed class CsvSupervisorAudit : ISupervisorAudit, IDisposable
{
    private readonly StreamWriter _w;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public CsvSupervisorAudit(string path)
    {
        _w = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read));
        _w.WriteLine(
            "utc,kind,reason,symbol,source,qty,risk_bps,open_risk_bps,open_positions," +
            "daily_pnl_bps,intraday_dd_bps,weekly_dd_bps,confidence,corr_discount,notes");
        _w.Flush();
    }

    public void Write(in AuditRecord r)
    {
        _w.WriteLine(string.Join(',',
            r.Utc.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv),
            r.Kind,
            r.Reason,
            r.Symbol?.Value ?? "",
            r.SourceModel,
            r.Quantity.ToString(Inv),
            r.RiskBps.ToString("0.##", Inv),
            r.OpenRiskBps.ToString("0.##", Inv),
            r.OpenPositions.ToString(Inv),
            r.DailyPnLBps.ToString("0.##", Inv),
            r.IntradayDdBps.ToString("0.##", Inv),
            r.WeeklyDdBps.ToString("0.##", Inv),
            r.Confidence.ToString("0.###", Inv),
            r.CorrelationDiscount.ToString("0.##", Inv),
            Escape(r.Notes)));
        _w.Flush();
    }

    private static string Escape(string s)
        => string.IsNullOrEmpty(s) ? "" :
           (s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s);

    public void Dispose() => _w.Dispose();
}
