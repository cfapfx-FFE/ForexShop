using ForexShop.Regime.Indicators;

namespace ForexShop.Regime;

/// <summary>
/// All per-symbol indicators bundled together. One instance per trading-pair symbol.
/// DXY-only contributor pairs (USDCAD, USDSEK) do NOT get a bank — they only feed the
/// synthetic-DXY return through RegimeService.
/// </summary>
internal sealed class IndicatorBank
{
    public AtrPercentileIndicator AtrPercentile { get; }
    public VolOfVolIndicator VolOfVol { get; }
    public HurstDfaIndicator Hurst { get; }
    public AdxIndicator Adx { get; }
    public Lag1AutoCorrIndicator Lag1 { get; }
    public KurtosisIndicator Kurtosis { get; }
    public RangeExpansionIndicator RangeExpansion { get; }
    public DxyCorrAbsIndicator DxyCorr { get; }
    public SpreadPercentileIndicator Spread { get; }
    public TickVolumePercentileIndicator TickVolume { get; }
    public OrderFlowImbalanceIndicator OrderFlowImbalance { get; }

    public IndicatorBank(RegimeConfig cfg)
    {
        AtrPercentile  = new AtrPercentileIndicator(cfg.AtrPeriod, cfg.AtrPercentileWindow);
        VolOfVol       = new VolOfVolIndicator(cfg.VolOfVolWindow);
        Hurst          = new HurstDfaIndicator(cfg.HurstWindow, cfg.HurstScales);
        Adx            = new AdxIndicator(cfg.AdxPeriod);
        Lag1           = new Lag1AutoCorrIndicator(cfg.Lag1AutoCorrWindow);
        Kurtosis       = new KurtosisIndicator(cfg.KurtosisWindow);
        RangeExpansion = new RangeExpansionIndicator(cfg.RangeExpansionDays);
        DxyCorr        = new DxyCorrAbsIndicator(cfg.DxyCorrWindow);
        Spread         = new SpreadPercentileIndicator(cfg.SpreadPercentileDays);
        TickVolume     = new TickVolumePercentileIndicator(cfg.TickVolumeDays);
        OrderFlowImbalance = new OrderFlowImbalanceIndicator(cfg.OrderFlowImbalanceDays);
    }

    public bool AllReady =>
        AtrPercentile.IsReady && VolOfVol.IsReady && Hurst.IsReady && Adx.IsReady && Lag1.IsReady &&
        Kurtosis.IsReady && RangeExpansion.IsReady && DxyCorr.IsReady && Spread.IsReady &&
        TickVolume.IsReady && OrderFlowImbalance.IsReady;
}
