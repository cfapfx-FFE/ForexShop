using ForexShop.Regime.Indicators;
using ForexShop.Regime.News;

namespace ForexShop.Regime;

/// <summary>
/// Aggregates per-indicator self-checks. Throws on the first failure. Invoked by the
/// determinism harness in step 4 and can be called manually at algorithm start during dev.
/// </summary>
public static class SelfChecks
{
    public static void RunAll()
    {
        SyntheticDxy.SelfCheck();
        AtrPercentileIndicator.SelfCheck();
        HurstDfaIndicator.SelfCheck();
        Lag1AutoCorrIndicator.SelfCheck();
        RangeExpansionIndicator.SelfCheck();
        DxyCorrAbsIndicator.SelfCheck();
        SpreadPercentileIndicator.SelfCheck();
        TickVolumePercentileIndicator.SelfCheck();
        AdxIndicator.SelfCheck();
        KurtosisIndicator.SelfCheck();
        VolOfVolIndicator.SelfCheck();
        OrderFlowImbalanceIndicator.SelfCheck();
        CrossPairCorrelationTracker.SelfCheck();
        NewsBlackout.SelfCheck();
    }
}
