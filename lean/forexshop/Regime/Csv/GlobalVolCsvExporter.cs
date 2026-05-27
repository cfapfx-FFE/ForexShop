using System.Globalization;
using System.Text;

namespace ForexShop.Regime.Csv;

/// <summary>
/// Append-only CSV sink for daily <see cref="GlobalVolSnapshot"/>s. One row per UTC date.
/// Subscribe via <see cref="IRegimeService.GlobalVolPublished"/>.
/// </summary>
public sealed class GlobalVolCsvExporter : IDisposable
{
    private const string Header = "as_of_utc,level,percentile";

    private readonly StreamWriter _writer;
    private bool _headerWritten;

    public GlobalVolCsvExporter(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _writer = new StreamWriter(path, append: false, new UTF8Encoding(false))
        {
            NewLine = "\n",
            AutoFlush = false,
        };
    }

    public void Append(GlobalVolSnapshot s)
    {
        if (!_headerWritten)
        {
            _writer.WriteLine(Header);
            _headerWritten = true;
        }
        var ci = CultureInfo.InvariantCulture;
        _writer.WriteLine(string.Join(",", new[]
        {
            s.AsOf.ToString("yyyy-MM-dd", ci),
            s.Level.ToString("G29", ci),
            s.Percentile.ToString("G29", ci),
        }));
        _writer.Flush();
    }

    public void Dispose() => _writer.Dispose();
}
