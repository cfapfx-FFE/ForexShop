using System.Globalization;

namespace ForexShop.Analysis;

/// <summary>
/// One row per closed trade. File-per-run (FileMode.Create + stamped name) so analysis
/// scripts can attribute every row to one backtest without ambiguity. Flushed on every
/// write so a mid-run crash still leaves a usable journal.
/// </summary>
public sealed class TradeJournalCsvExporter : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly StreamWriter _w;

    public TradeJournalCsvExporter(string path)
    {
        _w = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read));
        _w.WriteLine(Header());
        _w.Flush();
    }

    public void Write(TradeJournalEntry t)
    {
        _w.WriteLine(string.Join(',',
            t.EntryUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv),
            t.ExitUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv),
            t.Symbol.Value,
            t.Source,
            t.Direction,
            t.Quantity.ToString(Inv),
            t.EntryPrice.ToString(Inv),
            t.StopPrice.ToString(Inv),
            t.TargetPrice.ToString(Inv),
            t.RrPlanned.ToString("0.##", Inv),
            t.RiskAtStopAccountCcy.ToString("0.##", Inv),
            t.RiskBps.ToString("0.##", Inv),
            t.CorrelationDiscount.ToString("0.##", Inv),
            t.Confidence.ToString("0.###", Inv),
            t.ExitPrice.ToString(Inv),
            t.ExitReason,
            t.RealizedPnlAccountCcy.ToString("0.##", Inv),
            t.R.ToString("0.###", Inv),
            t.MfeAccountCcy.ToString("0.##", Inv),
            t.MaeAccountCcy.ToString("0.##", Inv),
            t.MfeR.ToString("0.###", Inv),
            t.MaeR.ToString("0.###", Inv),
            t.DurationMinutes.ToString(Inv),
            // entry context
            t.AtEntry.Kind, t.AtEntry.Hurst.ToString("0.###", Inv),
            t.AtEntry.AtrPercentile.ToString("0.###", Inv), t.AtEntry.AtrBucket,
            t.AtEntry.Adx.ToString("0.##", Inv),
            t.AtEntry.VolOfVol.ToString("0.####", Inv),
            t.AtEntry.Lag1AutoCorr.ToString("0.###", Inv),
            t.AtEntry.ReturnKurtosis.ToString("0.##", Inv),
            t.AtEntry.RangeExpansionRatio.ToString("0.###", Inv),
            t.AtEntry.DxyCorrAbs.ToString("0.###", Inv),
            t.AtEntry.SpreadPercentile.ToString("0.###", Inv),
            t.AtEntry.TickVolumePercentile.ToString("0.###", Inv),
            t.AtEntry.OrderFlowImbalancePercentile.ToString("0.###", Inv),
            t.AtEntry.OrderFlowImbalanceSign.ToString(Inv),
            t.AtEntry.Session,
            t.AtEntry.NewsBlackout ? "1" : "0",
            t.AtEntry.IsStale ? "1" : "0",
            // exit context
            t.AtExit.Kind, t.AtExit.Hurst.ToString("0.###", Inv),
            t.AtExit.AtrPercentile.ToString("0.###", Inv), t.AtExit.AtrBucket,
            t.AtExit.Adx.ToString("0.##", Inv),
            t.AtExit.VolOfVol.ToString("0.####", Inv),
            t.AtExit.Lag1AutoCorr.ToString("0.###", Inv),
            t.AtExit.ReturnKurtosis.ToString("0.##", Inv),
            t.AtExit.RangeExpansionRatio.ToString("0.###", Inv),
            t.AtExit.DxyCorrAbs.ToString("0.###", Inv),
            t.AtExit.SpreadPercentile.ToString("0.###", Inv),
            t.AtExit.TickVolumePercentile.ToString("0.###", Inv),
            t.AtExit.OrderFlowImbalancePercentile.ToString("0.###", Inv),
            t.AtExit.OrderFlowImbalanceSign.ToString(Inv),
            t.AtExit.Session,
            t.AtExit.NewsBlackout ? "1" : "0",
            t.AtExit.IsStale ? "1" : "0"));
        _w.Flush();
    }

    private static string Header() =>
        "entry_utc,exit_utc,symbol,source,direction,quantity,entry_price,stop_price,target_price,rr_planned," +
        "risk_acct_ccy,risk_bps,corr_discount,confidence,exit_price,exit_reason,realized_pnl,r," +
        "mfe_ccy,mae_ccy,mfe_r,mae_r,duration_min," +
        "entry_kind,entry_hurst,entry_atr_pct,entry_atr_bucket,entry_adx,entry_vol_of_vol," +
        "entry_lag1,entry_kurtosis,entry_range_exp,entry_dxy_corr,entry_spread_pct,entry_tickvol_pct," +
        "entry_ofi_pct,entry_ofi_sign,entry_session,entry_news,entry_stale," +
        "exit_kind,exit_hurst,exit_atr_pct,exit_atr_bucket,exit_adx,exit_vol_of_vol," +
        "exit_lag1,exit_kurtosis,exit_range_exp,exit_dxy_corr,exit_spread_pct,exit_tickvol_pct," +
        "exit_ofi_pct,exit_ofi_sign,exit_session,exit_news,exit_stale";

    public void Dispose() => _w.Dispose();
}
