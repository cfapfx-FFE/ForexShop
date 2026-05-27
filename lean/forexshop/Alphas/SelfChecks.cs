namespace ForexShop.Alphas;

/// <summary>
/// Aggregates per-alpha self-checks. Mirrors <see cref="ForexShop.Regime.SelfChecks"/>
/// but for the alpha layer. Throws on the first failure. Invoked by the test runner;
/// keep extending as new alphas land.
/// </summary>
public static class SelfChecks
{
    public static void RunAll()
    {
        VwapReversionAlpha.SelfCheck();
        TrendPullbackAlpha.SelfCheck();
    }
}
