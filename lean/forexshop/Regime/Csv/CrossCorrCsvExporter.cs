using System.Globalization;
using System.Text;

namespace ForexShop.Regime.Csv;

/// <summary>
/// Append-only CSV sink for cross-pair correlation matrices. Long format (one row per
/// unique pair per refresh) rather than wide (one column per pair) so the file is easy to
/// load into pandas/SQL without dynamic column handling.
///
/// Subscribe via <see cref="IRegimeService.CrossCorrelationMatrixPublished"/>.
/// </summary>
public sealed class CrossCorrCsvExporter : IDisposable
{
    private const string Header = "as_of_utc,ticker_a,ticker_b,abs_corr";

    private readonly StreamWriter _writer;
    private bool _headerWritten;

    public CrossCorrCsvExporter(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _writer = new StreamWriter(path, append: false, new UTF8Encoding(false))
        {
            NewLine = "\n",
            AutoFlush = false,
        };
    }

    public void Append(CrossCorrelationMatrix m)
    {
        if (!_headerWritten)
        {
            _writer.WriteLine(Header);
            _headerWritten = true;
        }

        var ci = CultureInfo.InvariantCulture;
        var asOf = m.AsOf.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", ci);
        for (int i = 0; i < m.Tickers.Count; i++)
        {
            for (int j = i + 1; j < m.Tickers.Count; j++)
            {
                _writer.WriteLine(string.Join(",", new[]
                {
                    asOf,
                    m.Tickers[i],
                    m.Tickers[j],
                    m.AbsCorr[i][j].ToString("G29", ci),
                }));
            }
        }
        _writer.Flush();
    }

    public void Dispose() => _writer.Dispose();
}
