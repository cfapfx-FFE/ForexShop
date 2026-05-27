using ForexShop.Regime.Math;

namespace ForexShop.Regime;

/// <summary>
/// ICE-style synthetic DXY built from M15 log-returns of six USD pairs.
///
/// ICE DXY = 50.14348112 × EURUSD^-0.576 × USDJPY^+0.136 × GBPUSD^-0.119
///                       × USDCAD^+0.091 × USDSEK^+0.042 × USDCHF^+0.036
///
/// In log-returns the constant drops out and exponents become signed weights:
///   dlog(DXY) = -0.576·dlog(EURUSD) + 0.136·dlog(USDJPY) - 0.119·dlog(GBPUSD)
///             + 0.091·dlog(USDCAD) + 0.042·dlog(USDSEK) + 0.036·dlog(USDCHF)
///
/// EURUSD and GBPUSD enter with a MINUS sign because they're quoted with USD as the quote
/// currency — a rise in EURUSD = USD weakening = DXY falls.
///
/// We feed log-returns synchronized to one M15 timestamp. If any contributor is missing for
/// that timestamp, that bar's DXY return is skipped (returns null) — the consumer's rolling
/// correlation window simply doesn't advance.
/// </summary>
public sealed class SyntheticDxy
{
    private static readonly (string Ticker, double SignedWeight)[] Components =
    {
        ("EURUSD", -0.576),
        ("USDJPY", +0.136),
        ("GBPUSD", -0.119),
        ("USDCAD", +0.091),
        ("USDSEK", +0.042),
        ("USDCHF", +0.036),
    };

    public static IReadOnlyList<string> RequiredTickers =>
        Components.Select(c => c.Ticker).ToArray();

    /// <summary>
    /// Compute the synthetic DXY log-return for one timestamp. Returns null if any required
    /// contributor's log-return is absent. Strict-by-default — incomplete bars don't propagate.
    /// </summary>
    public static double? ComputeLogReturn(IReadOnlyDictionary<string, double> contributorLogReturns)
    {
        double sum = 0;
        for (int i = 0; i < Components.Length; i++)
        {
            var (ticker, w) = Components[i];
            if (!contributorLogReturns.TryGetValue(ticker, out var r) ||
                double.IsNaN(r) || double.IsInfinity(r))
            {
                return null;
            }
            sum += w * r;
        }
        return sum;
    }

    public static void SelfCheck()
    {
        // 1. Weights sum to 1.000 (within rounding) — sanity on the ICE weighting.
        double absSum = Components.Sum(c => System.Math.Abs(c.SignedWeight));
        if (System.Math.Abs(absSum - 1.000) > 0.001)
            throw new Exception($"DXY |weights| sum = {absSum:F4}, expected ~1.000");

        // 2. A +1% move in EURUSD alone yields -0.576% on DXY.
        var dict = new Dictionary<string, double>
        {
            ["EURUSD"] = 0.01, ["USDJPY"] = 0, ["GBPUSD"] = 0,
            ["USDCAD"] = 0,    ["USDSEK"] = 0, ["USDCHF"] = 0,
        };
        var r = ComputeLogReturn(dict);
        if (r is null || System.Math.Abs(r.Value - (-0.00576)) > 1e-9)
            throw new Exception($"DXY +1% EURUSD test: got {r}, expected -0.00576");

        // 3. Missing contributor → null.
        var partial = new Dictionary<string, double> { ["EURUSD"] = 0.01 };
        if (ComputeLogReturn(partial) is not null)
            throw new Exception("DXY missing-contributor should return null");
    }
}
