using QuantConnect.Algorithm;
using QuantConnect.Algorithm.Framework.Execution;
using QuantConnect.Algorithm.Framework.Portfolio;
using QuantConnect.Data.UniverseSelection;
using QuantConnect.Orders;

namespace ForexShop.Execution;

/// <summary>
/// Drop-in replacement for <c>ImmediateExecutionModel</c> that EXCLUDES bracket-stop
/// tickets (tag = <see cref="RiskStopTag"/>) when computing the order delta against
/// the desired portfolio target. Required because <c>SyncBracketStop</c> submits a
/// closing stop ticket whose absolute quantity equals the held position. The default
/// execution model adds open-order quantities to the held quantity to avoid
/// double-ordering — so a bracket stop nets the position to zero in its view, the
/// still-active PCM target then looks unmet, and it submits the entry market order
/// AGAIN every bar until margin rejects. One real-world consequence: a single
/// VwapReversion insight on GBPUSD pyramided to 24× planned size and lost ~$8k on
/// a 50bps-budgeted trade.
///
/// Behaviour matches <c>ImmediateExecutionModel</c> in every other respect (lot-size
/// adjustment, OrderByMarginImpact ordering, fulfilled-target sweep).
/// </summary>
public sealed class RiskAwareImmediateExecutionModel : ExecutionModel
{
    /// <summary>The tag used by <c>ForexShopAlgorithm.SyncBracketStop</c>. Tickets
    /// carrying this tag are treated as protective brackets, not pending opens.</summary>
    public const string RiskStopTag = "risk-stop";

    private readonly PortfolioTargetCollection _targetsCollection = new();

    public override void Execute(QCAlgorithm algorithm, IPortfolioTarget[] targets)
    {
        _targetsCollection.AddRange(targets);
        if (_targetsCollection.Count == 0) return;

        foreach (var target in _targetsCollection.OrderByMarginImpact(algorithm))
        {
            var security = algorithm.Securities[target.Symbol];

            // Sum open-ticket quantities EXCLUDING any risk-stop bracket. The bracket
            // is a protective close, not pending entry; counting it would cancel the
            // held position in the delta calc and trigger re-entry pyramiding.
            decimal openExcludingStops = 0m;
            foreach (var t in algorithm.Transactions.GetOpenOrderTickets(target.Symbol))
            {
                if (string.Equals(t.Tag, RiskStopTag, System.StringComparison.Ordinal))
                    continue;
                openExcludingStops += t.Quantity;
            }

            var existing = security.Holdings.Quantity + openExcludingStops;
            var quantity = OrderSizing.AdjustByLotSize(security, target.Quantity - existing);
            if (quantity == 0m) continue;

            algorithm.MarketOrder(security, quantity, asynchronous: false, tag: target.Tag);
        }

        _targetsCollection.ClearFulfilled(algorithm);
    }

    public override void OnSecuritiesChanged(QCAlgorithm algorithm, SecurityChanges changes) { }
}
