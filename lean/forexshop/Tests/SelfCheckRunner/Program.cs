using ForexShop.Tests;

try
{
    Console.WriteLine("[1/3] Indicator self-checks…");
    ForexShop.Regime.SelfChecks.RunAll();
    Console.WriteLine("      OK");

    Console.WriteLine("[2/3] Alpha self-checks…");
    ForexShop.Alphas.SelfChecks.RunAll();
    Console.WriteLine("      OK");

    Console.WriteLine("[3/3] RegimeService determinism + warmup fixture…");
    DeterminismFixture.Run();
    Console.WriteLine("      OK");

    Console.WriteLine();
    Console.WriteLine("All checks passed.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine();
    Console.Error.WriteLine($"FAIL: {ex.Message}");
    Console.Error.WriteLine(ex.StackTrace);
    return 1;
}
