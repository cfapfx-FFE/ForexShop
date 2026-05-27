using ForexShop.Regime;
using ForexShop.Regime.Math;
using QuantConnect;
using QuantConnect.Algorithm;
using QuantConnect.Algorithm.Framework.Alphas;
using QuantConnect.Data;
using QuantConnect.Data.Consolidators;
using QuantConnect.Data.Market;
using QuantConnect.Data.UniverseSelection;

// Disambiguate ForexShop.Regime.Session from QuantConnect.Data.Market.Session.
using Session = ForexShop.Regime.Session;

namespace ForexShop.Alphas;

/// <summary>
/// Strategy A — anchored-VWAP reversion. One AlphaModel instance handles every
/// trading pair in parallel; per-symbol state lives in <see cref="SymbolState"/>.
///
/// Pipeline role (per ARCHITECTURE.md):
///   • Reads RegimeSnapshot, emits Insight. Does NOT size positions.
///   • SourceModel = "VwapReversion" so the RMM can apply per-strategy caps.
///   • Tag carries entry/stop/RR/target-source for RMM inspection.
///
/// Setup logic:
///   1. VWAP anchored daily at VwapAnchorUtc (default 07:00 UTC / Frankfurt open).
///      σ-bands = population std of typical prices since the anchor.
///   2. Two-bar trigger:
///        bar N    → some part of the bar's range extends ≥ Nσ from VWAP → "arm"
///                   (long-arm if low ≤ VWAP-Nσ; short-arm if high ≥ VWAP+Nσ).
///        bar N+1  → "confirmation candle": close lies in the half of the bar's
///                   range pointing back toward VWAP, and body/range ≥ MinBodyRatio.
///                   If both hold → emit insight; otherwise disarm.
///   3. Stop = armed-extreme wick ± StopBufferAtrFraction × ATR(BarPeriod).
///   4. Target = whichever of {VWAP-touch, R-multiple} gives the better R:R at entry;
///      "targetSrc" in the Tag records which fired ("vwap" | "rr").
///   5. Outside trading window (Session == OutsideHours) → disarm, no emission.
///
/// VWAP weighting: driven by an injected <see cref="IBarVolumeProvider"/>.
/// Production default is the OANDA tick-count provider (same broker as execution).
/// Dukascopy total (bid+ask posted volume) is available as an A/B alternative.
/// When the provider has no data for a given pair, that pair degrades to
/// equal-weight (mean of typical prices) and logs once at universe-add time.
/// </summary>
public sealed class VwapReversionAlpha : AlphaModel
{
    private readonly IRegimeService _regime;
    private readonly IBarVolumeProvider _volume;
    private readonly VwapReversionConfig _cfg;
    private readonly IReadOnlySet<string> _allowedTickers;
    private readonly Dictionary<Symbol, SymbolState> _state = new();

    // Insights produced inside the consolidator handler are queued here and
    // drained on the next Update() — the idiomatic LEAN AlphaModel handoff.
    private readonly List<Insight> _pending = new();

    public VwapReversionAlpha(
        IRegimeService regime,
        IBarVolumeProvider volume,
        IReadOnlySet<string> allowedTickers,
        VwapReversionConfig? cfg = null)
    {
        _regime = regime ?? throw new ArgumentNullException(nameof(regime));
        _volume = volume ?? throw new ArgumentNullException(nameof(volume));
        _allowedTickers = allowedTickers ?? throw new ArgumentNullException(nameof(allowedTickers));
        _cfg = cfg ?? VwapReversionConfig.Default;
        Name = nameof(VwapReversionAlpha);
    }

    public override void OnSecuritiesChanged(QCAlgorithm algorithm, SecurityChanges changes)
    {
        foreach (var added in changes.AddedSecurities)
        {
            if (_state.ContainsKey(added.Symbol)) continue;

            // Defense-in-depth: only operate on the trading-pair allowlist. Data-only
            // subscriptions (e.g. USDSEK for DXY synthesis) reach OnSecuritiesChanged
            // but must never produce insights — RegimeService doesn't publish snapshots
            // for them, so any insight emitted would be vetoed downstream anyway.
            if (!_allowedTickers.Contains(added.Symbol.Value)) continue;

            // Per-symbol fallback: if the volume provider holds no data for this pair,
            // log once and degrade gracefully to equal-weight for this symbol only.
            var useWeighted = _volume.IsAvailable(added.Symbol);
            if (!useWeighted)
                algorithm.Log($"VwapReversion[{added.Symbol.Value}]: volume provider " +
                              $"'{_volume.Name}' has no data — falling back to equal-weight VWAP.");

            var consolidator = new QuoteBarConsolidator(_cfg.BarPeriod);
            var state = new SymbolState(added.Symbol, consolidator, _cfg.AtrPeriod,
                                        _cfg.BarPeriod, useWeighted);
            consolidator.DataConsolidated += (_, bar) => OnBar(algorithm, state, (QuoteBar)bar);
            algorithm.SubscriptionManager.AddConsolidator(added.Symbol, consolidator);

            _state[added.Symbol] = state;
        }

        foreach (var removed in changes.RemovedSecurities)
        {
            if (!_state.TryGetValue(removed.Symbol, out var state)) continue;
            algorithm.SubscriptionManager.RemoveConsolidator(removed.Symbol, state.Consolidator);
            _state.Remove(removed.Symbol);
        }
    }

    /// <summary>
    /// Drains any insights queued by the consolidator handler since the last slice.
    /// All trigger logic lives in OnBar (one bar per pair per BarPeriod); pulling
    /// RegimeSnapshot at slice granularity would just rediscover the same snapshot
    /// until the next M15 boundary.
    /// </summary>
    public override IEnumerable<Insight> Update(QCAlgorithm algorithm, Slice data)
    {
        if (_pending.Count == 0) return Enumerable.Empty<Insight>();
        var batch = _pending.ToArray();
        _pending.Clear();
        return batch;
    }

    // -------------------------------------------------------------------------
    // Per-bar pipeline.
    // -------------------------------------------------------------------------
    private void OnBar(QCAlgorithm algorithm, SymbolState state, QuoteBar bar)
    {
        var utc = bar.EndTime.ToUniversalTime();

        // 1. Daily anchor reset (07:00 UTC by default).
        if (state.NeedsAnchorReset(utc, _cfg.VwapAnchorUtc))
            state.ResetAnchor(utc, _cfg.VwapAnchorUtc);

        // 2. Update VWAP accumulators + ATR. Always — warmup must not pause when
        //    the regime says we cannot trade. Weight = volume-feed sum over the bar's
        //    interval; SymbolState applies equal-weight if it was constructed in that
        //    fallback mode (or if a single bar reports zero/negative weight).
        var barStartUtc = bar.Time.ToUniversalTime();
        var barEndUtc = bar.EndTime.ToUniversalTime();
        var weight = state.UseWeighted
            ? _volume.GetBarVolume(state.Symbol, barStartUtc, barEndUtc)
            : 1.0;
        state.UpdateVwapAndAtr(bar, weight);

        // 3. Pull regime snapshot (single TryGet per bar; passed downstream).
        var hasSnap = _regime.TryGet(state.Symbol, out var snap);

        // 4. Session gate: regime classifier is the source of truth for "outside hours".
        if (hasSnap && snap.Session == Session.OutsideHours)
        {
            state.DisarmAll();
            return;
        }

        // 5. Need a warm VWAP + ATR before we can arm or confirm anything.
        if (!state.IsReady)
            return;

        // 6. Two-bar trigger. Discard any stale arm first (data gap / restart /
        //    DST quirk made the diff != BarPeriod). If we were armed exactly one
        //    BarPeriod ago, this bar IS the confirmation candidate.
        if (state.IsStaleArm(utc))
            state.DisarmAll();

        if (state.IsArmedFromPreviousBar(utc))
        {
            if (state.TryConfirm(bar, _cfg.ConfirmationMinBodyToRangeRatio,
                                 out var direction, out var armedExtreme))
            {
                if (hasSnap && RegimeAllowsEntry(snap) && OfiAllowsEntry(snap, direction))
                    EmitTrade(state, bar, direction, armedExtreme, snap);

                state.DisarmAll();
                return;
            }
            // Confirmation failed — disarm and fall through so this bar can
            // independently arm a fresh setup if it extends in either direction.
            state.DisarmAll();
        }

        // 7. Fresh-arm check: did this bar's range extend ≥ Nσ beyond VWAP?
        state.MaybeArm(bar, utc, _cfg.EntrySigmaMultiple);
    }

    // -------------------------------------------------------------------------
    // Regime gate. Single point of veto. Order matches the brief.
    // -------------------------------------------------------------------------
    private bool RegimeAllowsEntry(RegimeSnapshot snap)
    {
        if (_cfg.SkipOnStaleRegime && snap.IsStale) return false;
        if (_cfg.RespectNewsBlackout && snap.NewsBlackout) return false;
        if (snap.AtrPercentile > _cfg.SkipIfAtrPercentileAbove) return false;
        // RegimeKind partition is the single source of truth for "is this a
        // mean-reverting regime". Replaces the prior raw-Hurst threshold; the
        // partition guarantees we cannot fire alongside TrendPullback on the
        // same bar (each pair maps to exactly one Kind per snapshot).
        if (snap.Kind != RegimeKind.MeanReverting) return false;
        if (snap.SpreadPercentile > _cfg.SkipIfSpreadPercentileAbove) return false;
        return true;
    }

    /// <summary>
    /// OFI hard gate: drops the trade if posted-liquidity imbalance strongly opposes
    /// the reversion direction. Direction-aware, so kept separate from the
    /// direction-agnostic <see cref="RegimeAllowsEntry"/>. Sign = 0 (balanced/stale)
    /// means no info → allow.
    /// </summary>
    private bool OfiAllowsEntry(RegimeSnapshot snap, InsightDirection direction)
    {
        if (snap.OrderFlowImbalanceSign == 0) return true;
        var alignment = OfiAlignment(snap.OrderFlowImbalanceSign, direction);
        if (alignment >= 0) return true;  // confirming or neutral
        return snap.OrderFlowImbalancePercentile <= _cfg.OfiHardSkipPercentileAbove;
    }

    /// <summary>
    /// +1 confirming, -1 conflicting, 0 no info. Long reversion (extension below
    /// VWAP, expect up-move) is confirmed by bid-heavy posted liquidity (sign = -1);
    /// short reversion is confirmed by ask-heavy (sign = +1).
    /// </summary>
    private static int OfiAlignment(int ofiSign, InsightDirection direction)
    {
        if (ofiSign == 0) return 0;
        var desired = direction == InsightDirection.Up ? -1 : +1;
        return ofiSign == desired ? +1 : -1;
    }

    /// <summary>
    /// OFI-modulated confidence in [floor, 1]. Confirming alignment adds boost·pct;
    /// conflicting subtracts penalty·pct. Sign = 0 yields the base unchanged.
    /// </summary>
    private decimal OfiConfidence(RegimeSnapshot snap, InsightDirection direction)
    {
        var alignment = OfiAlignment(snap.OrderFlowImbalanceSign, direction);
        var pct = snap.OrderFlowImbalancePercentile;
        decimal c = _cfg.OfiBaseConfidence;
        if (alignment > 0) c += _cfg.OfiConfidenceBoost * pct;
        else if (alignment < 0) c -= _cfg.OfiConfidencePenalty * pct;
        if (c < _cfg.OfiConfidenceFloor) c = _cfg.OfiConfidenceFloor;
        if (c > 1m) c = 1m;
        return c;
    }

    // -------------------------------------------------------------------------
    // Build trade plan and emit. Entry = confirmation bar close. Stop = armed
    // extreme ± buffer*ATR. Target = max-RR of {VWAP-touch, R-multiple}.
    // -------------------------------------------------------------------------
    private void EmitTrade(
        SymbolState state,
        QuoteBar bar,
        InsightDirection direction,
        decimal armedExtreme,
        RegimeSnapshot snap)
    {
        var entry = bar.Close;
        var atr = (decimal)state.CurrentAtr;
        var vwap = (decimal)state.CurrentVwap;
        var buffer  = _cfg.StopBufferAtrFraction * atr;
        var minDist = _cfg.MinStopDistanceAtr    * atr;

        // Stop sits at the FARTHER of (a) the armed-extreme + structural buffer
        // and (b) entry ± minimum-distance floor — so a tiny trigger candle can't
        // produce a stop that lives inside one ATR of normal noise. See config
        // comment for the analysis that motivated the floor.
        decimal stop;
        var vwapTarget = vwap;
        if (direction == InsightDirection.Up)
        {
            var structural = armedExtreme - buffer;
            var floor      = entry        - minDist;
            stop = System.Math.Min(structural, floor); // long: lower stop = farther
        }
        else
        {
            var structural = armedExtreme + buffer;
            var floor      = entry        + minDist;
            stop = System.Math.Max(structural, floor); // short: higher stop = farther
        }

        var risk = System.Math.Abs(entry - stop);
        if (risk <= 0m)
            return;  // degenerate — no stop distance; do not emit.

        // R:R for VWAP-touch vs the configured R-multiple. Whichever is larger wins.
        decimal vwapRR;
        if (direction == InsightDirection.Up)
            vwapRR = (vwapTarget - entry) / risk;
        else
            vwapRR = (entry - vwapTarget) / risk;

        // If VWAP is already past entry (rare — confirmation pushed through the mean),
        // vwapRR may be ≤ 0; in that case R-multiple wins by default.
        decimal rr;
        string targetSrc;
        decimal targetPrice;
        if (vwapRR >= _cfg.RewardMultipleR)
        {
            rr = vwapRR;
            targetSrc = "vwap";
            targetPrice = vwapTarget;
        }
        else
        {
            rr = _cfg.RewardMultipleR;
            targetSrc = "rr";
            targetPrice = direction == InsightDirection.Up
                ? entry + rr * risk
                : entry - rr * risk;
        }

        // Period expires at session close (21:00 UTC) per the brief's "exit on
        // session close" rule. Floor at one BarPeriod for late entries so we never
        // emit a zero/negative period; cap at MaxInsightPeriod for safety.
        var utc = bar.EndTime.ToUniversalTime();
        var sessionClose = utc.Date.Add(_cfg.TradingWindowEndUtc);
        if (sessionClose <= utc) sessionClose = sessionClose.AddDays(1);  // bar straddles 21:00
        var period = sessionClose - utc;
        if (period < _cfg.BarPeriod) period = _cfg.BarPeriod;
        if (period > _cfg.MaxInsightPeriod) period = _cfg.MaxInsightPeriod;

        var confidence = OfiConfidence(snap, direction);
        var tag = BuildTag(entry, stop, targetPrice, rr, targetSrc, confidence,
                           snap.OrderFlowImbalanceSign, snap.OrderFlowImbalancePercentile,
                           snap.Kind, _cfg.BreakevenTriggerMfeR);

        var insight = Insight.Price(
            symbol: state.Symbol,
            period: period,
            direction: direction,
            magnitude: null,
            confidence: (double)confidence,
            sourceModel: VwapReversionConfig.SourceModelName,
            weight: null,
            tag: tag);

        _pending.Add(insight);
    }

    private static string BuildTag(
        decimal entry, decimal stop, decimal target, decimal rr, string targetSrc,
        decimal confidence, int ofiSign, decimal ofiPct, ForexShop.Regime.RegimeKind kind,
        decimal beMfeR)
    {
        // Hand-rolled JSON to avoid Newtonsoft on the alpha hot path. Strategy-specific
        // extensions registered in ARCHITECTURE.md: target, targetSrc, ofiSign, ofiPct,
        // beMfeR. riskBps stays 0 because PCM owns sizing. `kind` pins the regime at
        // gate-time so post-hoc analysis isn't fooled by classification drift between
        // insight emit and PCM sizing. `beMfeR` carries the breakeven-shift trigger
        // (peak MFE in R) that Main.cs applies post-fill via SyncBracketStop. 0 = off.
        return $"{{\"entry\":{F(entry)},\"stop\":{F(stop)},\"target\":{F(target)}," +
               $"\"rr\":{F(rr)},\"targetSrc\":\"{targetSrc}\"," +
               $"\"confidence\":{F(confidence)},\"ofiSign\":{ofiSign},\"ofiPct\":{F(ofiPct)}," +
               $"\"riskBps\":0,\"regimeOk\":true,\"kind\":\"{kind}\",\"beMfeR\":{F(beMfeR)}}}";
    }

    private static string F(decimal d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // -------------------------------------------------------------------------
    // Per-symbol working state. VWAP accumulators + ATR ring + arm flags.
    // -------------------------------------------------------------------------
    private sealed class SymbolState
    {
        public Symbol Symbol { get; }
        public QuoteBarConsolidator Consolidator { get; }

        // Anchor: timestamp of the most recent VWAP reset (today's 07:00 UTC).
        public DateTime AnchorUtc { get; private set; } = DateTime.MinValue;

        // VWAP accumulators since the anchor. Weighted by bar volume when
        // UseWeighted is true (true VWAP); falls back to equal-weight when the
        // provider reports no data for this symbol. _n counts CONTRIBUTING bars
        // only (weight > 0); zero-weight bars don't taint the σ estimate.
        public bool UseWeighted { get; }
        private int _n;
        private double _sumW;
        private double _sumWTp;
        private double _sumWTpSq;
        public double CurrentVwap { get; private set; } = double.NaN;
        public double CurrentSigma { get; private set; } = double.NaN;

        // Local ATR for stop buffer — simple-mean TR over AtrPeriod bars.
        private readonly CircularBuffer _trBuf;
        private double? _prevClose;
        public double CurrentAtr { get; private set; } = double.NaN;

        // Arm state. Stamped with EndTime of the arming bar so the next bar can verify
        // it is exactly one BarPeriod later.
        private readonly TimeSpan _barPeriod;
        public bool IsArmedLong { get; private set; }
        public bool IsArmedShort { get; private set; }
        public decimal ArmedExtreme { get; private set; }
        public DateTime ArmedAtUtc { get; private set; } = DateTime.MinValue;

        public bool IsReady =>
            _n >= 2 && !double.IsNaN(CurrentSigma) && CurrentSigma > 0d &&
            !double.IsNaN(CurrentAtr);

        public SymbolState(Symbol symbol, QuoteBarConsolidator consolidator,
                           int atrPeriod, TimeSpan barPeriod, bool useWeighted)
        {
            Symbol = symbol;
            Consolidator = consolidator;
            _trBuf = new CircularBuffer(atrPeriod);
            _barPeriod = barPeriod;
            UseWeighted = useWeighted;
        }

        public bool NeedsAnchorReset(DateTime utc, TimeSpan anchorTod)
        {
            var anchorToday = utc.Date.Add(anchorTod);
            return utc >= anchorToday && AnchorUtc < anchorToday;
        }

        public void ResetAnchor(DateTime utc, TimeSpan anchorTod)
        {
            var anchorToday = utc.Date.Add(anchorTod);

            // Mid-day startup guard: on the very first reset, if we are MORE than one
            // BarPeriod past today's anchor (e.g. live deploy at 12:00 UTC), the partial
            // day is not a valid 07:00-anchored window. Skip it by setting AnchorUtc to
            // tomorrow's anchor; the VWAP-accumulation guard in UpdateVwapAndAtr
            // (bar.EndTime <= AnchorUtc) then suppresses contributions until then.
            // Tolerance = one BarPeriod so a backtest whose first bar is the natural
            // 07:15 still counts as a normal startup (utc - anchor == BarPeriod).
            if (AnchorUtc == DateTime.MinValue && utc - anchorToday > _barPeriod)
                anchorToday = anchorToday.AddDays(1);

            AnchorUtc = anchorToday;
            _n = 0;
            _sumW = 0d;
            _sumWTp = 0d;
            _sumWTpSq = 0d;
            CurrentVwap = double.NaN;
            CurrentSigma = double.NaN;
            DisarmAll();
            // ATR ring + prevClose are NOT reset on anchor flip — ATR is a rolling
            // volatility measure that should persist across days; only VWAP resets.
        }

        public void UpdateVwapAndAtr(QuoteBar bar, double weight)
        {
            // Typical price = (H + L + C) / 3.
            var high = (double)bar.High;
            var low = (double)bar.Low;
            var close = (double)bar.Close;
            var tp = (high + low + close) / 3d;

            // ATR runs first and unconditionally — TR persistence is independent of
            // whether this bar contributes to VWAP.
            double tr = high - low;
            if (_prevClose is double pc)
            {
                var trHigh = System.Math.Abs(high - pc);
                var trLow = System.Math.Abs(low - pc);
                if (trHigh > tr) tr = trHigh;
                if (trLow > tr) tr = trLow;
            }
            _prevClose = close;
            _trBuf.Push(tr);
            if (_trBuf.IsFull)
                CurrentAtr = Stats.Mean(_trBuf.ToArrayOldestFirst());

            // VWAP starts only once we've passed the first real anchor. Two cases:
            //   • AnchorUtc == MinValue: pre-startup; no reset has fired yet because
            //     we are before today's anchor (e.g. backtest starts at 00:00, anchor
            //     at 07:00). Subsequent bars below the anchor get skipped here.
            //   • bar.EndTime <= AnchorUtc: pre-anchor bar of a future-anchor window
            //     (mid-day startup case in ResetAnchor) or the 06:45-07:00 bar that
            //     closes AT the anchor moment.
            if (AnchorUtc == DateTime.MinValue) return;
            if (bar.EndTime.ToUniversalTime() <= AnchorUtc) return;

            // Skip zero/negative-weight bars (data gap or genuinely dead minute).
            // Equal-weight mode passes weight=1.0 from the caller, so this only ever
            // skips bars when UseWeighted is true and the feed had no ticks.
            if (weight <= 0d) return;

            _n++;
            _sumW += weight;
            _sumWTp += weight * tp;
            _sumWTpSq += weight * tp * tp;

            CurrentVwap = _sumWTp / _sumW;
            // Weighted population variance: E_w[X²] - E_w[X]². Clamp ≥ 0 for fp drift.
            var variance = (_sumWTpSq / _sumW) - (CurrentVwap * CurrentVwap);
            if (variance < 0d) variance = 0d;
            CurrentSigma = System.Math.Sqrt(variance);
        }

        public void MaybeArm(QuoteBar bar, DateTime utc, decimal sigmaMultiple)
        {
            var vwap = (decimal)CurrentVwap;
            var sigma = (decimal)CurrentSigma;
            var threshold = sigmaMultiple * sigma;

            // Long setup: bar's low pierced VWAP - Nσ. Arm with the wick low.
            if (bar.Low <= vwap - threshold)
            {
                IsArmedLong = true;
                IsArmedShort = false;
                ArmedExtreme = bar.Low;
                ArmedAtUtc = utc;
                return;
            }
            // Short setup: bar's high pierced VWAP + Nσ. Arm with the wick high.
            if (bar.High >= vwap + threshold)
            {
                IsArmedShort = true;
                IsArmedLong = false;
                ArmedExtreme = bar.High;
                ArmedAtUtc = utc;
            }
        }

        /// <summary>
        /// True iff we are armed AND the current bar is exactly one BarPeriod after
        /// the arm bar (strict "immediately following candle" semantics).
        /// </summary>
        public bool IsArmedFromPreviousBar(DateTime currentUtc)
        {
            if (!IsArmedLong && !IsArmedShort) return false;
            return currentUtc - ArmedAtUtc == _barPeriod;
        }

        /// <summary>
        /// True iff we hold an armed state whose age exceeds one BarPeriod — happens
        /// when a feed gap, restart, or DST flip skipped the expected confirmation bar.
        /// Caller should DisarmAll before evaluating fresh triggers.
        /// </summary>
        public bool IsStaleArm(DateTime currentUtc)
        {
            if (!IsArmedLong && !IsArmedShort) return false;
            return currentUtc - ArmedAtUtc > _barPeriod;
        }

        /// <summary>
        /// Confirmation = close in the half of the bar's range pointing back toward
        /// VWAP, AND body/range ≥ minBodyRatio. Out: direction (Up for long-armed,
        /// Down for short-armed) and the armed extreme price for the caller's stop calc.
        /// </summary>
        public bool TryConfirm(
            QuoteBar bar,
            decimal minBodyRatio,
            out InsightDirection direction,
            out decimal armedExtreme)
        {
            direction = InsightDirection.Flat;
            armedExtreme = 0m;

            var range = bar.High - bar.Low;
            if (range <= 0m) return false;

            var bodyRatio = System.Math.Abs(bar.Close - bar.Open) / range;
            if (bodyRatio < minBodyRatio) return false;

            var midpoint = (bar.High + bar.Low) / 2m;

            if (IsArmedLong)
            {
                // Confirm if close sits in upper half (pointing back UP toward VWAP).
                if (bar.Close <= midpoint) return false;
                direction = InsightDirection.Up;
                armedExtreme = ArmedExtreme;
                return true;
            }
            if (IsArmedShort)
            {
                // Confirm if close sits in lower half (pointing back DOWN toward VWAP).
                if (bar.Close >= midpoint) return false;
                direction = InsightDirection.Down;
                armedExtreme = ArmedExtreme;
                return true;
            }
            return false;
        }

        public void DisarmAll()
        {
            IsArmedLong = false;
            IsArmedShort = false;
            ArmedExtreme = 0m;
            ArmedAtUtc = DateTime.MinValue;
        }
    }

    // -------------------------------------------------------------------------
    // Self-checks. Exercise the VWAP/σ/ATR math and the two-bar trigger via the
    // private SymbolState. Throws on first failure; called from the test runner.
    // No QCAlgorithm dependency — pure functional verification.
    // -------------------------------------------------------------------------
    public static void SelfCheck()
    {
        SelfCheck_EqualWeightVwapEqualsMeanOfTypicals();
        SelfCheck_WeightedVwapBiasesTowardHighWeightBars();
        SelfCheck_SigmaZeroWhenBarsConstant();
        SelfCheck_MidDayStartupSkipsPartialDay();
        SelfCheck_ArmAndConfirmFireOnTwoBarSetup();
    }

    private static QuoteBar MakeBar(DateTime endUtc, decimal o, decimal h, decimal l, decimal c)
    {
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var bid = new Bar(o, h, l, c);
        var ask = new Bar(o, h, l, c);
        var period = TimeSpan.FromMinutes(15);
        return new QuoteBar(endUtc - period, sym, bid, 0, ask, 0, period);
    }

    private static void SelfCheck_EqualWeightVwapEqualsMeanOfTypicals()
    {
        // Equal-weight mode: VWAP = mean of typical prices = (∑(H+L+C)/3) / N.
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var state = new SymbolState(sym, null!, atrPeriod: 5,
                                    barPeriod: TimeSpan.FromMinutes(15), useWeighted: false);
        var anchor = new TimeSpan(7, 0, 0);
        var start = new DateTime(2025, 1, 6, 7, 15, 0, DateTimeKind.Utc);

        decimal[] closes = { 1.10m, 1.11m, 1.12m, 1.13m, 1.14m };
        decimal sumTp = 0m;
        for (int i = 0; i < closes.Length; i++)
        {
            var t = start.AddMinutes(15 * i);
            if (state.NeedsAnchorReset(t, anchor)) state.ResetAnchor(t, anchor);
            var c = closes[i];
            var bar = MakeBar(t, o: c, h: c + 0.001m, l: c - 0.001m, c: c);
            sumTp += (bar.High + bar.Low + bar.Close) / 3m;
            state.UpdateVwapAndAtr(bar, weight: 1.0);
        }
        var expected = (double)(sumTp / closes.Length);
        if (System.Math.Abs(state.CurrentVwap - expected) > 1e-9)
            throw new Exception($"Equal-weight VWAP expected {expected}, got {state.CurrentVwap}");
    }

    private static void SelfCheck_WeightedVwapBiasesTowardHighWeightBars()
    {
        // Two bars, one with much higher weight. VWAP must sit closer to that bar's TP.
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var state = new SymbolState(sym, null!, atrPeriod: 5,
                                    barPeriod: TimeSpan.FromMinutes(15), useWeighted: true);
        var anchor = new TimeSpan(7, 0, 0);
        var t0 = new DateTime(2025, 1, 6, 7, 15, 0, DateTimeKind.Utc);
        var t1 = t0.AddMinutes(15);

        if (state.NeedsAnchorReset(t0, anchor)) state.ResetAnchor(t0, anchor);
        // Bar A: TP=1.10, light weight.
        state.UpdateVwapAndAtr(MakeBar(t0, 1.10m, 1.10m, 1.10m, 1.10m), weight: 1.0);
        // Bar B: TP=1.20, heavy weight.
        state.UpdateVwapAndAtr(MakeBar(t1, 1.20m, 1.20m, 1.20m, 1.20m), weight: 99.0);

        // Weighted: (1.10*1 + 1.20*99) / 100 = 1.199
        var expected = (1.10 * 1.0 + 1.20 * 99.0) / 100.0;
        if (System.Math.Abs(state.CurrentVwap - expected) > 1e-9)
            throw new Exception($"Weighted VWAP expected {expected}, got {state.CurrentVwap}");

        // Equal-weight reference: 1.15. Weighted should be > 1.15 (biased toward 1.20).
        if (state.CurrentVwap <= 1.15)
            throw new Exception($"Weighted VWAP should bias toward high-weight bar; got {state.CurrentVwap}");
    }

    private static void SelfCheck_SigmaZeroWhenBarsConstant()
    {
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var state = new SymbolState(sym, null!, atrPeriod: 5,
                                    barPeriod: TimeSpan.FromMinutes(15), useWeighted: false);
        var anchor = new TimeSpan(7, 0, 0);
        var start = new DateTime(2025, 1, 6, 7, 15, 0, DateTimeKind.Utc);
        for (int i = 0; i < 6; i++)
        {
            var t = start.AddMinutes(15 * i);
            if (state.NeedsAnchorReset(t, anchor)) state.ResetAnchor(t, anchor);
            state.UpdateVwapAndAtr(MakeBar(t, 1.10m, 1.10m, 1.10m, 1.10m), weight: 1.0);
        }
        // Tolerance well below any realistic σ; absorbs accumulated fp drift in
        // E[X²] − E[X]² for sub-cent typical-price scales.
        if (state.CurrentSigma > 1e-6)
            throw new Exception($"σ should be ~0 for constant bars; got {state.CurrentSigma}");
    }

    private static void SelfCheck_MidDayStartupSkipsPartialDay()
    {
        // First bar after 07:00 anchor: VWAP must NOT accumulate this partial day —
        // AnchorUtc should jump to tomorrow's 07:00 instead.
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var state = new SymbolState(sym, null!, atrPeriod: 5,
                                    barPeriod: TimeSpan.FromMinutes(15), useWeighted: false);
        var anchor = new TimeSpan(7, 0, 0);
        var midday = new DateTime(2025, 1, 6, 12, 15, 0, DateTimeKind.Utc);

        if (state.NeedsAnchorReset(midday, anchor)) state.ResetAnchor(midday, anchor);
        state.UpdateVwapAndAtr(MakeBar(midday, 1.10m, 1.11m, 1.09m, 1.10m), weight: 1.0);

        if (!double.IsNaN(state.CurrentVwap))
            throw new Exception($"Mid-day startup must not accumulate VWAP; got {state.CurrentVwap}");
        var expectedAnchor = new DateTime(2025, 1, 7, 7, 0, 0, DateTimeKind.Utc);
        if (state.AnchorUtc != expectedAnchor)
            throw new Exception($"Anchor should jump to tomorrow's 07:00 ({expectedAnchor}); got {state.AnchorUtc}");

        // Tomorrow's 07:15 bar: should be the first contributing bar.
        var t = new DateTime(2025, 1, 7, 7, 15, 0, DateTimeKind.Utc);
        if (state.NeedsAnchorReset(t, anchor)) state.ResetAnchor(t, anchor);
        state.UpdateVwapAndAtr(MakeBar(t, 1.20m, 1.20m, 1.20m, 1.20m), weight: 1.0);
        if (System.Math.Abs(state.CurrentVwap - 1.20) > 1e-9)
            throw new Exception($"After mid-day skip, first post-anchor VWAP expected 1.20, got {state.CurrentVwap}");
    }

    private static void SelfCheck_ArmAndConfirmFireOnTwoBarSetup()
    {
        // Build a setup: warm σ on flat bars, then push price below VWAP - 2σ on bar N,
        // then close back above midpoint on bar N+1 → TryConfirm should fire Up.
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var state = new SymbolState(sym, null!, atrPeriod: 3,
                                    barPeriod: TimeSpan.FromMinutes(15), useWeighted: false);
        var anchor = new TimeSpan(7, 0, 0);
        var t = new DateTime(2025, 1, 6, 7, 15, 0, DateTimeKind.Utc);

        // Warm with varying typical prices so σ > 0, plus enough TR for ATR.
        decimal[] warmCloses = { 1.10m, 1.105m, 1.10m, 1.105m, 1.10m };
        foreach (var c in warmCloses)
        {
            if (state.NeedsAnchorReset(t, anchor)) state.ResetAnchor(t, anchor);
            state.UpdateVwapAndAtr(MakeBar(t, c, c + 0.001m, c - 0.001m, c), weight: 1.0);
            t = t.AddMinutes(15);
        }
        if (!state.IsReady) throw new Exception("State not ready after warmup");

        // Arming bar: low pierces well below VWAP. σ is small (~0.0025); push 50σ to be safe.
        var vwap = (decimal)state.CurrentVwap;
        var sigma = (decimal)state.CurrentSigma;
        var armLow = vwap - 50m * sigma;
        var armBar = MakeBar(t, o: vwap, h: vwap, l: armLow, c: vwap - 10m * sigma);
        state.MaybeArm(armBar, t, sigmaMultiple: 2m);
        if (!state.IsArmedLong) throw new Exception("Long arm should have fired on extension below VWAP");

        // Confirmation bar (next BarPeriod): close in upper half, body/range ≥ 0.4.
        var t2 = t.AddMinutes(15);
        var confirmBar = MakeBar(t2, o: vwap - 0.001m, h: vwap + 0.001m, l: vwap - 0.001m, c: vwap + 0.0008m);
        if (!state.IsArmedFromPreviousBar(t2))
            throw new Exception("IsArmedFromPreviousBar should be true exactly one BarPeriod later");
        if (!state.TryConfirm(confirmBar, minBodyRatio: 0.4m,
                              out var dir, out var armedExtreme))
            throw new Exception("Confirm should fire — close in upper half, body/range OK");
        if (dir != InsightDirection.Up)
            throw new Exception($"Confirm direction expected Up, got {dir}");
        if (armedExtreme != armLow)
            throw new Exception($"Confirm should pass through ArmedExtreme={armLow}, got {armedExtreme}");
    }
}
