namespace ForexShop.Regime;

/// <summary>
/// Trading session, derived from bar end-time in UTC.
/// Boundaries align with the 07:00–21:00 UTC trading window.
/// Frankfurt opens 07:00, London 08:00, NY 13:00, London close 16:00, NY close 21:00.
/// </summary>
public enum Session
{
    OutsideHours,      // <07:00 or >=21:00 UTC
    FrankfurtOnly,     // 07:00–08:00
    LondonOnly,        // 08:00–13:00
    LondonNyOverlap,   // 13:00–16:00
    NyOnly             // 16:00–21:00
}

public enum AtrBucket { Low, Normal, High }

public static class SessionClassifier
{
    /// <summary>Classifies a UTC timestamp into the trading session it falls into.</summary>
    public static Session Classify(DateTime utc)
    {
        var t = utc.TimeOfDay;
        if (t < new TimeSpan(7, 0, 0))  return Session.OutsideHours;
        if (t < new TimeSpan(8, 0, 0))  return Session.FrankfurtOnly;
        if (t < new TimeSpan(13, 0, 0)) return Session.LondonOnly;
        if (t < new TimeSpan(16, 0, 0)) return Session.LondonNyOverlap;
        if (t < new TimeSpan(21, 0, 0)) return Session.NyOnly;
        return Session.OutsideHours;
    }
}
