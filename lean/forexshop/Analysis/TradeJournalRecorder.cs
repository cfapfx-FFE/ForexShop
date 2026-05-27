using ForexShop.Execution;
using ForexShop.Regime;
using ForexShop.Supervisor;
using QuantConnect;
using QuantConnect.Algorithm;
using QuantConnect.Orders;

namespace ForexShop.Analysis;

/// <summary>
/// Owns the per-trade lifecycle: opens a working record when a position first
/// goes <c>Invested</c>, tracks unrealized PnL on every 1-min tick to maintain
/// MFE/MAE, finalizes the record and hands it to the sink when the position
/// goes flat. Exit reason is inferred from the closing fill's order tag plus
/// the kill-switch flags.
///
/// Lives on <c>ForexShopAlgorithm</c>; wired from the same OnOrderEvent +
/// Risk.Tick hooks that already exist, so no new scheduler is needed.
/// </summary>
public sealed class TradeJournalRecorder
{
    private readonly IRegimeService _regime;
    private readonly RiskState _risk;
    private readonly Action<TradeJournalEntry> _sink;
    private readonly Dictionary<Symbol, OpenTrade> _open = new();

    public TradeJournalRecorder(IRegimeService regime, RiskState risk,
                                Action<TradeJournalEntry> sink)
    {
        _regime = regime;
        _risk   = risk;
        _sink   = sink;
    }

    /// <summary>
    /// Called from <c>ForexShopAlgorithm.OnOrderEvent</c> after the supervisor
    /// has updated state. Inspects current holdings; opens a new trade record
    /// when none exists for the symbol and finalizes / emits the existing one
    /// when the position has just gone flat.
    /// </summary>
    public void OnFill(QCAlgorithm algo, OrderEvent evt, PendingEntry? pendingAtOpen,
                       OpenPosition? trackedAtOpen)
    {
        if (evt.Status != OrderStatus.Filled && evt.Status != OrderStatus.PartiallyFilled)
            return;

        var sym = evt.Symbol;
        var holding = algo.Portfolio[sym];

        // CLOSE detection: either Portfolio went flat OR position direction flipped
        // (single fill took +N → -M atomically). Both close the prior trade.
        if (_open.TryGetValue(sym, out var open))
        {
            var isFlat = !holding.Invested;
            var flipped = holding.Invested
                          && (open.Quantity > 0m) != (holding.Quantity > 0m);
            if (isFlat || flipped)
            {
                var ticket = algo.Transactions.GetOrderById(evt.OrderId);
                var exitReason = ClassifyExit(ticket?.Tag);
                var realized = holding.LastTradeProfit;
                var r = open.RiskAtStopCcy > 0m ? realized / open.RiskAtStopCcy : 0m;
                _sink(new TradeJournalEntry
                {
                    EntryUtc              = open.EntryUtc,
                    ExitUtc               = algo.UtcTime,
                    Symbol                = sym,
                    Source                = open.Source,
                    Direction             = open.Direction,
                    Quantity              = open.Quantity,
                    EntryPrice            = open.EntryPrice,
                    StopPrice             = open.StopPrice,
                    TargetPrice           = open.TargetPrice,
                    RrPlanned             = open.RrPlanned,
                    RiskAtStopAccountCcy  = open.RiskAtStopCcy,
                    RiskBps               = open.RiskBps,
                    CorrelationDiscount   = open.CorrDiscount,
                    Confidence            = open.Confidence,
                    ExitPrice             = evt.FillPrice,
                    ExitReason            = exitReason,
                    RealizedPnlAccountCcy = realized,
                    R                     = r,
                    MfeAccountCcy         = open.Mfe,
                    MaeAccountCcy         = open.Mae,
                    MfeR                  = open.RiskAtStopCcy > 0m ? open.Mfe / open.RiskAtStopCcy : 0m,
                    MaeR                  = open.RiskAtStopCcy > 0m ? open.Mae / open.RiskAtStopCcy : 0m,
                    DurationMinutes       = (int)(algo.UtcTime - open.EntryUtc).TotalMinutes,
                    AtEntry               = open.AtEntry,
                    AtExit                = CaptureContext(sym),
                });
                _open.Remove(sym);
            }
        }

        // OPEN detection: position is invested and we have no record yet (either fresh
        // entry, or just-closed flip with new direction from the same fill). Uses the
        // PendingEntry frozen by PCM so target/rr/stop reflect the alpha's plan.
        if (holding.Invested && !_open.ContainsKey(sym) && pendingAtOpen is not null)
        {
            var p = pendingAtOpen;
            _open[sym] = new OpenTrade
            {
                EntryUtc       = algo.UtcTime,
                Symbol         = sym,
                Source         = p.SourceModel,
                Direction      = p.Quantity >= 0 ? "Long" : "Short",
                Quantity       = p.Quantity,
                EntryPrice     = p.EntryPrice,
                StopPrice      = p.StopPrice,
                TargetPrice    = p.TargetPrice,
                RrPlanned      = p.RrPlanned,
                RiskAtStopCcy  = p.RiskAtStopAccountCcy,
                RiskBps        = p.RiskBps,
                CorrDiscount   = p.CorrelationDiscount,
                Confidence     = p.Confidence,
                AtEntry        = CaptureContext(sym),
                Mfe            = 0m,
                Mae            = 0m,
            };
        }
    }

    /// <summary>
    /// Called from the 1-min tick. Updates MFE/MAE for every open trade.
    /// </summary>
    public void OnTick(QCAlgorithm algo)
    {
        if (_open.Count == 0) return;
        foreach (var open in _open.Values)
        {
            var unrealized = algo.Portfolio[open.Symbol].UnrealizedProfit;
            if (unrealized > open.Mfe) open.Mfe = unrealized;
            if (unrealized < open.Mae) open.Mae = unrealized;
        }
    }

    /// <summary>End-of-run flush: anything still open closes as "end-of-run" using last known price.</summary>
    public void FlushOpen(QCAlgorithm algo)
    {
        if (_open.Count == 0) return;
        foreach (var (sym, open) in _open)
        {
            var holding = algo.Portfolio[sym];
            var realized = holding.UnrealizedProfit;
            var ctx = CaptureContext(sym);
            var r = open.RiskAtStopCcy > 0m ? realized / open.RiskAtStopCcy : 0m;
            _sink(new TradeJournalEntry
            {
                EntryUtc              = open.EntryUtc,
                ExitUtc               = algo.UtcTime,
                Symbol                = sym,
                Source                = open.Source,
                Direction             = open.Direction,
                Quantity              = open.Quantity,
                EntryPrice            = open.EntryPrice,
                StopPrice             = open.StopPrice,
                TargetPrice           = open.TargetPrice,
                RrPlanned             = open.RrPlanned,
                RiskAtStopAccountCcy  = open.RiskAtStopCcy,
                RiskBps               = open.RiskBps,
                CorrelationDiscount   = open.CorrDiscount,
                Confidence            = open.Confidence,
                ExitPrice             = holding.Price,
                ExitReason            = "end-of-run",
                RealizedPnlAccountCcy = realized,
                R                     = r,
                MfeAccountCcy         = open.Mfe,
                MaeAccountCcy         = open.Mae,
                MfeR                  = open.RiskAtStopCcy > 0m ? open.Mfe / open.RiskAtStopCcy : 0m,
                MaeR                  = open.RiskAtStopCcy > 0m ? open.Mae / open.RiskAtStopCcy : 0m,
                DurationMinutes       = (int)(algo.UtcTime - open.EntryUtc).TotalMinutes,
                AtEntry               = open.AtEntry,
                AtExit                = ctx,
            });
        }
        _open.Clear();
    }

    private string ClassifyExit(string? tag)
    {
        if (string.Equals(tag, RiskAwareImmediateExecutionModel.RiskStopTag, StringComparison.Ordinal))
            return "stop";
        if (_risk.WeeklyKilled || _risk.DailyKilled) return "kill";
        return "opposing-signal";
    }

    private RegimeContext CaptureContext(Symbol sym)
    {
        if (!_regime.TryGet(sym, out var s))
            return default;  // all-zero context if snapshot missing (rare)
        return new RegimeContext(
            s.HurstExponent, s.AtrPercentile, s.AtrBucket, s.Adx, s.VolOfVol,
            s.Lag1AutoCorr, s.ReturnKurtosis, s.RangeExpansionRatio, s.DxyCorrAbs,
            s.SpreadPercentile, s.TickVolumePercentile,
            s.OrderFlowImbalancePercentile, s.OrderFlowImbalanceSign,
            s.Session, s.NewsBlackout, s.IsStale, s.Kind);
    }

    /// <summary>Mutable working record while the trade is open.</summary>
    private sealed class OpenTrade
    {
        public DateTime EntryUtc;
        public Symbol Symbol = null!;
        public string Source = "";
        public string Direction = "";
        public decimal Quantity;
        public decimal EntryPrice;
        public decimal StopPrice;
        public decimal TargetPrice;
        public decimal RrPlanned;
        public decimal RiskAtStopCcy;
        public decimal RiskBps;
        public decimal CorrDiscount;
        public decimal Confidence;
        public RegimeContext AtEntry;
        public decimal Mfe;
        public decimal Mae;
    }
}
