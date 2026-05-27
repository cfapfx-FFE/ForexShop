using ForexShop.Regime;
using QuantConnect;

namespace ForexShop.Analysis;

/// <summary>
/// Snapshot of the regime classifier at a single moment, captured at trade open
/// AND trade close. Two snapshots per trade so post-hoc analysis can see whether
/// the regime drifted during the trade — a winning VwapReversion that closes
/// in a Trending regime is a different story than one that closed back in
/// MeanReverting.
/// </summary>
public readonly record struct RegimeContext(
    decimal Hurst,
    decimal AtrPercentile,
    AtrBucket AtrBucket,
    decimal Adx,
    decimal VolOfVol,
    decimal Lag1AutoCorr,
    decimal ReturnKurtosis,
    decimal RangeExpansionRatio,
    decimal DxyCorrAbs,
    decimal SpreadPercentile,
    decimal TickVolumePercentile,
    decimal OrderFlowImbalancePercentile,
    int     OrderFlowImbalanceSign,
    Session Session,
    bool    NewsBlackout,
    bool    IsStale,
    RegimeKind Kind);

/// <summary>
/// One row per closed trade. Wide on purpose — the analysis layer slices on
/// (Kind, Source, ExitReason) and runs regime-metric quality tests by checking
/// which raw fields separate winners from losers within each cell.
/// </summary>
public sealed record TradeJournalEntry
{
    // ---- identity ----
    public required DateTime EntryUtc { get; init; }
    public required DateTime ExitUtc  { get; init; }
    public required Symbol   Symbol   { get; init; }
    public required string   Source   { get; init; }   // "VwapReversion" | "TrendPullback"
    public required string   Direction { get; init; }  // "Long" | "Short"

    // ---- plan ----
    public required decimal Quantity              { get; init; }
    public required decimal EntryPrice            { get; init; }
    public required decimal StopPrice             { get; init; }
    public required decimal TargetPrice           { get; init; }
    public required decimal RrPlanned             { get; init; }
    public required decimal RiskAtStopAccountCcy  { get; init; }  // planned risk; R denominator
    public required decimal RiskBps               { get; init; }
    public required decimal CorrelationDiscount   { get; init; }
    public required decimal Confidence            { get; init; }

    // ---- realized ----
    public required decimal ExitPrice                  { get; init; }
    public required string  ExitReason                 { get; init; }  // "stop"|"opposing-signal"|"kill"|"end-of-run"
    public required decimal RealizedPnlAccountCcy      { get; init; }
    public required decimal R                          { get; init; }
    public required decimal MfeAccountCcy              { get; init; }  // peak unrealized while open (≥ 0)
    public required decimal MaeAccountCcy              { get; init; }  // trough unrealized while open (≤ 0)
    public required decimal MfeR                       { get; init; }
    public required decimal MaeR                       { get; init; }
    public required int     DurationMinutes            { get; init; }

    // ---- regime context ----
    public required RegimeContext AtEntry { get; init; }
    public required RegimeContext AtExit  { get; init; }
}
