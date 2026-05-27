namespace ForexShop.Regime.News;

/// <summary>
/// "Is this UTC moment within ±HalfWindow of any Tier-1 scheduled release?" — a pure lookup
/// against a pre-loaded <see cref="EconomicCalendar"/>. No mutation, no internal state.
/// </summary>
public sealed class NewsBlackout
{
    public EconomicCalendar Calendar { get; }
    public TimeSpan HalfWindow { get; }

    public NewsBlackout(EconomicCalendar calendar, TimeSpan halfWindow)
    {
        if (halfWindow <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(halfWindow));
        Calendar = calendar;
        HalfWindow = halfWindow;
    }

    public bool IsBlackout(DateTime utc)
    {
        if (Calendar.Count == 0) return false;
        var i = Calendar.IndexOfNearest(utc);
        var delta = (utc - Calendar.Events[i].TimeUtc).Duration();
        return delta <= HalfWindow;
    }

    public static void SelfCheck()
    {
        var t0 = new DateTime(2025, 1, 15, 13, 30, 0, DateTimeKind.Utc);
        var t1 = new DateTime(2025, 1, 15, 18, 0, 0, DateTimeKind.Utc);
        var cal = new EconomicCalendar(new[]
        {
            new EconomicEvent(t0, "USD", "CPI"),
            new EconomicEvent(t1, "USD", "FOMC"),
        });
        var nb = new NewsBlackout(cal, TimeSpan.FromMinutes(30));

        // Exact event time → blackout.
        if (!nb.IsBlackout(t0)) throw new Exception("exact event time should be blackout");
        // +29 min → still blackout.
        if (!nb.IsBlackout(t0.AddMinutes(29))) throw new Exception("+29min should be blackout");
        // +30 min exactly → blackout (≤ half-window).
        if (!nb.IsBlackout(t0.AddMinutes(30))) throw new Exception("+30min exact should be blackout");
        // +31 min → clear.
        if (nb.IsBlackout(t0.AddMinutes(31))) throw new Exception("+31min should be clear");
        // -29 min → blackout.
        if (!nb.IsBlackout(t0.AddMinutes(-29))) throw new Exception("-29min should be blackout");
        // -31 min → clear.
        if (nb.IsBlackout(t0.AddMinutes(-31))) throw new Exception("-31min should be clear");
        // Midpoint between two events, both far away → clear.
        var midpoint = new DateTime(2025, 1, 15, 15, 45, 0, DateTimeKind.Utc);
        if (nb.IsBlackout(midpoint)) throw new Exception("midpoint should be clear");
        // Near second event.
        if (!nb.IsBlackout(t1.AddMinutes(-10))) throw new Exception("near FOMC should be blackout");

        // Empty calendar → never blackout.
        var empty = new NewsBlackout(new EconomicCalendar(Array.Empty<EconomicEvent>()),
                                     TimeSpan.FromMinutes(30));
        if (empty.IsBlackout(t0)) throw new Exception("empty calendar should never blackout");
    }
}
