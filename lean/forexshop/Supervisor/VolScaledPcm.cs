using ForexShop.Regime;
using QuantConnect;
using QuantConnect.Algorithm;
using QuantConnect.Algorithm.Framework.Alphas;
using QuantConnect.Algorithm.Framework.Portfolio;
using QuantConnect.Data.UniverseSelection;

namespace ForexShop.Supervisor;

/// <summary>
/// Positive-sizing PCM. Converts each fresh <see cref="Insight"/> into one
/// <see cref="IPortfolioTarget"/> sized to a fixed bps-of-equity risk-at-stop,
/// scaled by alpha confidence and correlation discount, and capped by the open-risk
/// heat budget.
///
/// LEAN order of operations (every algorithm step):
///   1. Alpha.Update returns IEnumerable&lt;Insight&gt;.
///   2. InsightManager buffers active insights.
///   3. PortfolioConstructionModel.CreateTargets(algorithm, insights) -> IPortfolioTarget[]
///      (THIS class — positive sizing only).
///   4. RiskManagementModel.ManageRisk(algorithm, targets) -> mutated/zeroed targets
///      (SupervisorRmm — negative sizing only).
///   5. ExecutionModel.Execute(algorithm, finalTargets) sends orders.
///   6. OnOrderEvent updates RiskState on fill.
///
/// PCM responsibilities (positive sizing):
///   • Parse tag → entry/stop → risk-per-unit in quote currency.
///   • Compute base risk cash = equity × MaxRiskPerTradeBps / 1e4.
///   • Multiply by min(Insight.Confidence, 1.0); null is treated as full conviction.
///   • Apply correlation discount when an open same-direction position on a pair
///     with |ρ| > CorrelationThreshold already exists.
///   • Scale down if the proposed risk would breach the open-risk heat budget.
///   • Reject (return quantity=0 target) if the post-scaling risk falls below
///     MinRiskPerTradeBps.
///
/// PCM does NOT:
///   • Read RiskState kill-switch flags — that's RMM. PCM may emit a sized target
///     that RMM later zeros (with audit reason "veto-*").
///   • Re-check news / spread — that's RMM and the alpha pre-filter.
///   • Per-pair cap — that's RMM.
/// </summary>
public sealed class VolScaledPcm : PortfolioConstructionModel
{
    private readonly IRegimeService _regime;
    private readonly RiskState _risk;
    private readonly SupervisorConfig _cfg;
    private readonly ISupervisorAudit _audit;

    // Symbol -> last entry direction we emitted; used so RMM/OnOrderEvent can
    // reconstruct the intended direction after a partial-fill cancel.
    private readonly Dictionary<Symbol, PendingEntry> _pending = new();

    /// <summary>What PCM sized but hasn't been confirmed by a fill yet. Cleared by RMM (on veto) or OnOrderEvent (on fill/cancel).</summary>
    public IReadOnlyDictionary<Symbol, PendingEntry> Pending => _pending;

    public VolScaledPcm(
        IRegimeService regime,
        RiskState risk,
        SupervisorConfig cfg,
        ISupervisorAudit audit)
    {
        _regime = regime;
        _risk   = risk;
        _cfg    = cfg;
        _audit  = audit;
    }

    /// <summary>
    /// TTL for sized-but-not-filled pending entries. If an RMM-approved target is never
    /// filled (broker rejects, market gaps past stop, etc.) the pending slot would leak —
    /// this caps the leak window to a couple of bar periods. Evicted on every PCM pass.
    /// </summary>
    public TimeSpan PendingEntryTtl { get; init; } = TimeSpan.FromMinutes(30);

    public override IEnumerable<IPortfolioTarget> CreateTargets(QCAlgorithm algorithm, Insight[] insights)
    {
        // Evict stale pending entries every pass, even if no new insights arrive,
        // so a string of empty passes still clears phantom-heat leaks.
        EvictStalePending(algorithm.UtcTime);

        if (insights.Length == 0) yield break;

        // Refresh derived figures before sizing so heat-cap math sees the current truth.
        _risk.Tick(algorithm, algorithm.UtcTime);
        _risk.RecomputeOpenRisk(algorithm);

        var equity = algorithm.Portfolio.TotalPortfolioValue;
        if (equity <= 0m)
        {
            foreach (var ins in insights)
                Audit(ins, AuditReason.SizingZeroEquity, 0m, 0m, 1m, "equity<=0");
            yield break;
        }

        foreach (var ins in insights)
        {
            if (!InsightTag.TryParse(ins.Tag, out var tag))
            {
                Audit(ins, string.IsNullOrEmpty(ins.Tag)
                          ? AuditReason.SizingTagMissing
                          : AuditReason.SizingTagInvalid,
                    0m, 0m, 1m, "");
                yield return new PortfolioTarget(ins.Symbol, 0m);
                continue;
            }

            // ---- (1) Base risk-cash budget in account currency ---------------------
            var confidence = ins.Confidence ?? (double)_cfg.NullConfidenceDefault;
            confidence = System.Math.Clamp(confidence, 0.0, 1.0);
            var baseRiskCash = equity * _cfg.MaxRiskPerTradeBps / 10000m * (decimal)confidence;

            // ---- (2) Correlation discount ------------------------------------------
            var corrDiscount = ComputeCorrelationDiscount(ins, out var corrPeer);
            var riskCash = baseRiskCash * corrDiscount;

            // ---- (3) Heat-cap fit --------------------------------------------------
            var heatBudgetBps = System.Math.Max(0m, _cfg.MaxOpenRiskHeatBps - _risk.OpenRiskBps);
            var heatBudgetCash = equity * heatBudgetBps / 10000m;
            if (riskCash > heatBudgetCash) riskCash = heatBudgetCash;

            // ---- (4) Floor check ---------------------------------------------------
            var riskBps = riskCash / equity * 10000m;
            if (riskBps < _cfg.MinRiskPerTradeBps)
            {
                Audit(ins, AuditReason.SizingRiskTooSmall, 0m, riskBps, corrDiscount,
                    $"heatLeft={heatBudgetBps:0.#}bps");
                yield return new PortfolioTarget(ins.Symbol, 0m);
                continue;
            }

            // ---- (5) Convert to units --------------------------------------------
            // riskPerUnit in account-currency = |entry - stop| * quoteCcy->accountCcy FX.
            var riskPerUnitQuote = System.Math.Abs(tag.Entry - tag.Stop);
            var quoteToAccount   = QuoteToAccountConversion(algorithm, ins.Symbol);
            var riskPerUnitAcct  = riskPerUnitQuote * quoteToAccount;
            if (riskPerUnitAcct <= 0m)
            {
                Audit(ins, AuditReason.SizingTagInvalid, 0m, riskBps, corrDiscount, "riskPerUnit<=0");
                yield return new PortfolioTarget(ins.Symbol, 0m);
                continue;
            }
            var qty = riskCash / riskPerUnitAcct;
            if (ins.Direction == InsightDirection.Down) qty = -qty;

            // Record what we're handing to RMM so OnOrderEvent + RMM can both reason
            // about the same entry/stop without re-parsing the tag.
            _pending[ins.Symbol] = new PendingEntry(
                ins.Symbol, ins.SourceModel, qty, tag.Entry, tag.Stop,
                riskCash, riskBps, corrDiscount, (decimal)confidence,
                algorithm.UtcTime,
                tag.Target, tag.RewardRiskRatio, tag.Kind, tag.BreakevenTriggerMfeR);

            // Prepend RegimeKind to the notes so Phase 2 can stratify sizing rows by
            // regime cell. Read from the insight tag (pinned at alpha gate-time) rather
            // than the live RegimeSnapshot — the latter may have rolled to the next M15
            // bar by the time PCM sizes, masking which Kind the alpha actually decided on.
            var notes = string.IsNullOrEmpty(corrPeer)
                ? $"kind={tag.Kind}"
                : $"kind={tag.Kind} {corrPeer}";
            Audit(ins, AuditReason.Sized, qty, riskBps, corrDiscount, notes);
            yield return new PortfolioTarget(ins.Symbol, qty);
        }
    }

    public void ClearPending(Symbol s) => _pending.Remove(s);

    private void EvictStalePending(DateTime utcNow)
    {
        if (_pending.Count == 0) return;
        var cutoff = utcNow - PendingEntryTtl;
        List<Symbol>? toRemove = null;
        foreach (var kv in _pending)
        {
            if (kv.Value.EmitUtc < cutoff)
                (toRemove ??= new List<Symbol>()).Add(kv.Key);
        }
        if (toRemove is null) return;
        foreach (var s in toRemove) _pending.Remove(s);
    }

    // -------------------------------------------------------------------------
    // Correlation discount: if there's an already-open position on a pair whose
    // |ρ| with this insight's symbol exceeds CorrelationThreshold AND the existing
    // direction equals the proposed direction, multiply size by CorrelationDiscount.
    //
    // Returns (discount, "<peer>:<rho>") so the audit log can name the trigger.
    // -------------------------------------------------------------------------
    private decimal ComputeCorrelationDiscount(Insight ins, out string note)
    {
        note = "";
        if (_risk.OpenPositions.Count == 0) return 1m;
        var matrix = _regime.LatestCrossCorrelation;
        if (matrix is null) return 1m;

        var insTicker = ins.Symbol.Value;
        var insDir = ins.Direction;

        foreach (var p in _risk.OpenPositions.Values)
        {
            if (p.Symbol == ins.Symbol) continue;
            var peerTicker = p.Symbol.Value;
            var rho = matrix.AbsCorrOf(insTicker, peerTicker);
            if (rho <= _cfg.CorrelationThreshold) continue;

            // Same-direction test: open Quantity > 0 == InsightDirection.Up.
            var peerLong = p.Quantity > 0m;
            var insLong  = insDir == InsightDirection.Up;
            if (peerLong != insLong) continue;

            note = $"corrPeer={peerTicker}@{rho:0.##}";
            return _cfg.CorrelationDiscount;
        }
        return 1m;
    }

    /// <summary>
    /// Convert one unit of quote currency to account currency. For an FX symbol
    /// like EURUSD, quote = USD; for EURJPY, quote = JPY. Uses LEAN's CashBook,
    /// which is the same conversion engine used by Portfolio valuation, so our
    /// risk math agrees with NAV math.
    /// </summary>
    private static decimal QuoteToAccountConversion(QCAlgorithm algo, Symbol symbol)
    {
        var sec = algo.Securities[symbol];
        var quoteCcy = sec.QuoteCurrency.Symbol;
        if (string.Equals(quoteCcy, algo.AccountCurrency, StringComparison.Ordinal)) return 1m;
        return algo.Portfolio.CashBook[quoteCcy].ConversionRate;
    }

    private void Audit(Insight ins, string reason, decimal qty, decimal riskBps, decimal corrDiscount, string notes)
    {
        _audit.Write(new AuditRecord(
            Utc: ins.GeneratedTimeUtc,
            Kind: reason == AuditReason.Sized ? "sizing" : "sizing",
            Reason: reason,
            Symbol: ins.Symbol,
            SourceModel: ins.SourceModel,
            Quantity: qty,
            RiskBps: riskBps,
            OpenRiskBps: _risk.OpenRiskBps,
            OpenPositions: _risk.OpenPositionCount,
            DailyPnLBps: _risk.DailyPnLBps,
            IntradayDdBps: _risk.IntradayDrawdownBps,
            WeeklyDdBps: _risk.WeeklyDrawdownBps,
            Confidence: (decimal)(ins.Confidence ?? (double)_cfg.NullConfidenceDefault),
            CorrelationDiscount: corrDiscount,
            Notes: notes));
    }

    // LEAN insists PCM responds to universe changes for the framework lifecycle;
    // we have a static universe (subscribed in Initialize) so this is a no-op.
    public override void OnSecuritiesChanged(QCAlgorithm algorithm, SecurityChanges changes) { }
}

/// <summary>
/// Sized-but-not-yet-filled record. Lives on the PCM, read by RMM (to know the
/// pre-discount risk it can subtract on veto) and by OnOrderEvent (to attach the
/// frozen risk-at-stop to the open position).
/// </summary>
public sealed record PendingEntry(
    Symbol Symbol,
    string SourceModel,
    decimal Quantity,
    decimal EntryPrice,
    decimal StopPrice,
    decimal RiskAtStopAccountCcy,
    decimal RiskBps,
    decimal CorrelationDiscount,
    decimal Confidence,
    DateTime EmitUtc,
    // Carried for the trade journal so the closed-trade row records what the
    // alpha intended, not just what risk math computed. Not used by sizing.
    decimal TargetPrice,
    decimal RrPlanned,
    ForexShop.Regime.RegimeKind Kind,
    // Post-fill stop-management trigger emitted by the alpha (Insight tag "beMfeR").
    // Main.cs Tick mutates the bracket stop to entry once peak MFE crosses this
    // many R. 0 = disabled. Not used by sizing.
    decimal BreakevenTriggerMfeR
);
