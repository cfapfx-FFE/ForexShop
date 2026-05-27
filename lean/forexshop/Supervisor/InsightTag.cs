using System.Globalization;
using ForexShop.Regime;

namespace ForexShop.Supervisor;

/// <summary>
/// Parsed view of the JSON Tag both alphas attach to every <c>Insight</c>. Fields
/// match the contract documented in ARCHITECTURE.md §Alpha → PCM contract.
///
/// Strategy-specific extensions (ofiSign/ofiPct/trailBe1R/etc) are not parsed here —
/// PCM and RMM only need entry/stop/target/sourceModel for their decisions.
/// Unknown keys are ignored per the contract.
/// </summary>
public readonly record struct InsightTag(
    decimal Entry,
    decimal Stop,
    decimal Target,
    decimal RewardRiskRatio,
    string TargetSrc,
    bool RegimeOk,
    RegimeKind Kind,
    decimal BreakevenTriggerMfeR)
{
    public bool IsValid => Entry > 0m && Stop > 0m && Entry != Stop;

    /// <summary>
    /// Best-effort parser. Hand-rolled to match the alphas' hand-rolled writer
    /// (CultureInfo.InvariantCulture decimals, no Newtonsoft). Returns false if a
    /// required field is missing or non-finite.
    /// </summary>
    public static bool TryParse(string? json, out InsightTag tag)
    {
        tag = default;
        if (string.IsNullOrEmpty(json)) return false;

        decimal entry = 0, stop = 0, target = 0, rr = 0, beMfeR = 0;
        string targetSrc = "";
        bool regimeOk = false;
        RegimeKind kind = RegimeKind.Unknown;
        bool hasEntry = false, hasStop = false;

        var i = 0;
        while (i < json.Length)
        {
            // find next "key":value pair
            var keyStart = json.IndexOf('"', i);
            if (keyStart < 0) break;
            var keyEnd = json.IndexOf('"', keyStart + 1);
            if (keyEnd < 0) break;
            var key = json.AsSpan(keyStart + 1, keyEnd - keyStart - 1);

            var colon = json.IndexOf(':', keyEnd + 1);
            if (colon < 0) break;
            var valStart = colon + 1;
            while (valStart < json.Length && char.IsWhiteSpace(json[valStart])) valStart++;
            if (valStart >= json.Length) break;

            int valEnd;
            string raw;
            if (json[valStart] == '"')
            {
                valEnd = json.IndexOf('"', valStart + 1);
                if (valEnd < 0) break;
                raw = json.Substring(valStart + 1, valEnd - valStart - 1);
                i = valEnd + 1;
            }
            else
            {
                valEnd = valStart;
                while (valEnd < json.Length && json[valEnd] != ',' && json[valEnd] != '}') valEnd++;
                raw = json.Substring(valStart, valEnd - valStart).Trim();
                i = valEnd;
            }

            switch (key)
            {
                case var k when k.SequenceEqual("entry"):
                    if (TryDec(raw, out entry)) hasEntry = true; break;
                case var k when k.SequenceEqual("stop"):
                    if (TryDec(raw, out stop)) hasStop = true; break;
                case var k when k.SequenceEqual("target"):
                    TryDec(raw, out target); break;
                case var k when k.SequenceEqual("rr"):
                    TryDec(raw, out rr); break;
                case var k when k.SequenceEqual("targetSrc"):
                    targetSrc = raw; break;
                case var k when k.SequenceEqual("regimeOk"):
                    regimeOk = string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase); break;
                case var k when k.SequenceEqual("kind"):
                    System.Enum.TryParse(raw, ignoreCase: true, out kind); break;
                case var k when k.SequenceEqual("beMfeR"):
                    TryDec(raw, out beMfeR); break;
            }
        }

        if (!hasEntry || !hasStop) return false;
        tag = new InsightTag(entry, stop, target, rr, targetSrc, regimeOk, kind, beMfeR);
        return tag.IsValid;
    }

    private static bool TryDec(string raw, out decimal d)
        => decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out d);
}
