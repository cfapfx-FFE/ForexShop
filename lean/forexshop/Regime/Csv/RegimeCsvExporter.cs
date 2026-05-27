using System.Globalization;
using System.Text;

namespace ForexShop.Regime.Csv;

/// <summary>
/// Append-only CSV sink for <see cref="RegimeSnapshot"/>s. Subscribe via
/// <see cref="IRegimeService.SnapshotPublished"/>.
///
/// Format choices:
///  - Invariant culture (no comma-vs-dot locale surprises across machines).
///  - UTF-8 without BOM, LF line endings — makes the output stable for hash-based determinism
///    tests regardless of host OS.
///  - Decimals serialized with "G29" (full round-trip precision for System.Decimal).
///  - Header written lazily on first row so an empty algorithm leaves an empty file rather than
///    a misleading header-only one.
///  - Flush after every row: a crashed backtest still leaves usable data on disk.
/// </summary>
public sealed class RegimeCsvExporter : IDisposable
{
    private const string Header =
        "as_of_utc,symbol,atr_pct,atr_bucket,vol_of_vol,hurst,adx,lag1_ac,kurtosis,range_exp,session,dow," +
        "dxy_corr_abs,spread_pct,tick_vol_pct,ofi_pct,ofi_sign,news_blackout,is_stale,kind";

    private readonly StreamWriter _writer;
    private bool _headerWritten;

    public RegimeCsvExporter(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _writer = new StreamWriter(path, append: false, new UTF8Encoding(false))
        {
            NewLine = "\n",
            AutoFlush = false,
        };
    }

    public void Append(RegimeSnapshot s)
    {
        if (!_headerWritten)
        {
            _writer.WriteLine(Header);
            _headerWritten = true;
        }

        var ci = CultureInfo.InvariantCulture;
        _writer.WriteLine(string.Join(",", new[]
        {
            s.AsOf.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", ci),
            s.Symbol.Value,
            s.AtrPercentile.ToString("G29", ci),
            s.AtrBucket.ToString(),
            s.VolOfVol.ToString("G29", ci),
            s.HurstExponent.ToString("G29", ci),
            s.Adx.ToString("G29", ci),
            s.Lag1AutoCorr.ToString("G29", ci),
            s.ReturnKurtosis.ToString("G29", ci),
            s.RangeExpansionRatio.ToString("G29", ci),
            s.Session.ToString(),
            s.DayOfWeek.ToString(),
            s.DxyCorrAbs.ToString("G29", ci),
            s.SpreadPercentile.ToString("G29", ci),
            s.TickVolumePercentile.ToString("G29", ci),
            s.OrderFlowImbalancePercentile.ToString("G29", ci),
            s.OrderFlowImbalanceSign.ToString(ci),
            s.NewsBlackout ? "1" : "0",
            s.IsStale ? "1" : "0",
            s.Kind.ToString(),
        }));
        _writer.Flush();
    }

    public void Dispose() => _writer.Dispose();
}
