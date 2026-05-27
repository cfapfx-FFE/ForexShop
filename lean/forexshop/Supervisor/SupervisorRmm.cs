using ForexShop.Regime;
using ForexShop.Regime.News;
using QuantConnect;
using QuantConnect.Algorithm;
using QuantConnect.Algorithm.Framework.Portfolio;
using QuantConnect.Algorithm.Framework.Risk;

namespace ForexShop.Supervisor;

/// <summary>
/// Negative-sizing RMM. Vetoes incoming <see cref="IPortfolioTarget"/>s on portfolio
/// state and re-checks the regime gates the alpha already applied at <c>emitUtc</c>
/// (state may have drifted between emit and execution).
///
/// LEAN order of operations: see VolScaledPcm. RMM runs AFTER PCM has produced
/// sized targets, BEFORE ExecutionModel sends orders. Returning a zero-quantity
/// target for a symbol overrides the PCM-issued target for that symbol.
///
/// Veto precedence (first match wins; weekly &gt; daily &gt; intraday &gt; other):
///   1. WeeklyKilled (catastrophic; flatten + block until manual reset)
///   2. DailyKilled (daily-loss OR intraday DD; flatten + block until 07:00 UTC)
///   3. NewsBlackout (re-check at fill time)
///   4. RegimeSnapshot.IsStale
///   5. SpreadPercentile &gt; cap
///   6. Concurrency cap (MaxConcurrentPositions)
///   7. Per-pair cap (MaxPerPairConcurrent)
///   8. Per-strategy daily-trade cap
///
/// What this class deliberately does NOT do:
///   • Strategy-specific logic beyond the per-strategy daily-trade cap (dispatched
///     on Insight.SourceModel as documented in ARCHITECTURE.md). All other vetoes
///     are portfolio/risk-state only.
///   • Recompute correlation. Reads <see cref="IRegimeService.LatestCrossCorrelation"/>
///     for any cluster-aware logic.
///   • Re-size. PCM owns positive sizing; RMM can only zero or pass-through.
/// </summary>
public sealed class SupervisorRmm : RiskManagementModel
{
    private readonly IRegimeService _regime;
    private readonly RiskState _risk;
    private readonly NewsBlackout _news;
    private readonly SupervisorConfig _cfg;
    private readonly ISupervisorAudit _audit;
    private readonly VolScaledPcm _pcm;  // to clear pending entries on veto

    private bool _killSwitchFiredOnce;   // ensure flatten-all only emits once per trip

    public SupervisorRmm(
        IRegimeService regime,
        RiskState risk,
        NewsBlackout news,
        SupervisorConfig cfg,
        ISupervisorAudit audit,
        VolScaledPcm pcm)
    {
        _regime = regime;
        _risk   = risk;
        _news   = news;
        _cfg    = cfg;
        _audit  = audit;
        _pcm    = pcm;
    }

    public override IEnumerable<IPortfolioTarget> ManageRisk(QCAlgorithm algorithm, IPortfolioTarget[] targets)
    {
        // Refresh state at the top of the pass so kill-switch checks are fresh.
        _risk.Tick(algorithm, algorithm.UtcTime);
        _risk.RecomputeOpenRisk(algorithm);

        // ----- Kill switches: flatten-all on first trip -----------------------
        if (_risk.WeeklyKilled || _risk.DailyKilled)
        {
            if (!_killSwitchFiredOnce)
            {
                _killSwitchFiredOnce = true;
                AuditKill(algorithm, _risk.WeeklyKilled ? AuditReason.VetoWeeklyKill
                                                       : ResolveDailyReason());
                // Yield zero-targets for every currently-held symbol AND every incoming target.
                var seen = new HashSet<Symbol>();
                foreach (var s in algorithm.Portfolio.Keys)
                {
                    if (algorithm.Portfolio[s].Invested && seen.Add(s))
                        yield return new PortfolioTarget(s, 0m);
                }
                foreach (var t in targets)
                {
                    if (seen.Add(t.Symbol))
                        yield return new PortfolioTarget(t.Symbol, 0m);
                    _pcm.ClearPending(t.Symbol);
                }
                yield break;
            }
            // Subsequent passes while killed: zero every incoming new target.
            foreach (var t in targets)
            {
                if (t.Quantity == 0m) continue;
                AuditVeto(algorithm, t, _risk.WeeklyKilled ? AuditReason.VetoWeeklyKill
                                                          : ResolveDailyReason(), "");
                _pcm.ClearPending(t.Symbol);
                yield return new PortfolioTarget(t.Symbol, 0m);
            }
            yield break;
        }

        // Once we're back below thresholds, allow the next trip to fire flatten-all again.
        _killSwitchFiredOnce = false;

        // ----- Per-target gating ----------------------------------------------
        foreach (var t in targets)
        {
            if (t.Quantity == 0m)
            {
                // Pass-through: this is either a PCM rejection or a flatten signal.
                yield return t;
                continue;
            }

            // Skip targets that are not net-new entries (e.g. closes / adjustments).
            var currentlyHeld = algorithm.Portfolio[t.Symbol].Invested;
            if (currentlyHeld)
            {
                yield return t;
                continue;
            }

            if (!_pcm.Pending.TryGetValue(t.Symbol, out var pending))
            {
                // Defensive: a new-entry target without a matching pending record. Pass through.
                yield return t;
                continue;
            }

            // 3. News blackout re-check (defense against state drift between emit and fill).
            if (_cfg.RecheckNewsAtFill && _news.IsBlackout(algorithm.UtcTime))
            {
                Reject(algorithm, t, AuditReason.VetoNewsBlackout, "");
                yield return new PortfolioTarget(t.Symbol, 0m);
                continue;
            }

            // 4/5. Regime snapshot — staleness + spread.
            if (!_regime.TryGet(t.Symbol, out var snap))
            {
                Reject(algorithm, t, AuditReason.VetoNoSnapshot, "");
                yield return new PortfolioTarget(t.Symbol, 0m);
                continue;
            }
            if (_cfg.RecheckRegimeStaleAtFill && snap.IsStale)
            {
                Reject(algorithm, t, AuditReason.VetoRegimeStale, "");
                yield return new PortfolioTarget(t.Symbol, 0m);
                continue;
            }
            if (snap.SpreadPercentile > _cfg.SpreadPercentileVetoMax)
            {
                Reject(algorithm, t, AuditReason.VetoSpread,
                    $"spreadPct={snap.SpreadPercentile:0.##}");
                yield return new PortfolioTarget(t.Symbol, 0m);
                continue;
            }

            // 6. Concurrency cap.
            if (_risk.OpenPositionCount >= _cfg.MaxConcurrentPositions)
            {
                Reject(algorithm, t, AuditReason.VetoConcurrencyCap,
                    $"open={_risk.OpenPositionCount}");
                yield return new PortfolioTarget(t.Symbol, 0m);
                continue;
            }

            // 7. Per-pair cap.
            if (_risk.OpenPositions.ContainsKey(t.Symbol)
                && _cfg.MaxPerPairConcurrent <= 1)
            {
                Reject(algorithm, t, AuditReason.VetoPerPairCap, "");
                yield return new PortfolioTarget(t.Symbol, 0m);
                continue;
            }

            // 8. Per-strategy daily-trade cap.
            if (_cfg.MaxPerStrategyTradesPerDay.TryGetValue(pending.SourceModel, out var cap))
            {
                _risk.TradesTodayByStrategy.TryGetValue(pending.SourceModel, out var soFar);
                if (soFar >= cap)
                {
                    Reject(algorithm, t, AuditReason.VetoPerStrategyCap,
                        $"strat={pending.SourceModel} count={soFar} cap={cap}");
                    yield return new PortfolioTarget(t.Symbol, 0m);
                    continue;
                }
            }

            // ----- Approved: count intent against the per-strategy cap & let
            // it through. We deliberately do NOT clear the pending entry here —
            // the algorithm's OnOrderEvent looks it up on the first Fill to call
            // RiskState.TrackEntryFilled (which populates OpenPositions with the
            // frozen risk-at-stop). VolScaledPcm.EvictStalePending caps the leak
            // window if the broker never fills the order.
            _risk.TrackEntryApproved(pending.SourceModel);
            yield return t;
        }
    }

    private string ResolveDailyReason()
    {
        // _risk.KillReason is set at trip time; map back to the audit code.
        var k = _risk.KillReason ?? "";
        if (k.StartsWith("intraday-dd", StringComparison.Ordinal)) return AuditReason.VetoIntradayDdKill;
        return AuditReason.VetoDailyKill;
    }

    private void Reject(QCAlgorithm algo, IPortfolioTarget t, string reason, string notes)
    {
        AuditVeto(algo, t, reason, notes);
        _pcm.ClearPending(t.Symbol);
    }

    private void AuditVeto(QCAlgorithm algo, IPortfolioTarget t, string reason, string notes)
    {
        _pcm.Pending.TryGetValue(t.Symbol, out var p);
        _audit.Write(new AuditRecord(
            Utc: algo.UtcTime,
            Kind: "veto",
            Reason: reason,
            Symbol: t.Symbol,
            SourceModel: p?.SourceModel ?? "",
            Quantity: 0m,
            RiskBps: p?.RiskBps ?? 0m,
            OpenRiskBps: _risk.OpenRiskBps,
            OpenPositions: _risk.OpenPositionCount,
            DailyPnLBps: _risk.DailyPnLBps,
            IntradayDdBps: _risk.IntradayDrawdownBps,
            WeeklyDdBps: _risk.WeeklyDrawdownBps,
            Confidence: p?.Confidence ?? 0m,
            CorrelationDiscount: p?.CorrelationDiscount ?? 1m,
            Notes: notes));
    }

    private void AuditKill(QCAlgorithm algo, string reason)
    {
        _audit.Write(new AuditRecord(
            Utc: algo.UtcTime,
            Kind: "kill",
            Reason: AuditReason.FlattenAll,
            Symbol: null,
            SourceModel: "",
            Quantity: 0m,
            RiskBps: 0m,
            OpenRiskBps: _risk.OpenRiskBps,
            OpenPositions: _risk.OpenPositionCount,
            DailyPnLBps: _risk.DailyPnLBps,
            IntradayDdBps: _risk.IntradayDrawdownBps,
            WeeklyDdBps: _risk.WeeklyDrawdownBps,
            Confidence: 0m,
            CorrelationDiscount: 1m,
            Notes: $"trip={reason} killReason={_risk.KillReason}"));
    }
}
