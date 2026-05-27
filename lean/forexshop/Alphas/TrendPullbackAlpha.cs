using ForexShop.Regime;
using ForexShop.Regime.Math;
using QuantConnect;
using QuantConnect.Algorithm;
using QuantConnect.Algorithm.Framework.Alphas;
using QuantConnect.Data;
using QuantConnect.Data.Consolidators;
using QuantConnect.Data.Market;
using QuantConnect.Data.UniverseSelection;
using QuantConnect.Indicators;

// Disambiguate ForexShop.Regime.Session from QuantConnect.Data.Market.Session.
using Session = ForexShop.Regime.Session;

namespace ForexShop.Alphas;

/// <summary>
/// Strategy B — multi-timeframe trend pullback. One AlphaModel instance handles every
/// trading pair in parallel; per-symbol state lives in <see cref="SymbolState"/>.
///
/// Pipeline role (per ARCHITECTURE.md):
///   • Reads RegimeSnapshot, emits Insight. Does NOT size positions.
///   • SourceModel = "TrendPullback" so the RMM can apply per-strategy caps.
///   • Tag carries entry/stop/RR/target-source/trailBe1R for RMM + executor.
///
/// Setup logic:
///   1. HTF trend filter: H1 + H4 20 EMAs slope the SAME direction (3-bar lookback),
///      AND H1 close on the correct side of its 20 EMA.
///   2. HTF strength: H1 Wilder ADX(14) ≥ HtfAdxMin (default 25).
///   3. M15 trigger: bar pulls back into the M15 20 EMA (within
///      PullbackTouchAtrFraction × ATR), then prints a rejection candle in the
///      trend direction (wick/body ratio + close-location both pass).
///   4. Stop: rejection candle's extreme ± StopBufferAtrFraction × ATR.
///   5. Target: max R:R of {RewardMultipleR, prior M15 swing extreme}.
///   6. Trailing breakeven after 1R (default ON, communicated via Insight tag).
///
/// MULTI-TIMEFRAME PLUMBING (the LEAN idiom — read carefully, this is where bugs hide):
///   • Algorithm subscribes the pair via AddForex(.., Resolution.Minute). Base feed = M1.
///   • Alpha registers THREE QuoteBarConsolidators per symbol in OnSecuritiesChanged:
///       M15 (entry), H1 (HTF fast), H4 (HTF slow).
///   • Each consolidator's DataConsolidated event drives ITS OWN indicators (EMA, ADX)
///     via indicator.Update(IndicatorDataPoint) — we DO NOT call
///     algorithm.RegisterIndicator, because that's a QCAlgorithm convenience that
///     ends up doing the same Update wiring; doing it manually here keeps the alpha
///     self-contained and avoids hidden subscription side-effects.
///   • Entry decisions fire ONLY on the M15 handler (smallest timeframe). The H1 and
///     H4 handlers just keep their indicators warm and update SymbolState's snapshot
///     of "latest HTF values". This avoids the classic LEAN MTF bug of evaluating a
///     trigger on a stale HTF read (the H1 bar hasn't closed yet when the in-progress
///     M15 fires).
///   • All HTF reads from inside OnM15Bar use the LAST CLOSED H1/H4 bar's EMA value —
///     never an in-progress one. Look-ahead bias is impossible because the consolidator
///     only emits at bar close.
///   • DisarmAll-on-OutsideHours mirrors VwapReversion: regime is the source of truth.
/// </summary>
public sealed class TrendPullbackAlpha : AlphaModel
{
    private readonly IRegimeService _regime;
    private readonly TrendPullbackConfig _cfg;
    private readonly IReadOnlySet<string> _allowedTickers;
    private readonly Dictionary<Symbol, SymbolState> _state = new();
    private readonly List<Insight> _pending = new();

    public TrendPullbackAlpha(
        IRegimeService regime,
        IReadOnlySet<string> allowedTickers,
        TrendPullbackConfig? cfg = null)
    {
        _regime = regime ?? throw new ArgumentNullException(nameof(regime));
        _allowedTickers = allowedTickers ?? throw new ArgumentNullException(nameof(allowedTickers));
        _cfg = cfg ?? TrendPullbackConfig.Default;
        Name = nameof(TrendPullbackAlpha);
    }

    public override void OnSecuritiesChanged(QCAlgorithm algorithm, SecurityChanges changes)
    {
        foreach (var added in changes.AddedSecurities)
        {
            if (_state.ContainsKey(added.Symbol)) continue;

            // Defense-in-depth: only operate on the trading-pair allowlist. Data-only
            // subscriptions (e.g. USDSEK for DXY synthesis) reach OnSecuritiesChanged
            // but must never produce insights.
            if (!_allowedTickers.Contains(added.Symbol.Value)) continue;

            var state = new SymbolState(added.Symbol, _cfg);

            // Wire three consolidators against the base M1 feed. Each handler owns its
            // own timeframe's indicator updates AND, in the M15 case, the trigger logic.
            state.M15Consolidator.DataConsolidated +=
                (_, bar) => OnM15Bar(algorithm, state, (QuoteBar)bar);
            state.H1Consolidator.DataConsolidated +=
                (_, bar) => OnH1Bar(state, (QuoteBar)bar);
            state.H4Consolidator.DataConsolidated +=
                (_, bar) => OnH4Bar(state, (QuoteBar)bar);

            algorithm.SubscriptionManager.AddConsolidator(added.Symbol, state.M15Consolidator);
            algorithm.SubscriptionManager.AddConsolidator(added.Symbol, state.H1Consolidator);
            algorithm.SubscriptionManager.AddConsolidator(added.Symbol, state.H4Consolidator);

            _state[added.Symbol] = state;
        }

        foreach (var removed in changes.RemovedSecurities)
        {
            if (!_state.TryGetValue(removed.Symbol, out var state)) continue;
            algorithm.SubscriptionManager.RemoveConsolidator(removed.Symbol, state.M15Consolidator);
            algorithm.SubscriptionManager.RemoveConsolidator(removed.Symbol, state.H1Consolidator);
            algorithm.SubscriptionManager.RemoveConsolidator(removed.Symbol, state.H4Consolidator);
            _state.Remove(removed.Symbol);
        }
    }

    /// <summary>
    /// Drain insights queued by the M15 handler. Same pattern as VwapReversionAlpha:
    /// triggers fire on bar close in the consolidator callback; Update just hands the
    /// batch to LEAN at the next slice boundary.
    /// </summary>
    public override IEnumerable<Insight> Update(QCAlgorithm algorithm, Slice data)
    {
        if (_pending.Count == 0) return Enumerable.Empty<Insight>();
        var batch = _pending.ToArray();
        _pending.Clear();
        return batch;
    }

    // -------------------------------------------------------------------------
    // HTF handlers. Indicator-update only; never trigger trades from here.
    // -------------------------------------------------------------------------
    private static void OnH1Bar(SymbolState state, QuoteBar bar)
    {
        var dp = new IndicatorDataPoint(bar.EndTime, bar.Close);
        state.H1Ema.Update(dp);
        state.H1Adx.Update(bar);
        state.PushH1EmaHistory(state.H1Ema.IsReady ? (decimal)state.H1Ema.Current.Value : decimal.MinValue);
        state.LastH1Close = bar.Close;
    }

    private static void OnH4Bar(SymbolState state, QuoteBar bar)
    {
        var dp = new IndicatorDataPoint(bar.EndTime, bar.Close);
        state.H4Ema.Update(dp);
        state.PushH4EmaHistory(state.H4Ema.IsReady ? (decimal)state.H4Ema.Current.Value : decimal.MinValue);
    }

    // -------------------------------------------------------------------------
    // M15 handler — the trigger lives here.
    // -------------------------------------------------------------------------
    private void OnM15Bar(QCAlgorithm algorithm, SymbolState state, QuoteBar bar)
    {
        // 1. Update EMA + ATR for the M15 timeframe. Swing buffer is intentionally
        //    NOT pushed yet: the trigger needs PRIOR swings, and current-bar
        //    extremes would otherwise be visible to a target picker that should only
        //    "see" history. PushSwing runs at the bottom of this method.
        state.UpdateM15Indicators(bar);

        try
        {
            // 2. Regime snapshot — single TryGet per bar.
            var hasSnap = _regime.TryGet(state.Symbol, out var snap);

            // 3. Session gate (regime is source of truth).
            if (hasSnap && snap.Session == Session.OutsideHours)
                return;

            // 4. Indicators warm? (Swing buffer warm-up gated separately below since
            //    swings won't be pushed yet for this bar.)
            if (!state.IsCoreReady)
                return;

            // 5. Regime gate (stale / news / atr-bucket / hurst).
            if (hasSnap && !RegimeAllowsEntry(snap))
                return;

            // 6. HTF trend filter — direction + strength.
            if (!TryGetHtfTrend(state, out var htfDirection))
                return;

            // 7. M15 pullback + rejection candle.
            if (!TryDetectPullbackRejection(_cfg, state, bar, htfDirection, out var rejectionExtreme))
                return;

            // 8. Swing buffer must be warm before we can pick a swing target.
            if (!state.HasPriorSwings)
                return;

            // 9. Build trade plan and emit. Pass the gate-time snapshot so the tag
            //    pins the regime Kind we actually decided on (drift-free).
            EmitTrade(state, bar, htfDirection, rejectionExtreme, snap);
        }
        finally
        {
            // Always push the current bar into the swing buffer last, regardless of
            // whether we emitted, so the buffer's evolution is independent of the
            // trigger path (deterministic warmup, stable across runs).
            state.PushSwing(bar);
        }
    }

    // -------------------------------------------------------------------------
    // Regime gate. Direction-agnostic. Mirrors VwapReversion's ordering.
    // -------------------------------------------------------------------------
    private bool RegimeAllowsEntry(RegimeSnapshot snap)
    {
        if (_cfg.SkipOnStaleRegime && snap.IsStale) return false;
        if (_cfg.RespectNewsBlackout && snap.NewsBlackout) return false;
        if (_cfg.SkipIfAtrBucketLow && snap.AtrBucket == AtrBucket.Low) return false;
        // RegimeKind partition is the single source of truth — replaces the prior
        // raw-Hurst threshold. Guarantees mutual exclusion with VwapReversion.
        if (snap.Kind != RegimeKind.Trending) return false;
        return true;
    }

    // -------------------------------------------------------------------------
    // HTF trend resolver. Returns the agreed direction (Up/Down) or false if
    // the H1+H4 slopes conflict, H1 close is on the wrong side, or ADX too low.
    // -------------------------------------------------------------------------
    private bool TryGetHtfTrend(SymbolState state, out InsightDirection direction)
    {
        direction = InsightDirection.Flat;

        // ADX strength gate first (cheapest reject).
        if (!state.H1Adx.IsReady) return false;
        if ((decimal)state.H1Adx.Current.Value < _cfg.HtfAdxMin) return false;

        // Slope = sign(EMA_now - EMA_{lookback ago}). Need full HTF history.
        if (!state.HasH1EmaSlope() || !state.HasH4EmaSlope()) return false;

        var h1Slope = state.GetH1EmaSlope();
        var h4Slope = state.GetH4EmaSlope();
        if (h1Slope == 0 || h4Slope == 0 || h1Slope != h4Slope) return false;

        // H1 close on the correct side of its 20 EMA.
        var h1Ema = (decimal)state.H1Ema.Current.Value;
        if (h1Slope > 0 && state.LastH1Close <= h1Ema) return false;
        if (h1Slope < 0 && state.LastH1Close >= h1Ema) return false;

        direction = h1Slope > 0 ? InsightDirection.Up : InsightDirection.Down;
        return true;
    }

    // -------------------------------------------------------------------------
    // M15 pullback + rejection-candle detector. Static so the self-check can
    // exercise it without an alpha instance / regime stub.
    //
    // Returns true and sets `rejectionExtreme` (bar.Low for long, bar.High for short)
    // when ALL of these hold:
    //   • Pullback touch: long  → bar.Low  ≤ M15_EMA + PullbackTouchAtrFraction·ATR
    //                     short → bar.High ≥ M15_EMA − PullbackTouchAtrFraction·ATR
    //     (i.e. the bar's range came within tolerance of the EMA from the trend side).
    //   • Wick/body ratio: rejection-side wick ≥ RejectionWickToBodyRatio · |body|.
    //   • Close-location: long  → (close − low) / range ≥ 1 − CloseLocationFraction
    //                     short → (close − low) / range ≤ CloseLocationFraction.
    //
    // Body-zero (doji) is rejected — there's no wick/body ratio to evaluate.
    // -------------------------------------------------------------------------
    private static bool TryDetectPullbackRejection(
        TrendPullbackConfig cfg,
        SymbolState state,
        QuoteBar bar,
        InsightDirection direction,
        out decimal rejectionExtreme)
    {
        rejectionExtreme = 0m;
        if (!state.M15Ema.IsReady || double.IsNaN(state.CurrentAtr)) return false;

        var range = bar.High - bar.Low;
        if (range <= 0m) return false;
        var body = System.Math.Abs(bar.Close - bar.Open);
        if (body <= 0m) return false;

        var ema = (decimal)state.M15Ema.Current.Value;
        var atr = (decimal)state.CurrentAtr;
        var touchBand = cfg.PullbackTouchAtrFraction * atr;
        var minWick = cfg.RejectionWickToBodyRatio * body;
        var closeLoc = (bar.Close - bar.Low) / range;  // 0=at low, 1=at high

        if (direction == InsightDirection.Up)
        {
            // Pullback into EMA from above.
            if (bar.Low > ema + touchBand) return false;
            // Lower wick = min(O,C) - L.
            var lowerWick = System.Math.Min(bar.Open, bar.Close) - bar.Low;
            if (lowerWick < minWick) return false;
            // Close in TOP fraction of range.
            if (closeLoc < 1m - cfg.RejectionCloseLocationFraction) return false;
            rejectionExtreme = bar.Low;
            return true;
        }
        else  // Down
        {
            if (bar.High < ema - touchBand) return false;
            var upperWick = bar.High - System.Math.Max(bar.Open, bar.Close);
            if (upperWick < minWick) return false;
            if (closeLoc > cfg.RejectionCloseLocationFraction) return false;
            rejectionExtreme = bar.High;
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // Build trade plan and emit. Entry = bar.Close. Stop = rejectionExtreme ±
    // buffer*ATR. Target = max-RR of {RewardMultipleR, prior M15 swing extreme}.
    // Tag carries trailBe1R so the executor can implement the trailing rule
    // without having to read alpha config.
    // -------------------------------------------------------------------------
    private void EmitTrade(
        SymbolState state,
        QuoteBar bar,
        InsightDirection direction,
        decimal rejectionExtreme,
        RegimeSnapshot snap)
    {
        var entry = bar.Close;
        var atr = (decimal)state.CurrentAtr;
        var buffer  = _cfg.StopBufferAtrFraction * atr;
        var minDist = _cfg.MinStopDistanceAtr    * atr;

        // Stop sits at the FARTHER of (a) the rejection-extreme + structural buffer
        // and (b) entry ± minimum-distance floor — see VwapReversionAlpha for the
        // same contract and Phase-2 analysis that motivated the floor.
        decimal stop, swingTarget;
        if (direction == InsightDirection.Up)
        {
            var structural = rejectionExtreme - buffer;
            var floor      = entry            - minDist;
            stop = System.Math.Min(structural, floor); // long: lower = farther from entry
            swingTarget = state.PriorSwingHigh();
        }
        else
        {
            var structural = rejectionExtreme + buffer;
            var floor      = entry            + minDist;
            stop = System.Math.Max(structural, floor); // short: higher = farther from entry
            swingTarget = state.PriorSwingLow();
        }

        var risk = System.Math.Abs(entry - stop);
        if (risk <= 0m) return;  // degenerate

        var swingRR = direction == InsightDirection.Up
            ? (swingTarget - entry) / risk
            : (entry - swingTarget) / risk;

        decimal rr, targetPrice;
        string targetSrc;
        if (swingRR >= _cfg.RewardMultipleR)
        {
            rr = swingRR;
            targetSrc = "swing";
            targetPrice = swingTarget;
        }
        else
        {
            rr = _cfg.RewardMultipleR;
            targetSrc = "rr";
            targetPrice = direction == InsightDirection.Up
                ? entry + rr * risk
                : entry - rr * risk;
        }

        var utc = bar.EndTime.ToUniversalTime();
        var sessionClose = utc.Date.Add(_cfg.TradingWindowEndUtc);
        if (sessionClose <= utc) sessionClose = sessionClose.AddDays(1);  // bar straddles 21:00
        var period = sessionClose - utc;
        if (period < _cfg.EntryBarPeriod) period = _cfg.EntryBarPeriod;
        if (period > _cfg.MaxInsightPeriod) period = _cfg.MaxInsightPeriod;

        var tag = BuildTag(entry, stop, targetPrice, rr, targetSrc,
                           _cfg.TrailToBreakevenAfter1R, snap.Kind);

        var insight = Insight.Price(
            symbol: state.Symbol,
            period: period,
            direction: direction,
            magnitude: null,
            confidence: null,
            sourceModel: TrendPullbackConfig.SourceModelName,
            weight: null,
            tag: tag);

        _pending.Add(insight);
    }

    internal static string BuildTag(
        decimal entry, decimal stop, decimal target, decimal rr,
        string targetSrc, bool trailBe1R, ForexShop.Regime.RegimeKind kind)
    {
        // Hand-rolled JSON, same convention as VwapReversion. Strategy-specific
        // extensions: target, targetSrc ∈ {"swing","rr"}, trailBe1R.
        // riskBps stays 0 because PCM owns sizing. `kind` pins the regime at gate-time.
        return $"{{\"entry\":{F(entry)},\"stop\":{F(stop)},\"target\":{F(target)}," +
               $"\"rr\":{F(rr)},\"targetSrc\":\"{targetSrc}\"," +
               $"\"trailBe1R\":{(trailBe1R ? "true" : "false")}," +
               $"\"riskBps\":0,\"regimeOk\":true,\"kind\":\"{kind}\"}}";
    }

    private static string F(decimal d) =>
        d.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // -------------------------------------------------------------------------
    // Per-symbol working state. Owns the three consolidators + their indicators,
    // M15 ATR ring + swing buffer, and slope-lookback rings for the two HTF EMAs.
    // -------------------------------------------------------------------------
    private sealed class SymbolState
    {
        public Symbol Symbol { get; }
        public QuoteBarConsolidator M15Consolidator { get; }
        public QuoteBarConsolidator H1Consolidator { get; }
        public QuoteBarConsolidator H4Consolidator { get; }

        // M15 indicators.
        public ExponentialMovingAverage M15Ema { get; }
        public double CurrentAtr { get; private set; } = double.NaN;
        private readonly CircularBuffer _trBuf;
        private double? _prevM15Close;

        // M15 swing buffer (rolling high/low over SwingLookbackBars).
        private readonly CircularBuffer _swingHighs;
        private readonly CircularBuffer _swingLows;

        // HTF indicators.
        public ExponentialMovingAverage H1Ema { get; }
        public ExponentialMovingAverage H4Ema { get; }
        public AverageDirectionalIndex H1Adx { get; }
        public decimal LastH1Close { get; set; }

        // Slope-lookback rings: store the last (HtfSlopeLookback + 1) EMA values so
        // GetH1EmaSlope/GetH4EmaSlope can compare now vs N bars ago.
        private readonly CircularBuffer _h1EmaHistory;
        private readonly CircularBuffer _h4EmaHistory;

        /// <summary>Indicator-side warmup (EMA + ATR). Swing-buffer warmup is separate.</summary>
        public bool IsCoreReady => M15Ema.IsReady && !double.IsNaN(CurrentAtr);

        /// <summary>True once the swing buffer holds a full window of PRIOR bars.</summary>
        public bool HasPriorSwings => _swingHighs.IsFull && _swingLows.IsFull;

        public SymbolState(Symbol symbol, TrendPullbackConfig cfg)
        {
            Symbol = symbol;
            M15Consolidator = new QuoteBarConsolidator(cfg.EntryBarPeriod);
            H1Consolidator = new QuoteBarConsolidator(cfg.HtfFastPeriod);
            H4Consolidator = new QuoteBarConsolidator(cfg.HtfSlowPeriod);

            M15Ema = new ExponentialMovingAverage($"{symbol.Value}_M15_EMA{cfg.EntryEmaPeriod}", cfg.EntryEmaPeriod);
            H1Ema = new ExponentialMovingAverage($"{symbol.Value}_H1_EMA{cfg.HtfEmaPeriod}", cfg.HtfEmaPeriod);
            H4Ema = new ExponentialMovingAverage($"{symbol.Value}_H4_EMA{cfg.HtfEmaPeriod}", cfg.HtfEmaPeriod);
            H1Adx = new AverageDirectionalIndex($"{symbol.Value}_H1_ADX{cfg.HtfAdxPeriod}", cfg.HtfAdxPeriod);

            _trBuf = new CircularBuffer(cfg.AtrPeriod);
            _swingHighs = new CircularBuffer(cfg.SwingLookbackBars);
            _swingLows = new CircularBuffer(cfg.SwingLookbackBars);

            _h1EmaHistory = new CircularBuffer(cfg.HtfSlopeLookback + 1);
            _h4EmaHistory = new CircularBuffer(cfg.HtfSlopeLookback + 1);
        }

        /// <summary>EMA + ATR. Does NOT touch the swing buffer — caller invokes
        /// PushSwing AFTER the trigger has been evaluated against PRIOR swings.</summary>
        public void UpdateM15Indicators(QuoteBar bar)
        {
            M15Ema.Update(new IndicatorDataPoint(bar.EndTime, bar.Close));

            var high = (double)bar.High;
            var low = (double)bar.Low;
            var close = (double)bar.Close;
            double tr = high - low;
            if (_prevM15Close is double pc)
            {
                var trHigh = System.Math.Abs(high - pc);
                var trLow = System.Math.Abs(low - pc);
                if (trHigh > tr) tr = trHigh;
                if (trLow > tr) tr = trLow;
            }
            _prevM15Close = close;
            _trBuf.Push(tr);
            if (_trBuf.IsFull)
                CurrentAtr = Stats.Mean(_trBuf.ToArrayOldestFirst());
        }

        /// <summary>Push the bar's extremes into the rolling swing window. Call AFTER
        /// the trigger so the current bar never becomes its own target.</summary>
        public void PushSwing(QuoteBar bar)
        {
            _swingHighs.Push((double)bar.High);
            _swingLows.Push((double)bar.Low);
        }

        public decimal PriorSwingHigh()
        {
            var arr = _swingHighs.ToArrayOldestFirst();
            double m = arr[0];
            for (int i = 1; i < arr.Length; i++) if (arr[i] > m) m = arr[i];
            return (decimal)m;
        }

        public decimal PriorSwingLow()
        {
            var arr = _swingLows.ToArrayOldestFirst();
            double m = arr[0];
            for (int i = 1; i < arr.Length; i++) if (arr[i] < m) m = arr[i];
            return (decimal)m;
        }

        public void PushH1EmaHistory(decimal value)
        {
            if (value == decimal.MinValue) return;  // EMA not yet warm
            _h1EmaHistory.Push((double)value);
        }

        public void PushH4EmaHistory(decimal value)
        {
            if (value == decimal.MinValue) return;
            _h4EmaHistory.Push((double)value);
        }

        public bool HasH1EmaSlope() => _h1EmaHistory.IsFull;
        public bool HasH4EmaSlope() => _h4EmaHistory.IsFull;

        public int GetH1EmaSlope() => SlopeSign(_h1EmaHistory);
        public int GetH4EmaSlope() => SlopeSign(_h4EmaHistory);

        private static int SlopeSign(CircularBuffer buf)
        {
            var arr = buf.ToArrayOldestFirst();
            var diff = arr[arr.Length - 1] - arr[0];
            if (diff > 0) return +1;
            if (diff < 0) return -1;
            return 0;
        }
    }

    // -------------------------------------------------------------------------
    // Self-checks. Exercise the pure-logic surfaces (rejection detector, slope,
    // RR picker, tag format). Throws on first failure. The full HTF-trend gate
    // and emit pipeline are exercised end-to-end by the backtest harness — those
    // depend on QCAlgorithm + LEAN indicators warming up, not worth re-creating here.
    // -------------------------------------------------------------------------
    public static void SelfCheck()
    {
        SelfCheck_SlopeSign();
        SelfCheck_RejectionLongHappyPath();
        SelfCheck_RejectionRejectsWeakWick();
        SelfCheck_RejectionRejectsCloseInWrongHalf();
        SelfCheck_RejectionRejectsNoTouch();
        SelfCheck_RejectionShortHappyPath();
        SelfCheck_PriorSwingExcludesCurrentBar();
        SelfCheck_TagFormat();
    }

    private static QuoteBar MakeBar(DateTime endUtc, decimal o, decimal h, decimal l, decimal c)
    {
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var bid = new Bar(o, h, l, c);
        var ask = new Bar(o, h, l, c);
        var period = TimeSpan.FromMinutes(15);
        return new QuoteBar(endUtc - period, sym, bid, 0, ask, 0, period);
    }

    /// <summary>Warm a SymbolState's M15 EMA + ATR with N flat bars so subsequent
    /// trigger tests can run against IsCoreReady=true without re-stating warmup boilerplate.</summary>
    private static SymbolState BuildWarmState(TrendPullbackConfig cfg, decimal flatPrice, int warmBars)
    {
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var state = new SymbolState(sym, cfg);
        var t = new DateTime(2025, 1, 6, 7, 15, 0, DateTimeKind.Utc);
        for (int i = 0; i < warmBars; i++)
        {
            var bar = MakeBar(t, flatPrice, flatPrice + 0.0005m, flatPrice - 0.0005m, flatPrice);
            state.UpdateM15Indicators(bar);
            state.PushSwing(bar);
            t = t.AddMinutes(15);
        }
        return state;
    }

    private static void SelfCheck_SlopeSign()
    {
        var cfg = TrendPullbackConfig.Default with { HtfSlopeLookback = 3 };
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var s = new SymbolState(sym, cfg);

        // Push 4 (= lookback+1) increasing values → slope +1.
        s.PushH1EmaHistory(1.0m); s.PushH1EmaHistory(1.1m);
        s.PushH1EmaHistory(1.2m); s.PushH1EmaHistory(1.3m);
        if (!s.HasH1EmaSlope()) throw new Exception("SlopeSign: should be ready after 4 pushes");
        if (s.GetH1EmaSlope() != +1) throw new Exception($"Expected +1, got {s.GetH1EmaSlope()}");

        // Push 4 decreasing into H4 history → slope -1.
        s.PushH4EmaHistory(1.3m); s.PushH4EmaHistory(1.2m);
        s.PushH4EmaHistory(1.1m); s.PushH4EmaHistory(1.0m);
        if (s.GetH4EmaSlope() != -1) throw new Exception($"Expected -1, got {s.GetH4EmaSlope()}");

        // Flat → 0.
        var s2 = new SymbolState(sym, cfg);
        s2.PushH1EmaHistory(1.0m); s2.PushH1EmaHistory(1.0m);
        s2.PushH1EmaHistory(1.0m); s2.PushH1EmaHistory(1.0m);
        if (s2.GetH1EmaSlope() != 0) throw new Exception($"Expected 0 for flat, got {s2.GetH1EmaSlope()}");
    }

    private static void SelfCheck_RejectionLongHappyPath()
    {
        // Build state warmed at 1.10. EMA settles near 1.10; ATR ≈ 0.001.
        // Rejection bar: long lower wick reaching down through EMA, close near high.
        //   O=1.100, H=1.102, L=1.095, C=1.1015
        //   body = |C-O| = 0.0015
        //   lowerWick = min(O,C) - L = 1.100 - 1.095 = 0.005 → 0.005/0.0015 ≈ 3.3× body ✓
        //   range = 0.007, closeLoc = (1.1015 - 1.095)/0.007 ≈ 0.93 → top 7% ✓
        var cfg = TrendPullbackConfig.Default;
        var state = BuildWarmState(cfg, 1.10m, warmBars: cfg.AtrPeriod + 2);
        var t = new DateTime(2025, 1, 6, 13, 30, 0, DateTimeKind.Utc);
        var bar = MakeBar(t, o: 1.1000m, h: 1.1020m, l: 1.0950m, c: 1.1015m);

        if (!TryDetectPullbackRejection(cfg, state, bar, InsightDirection.Up, out var rej))
            throw new Exception("Long rejection happy path should fire");
        if (rej != 1.0950m)
            throw new Exception($"Long rejectionExtreme expected 1.0950, got {rej}");
    }

    private static void SelfCheck_RejectionRejectsWeakWick()
    {
        // Same touch + close-location, but body large enough that wick/body < 1.5.
        //   O=1.0980, H=1.1020, L=1.0975, C=1.1015
        //   body = 0.0035; lowerWick = 1.0980 - 1.0975 = 0.0005; 0.0005/0.0035 ≈ 0.14× ✗
        var cfg = TrendPullbackConfig.Default;
        var state = BuildWarmState(cfg, 1.10m, warmBars: cfg.AtrPeriod + 2);
        var t = new DateTime(2025, 1, 6, 13, 30, 0, DateTimeKind.Utc);
        var bar = MakeBar(t, o: 1.0980m, h: 1.1020m, l: 1.0975m, c: 1.1015m);

        if (TryDetectPullbackRejection(cfg, state, bar, InsightDirection.Up, out _))
            throw new Exception("Weak wick should NOT pass rejection gate");
    }

    private static void SelfCheck_RejectionRejectsCloseInWrongHalf()
    {
        // Good wick, but close near LOW for a long setup → close-location fails.
        //   O=1.1010, H=1.1020, L=1.0950, C=1.0960
        //   body = 0.005; lowerWick = 1.0960 - 1.0950 = 0.001 → fails wick too.
        // Construct one where wick passes but close is wrong: tiny body near the LOW.
        //   O=1.0965, H=1.1020, L=1.0950, C=1.0960   (body 0.0005, lowerWick 0.001 → 2×; close at low)
        // Hmm lowerWick = min(O,C) - L = 1.0960 - 1.0950 = 0.001; body 0.0005 → 2× ✓
        // closeLoc = (1.0960 - 1.0950) / 0.0070 ≈ 0.14 → not top 70% ✗
        var cfg = TrendPullbackConfig.Default;
        var state = BuildWarmState(cfg, 1.10m, warmBars: cfg.AtrPeriod + 2);
        var t = new DateTime(2025, 1, 6, 13, 30, 0, DateTimeKind.Utc);
        var bar = MakeBar(t, o: 1.0965m, h: 1.1020m, l: 1.0950m, c: 1.0960m);

        if (TryDetectPullbackRejection(cfg, state, bar, InsightDirection.Up, out _))
            throw new Exception("Close in lower half should NOT pass long rejection gate");
    }

    private static void SelfCheck_RejectionRejectsNoTouch()
    {
        // Bar way above EMA, never pulls back. Wick + close-location good but no touch.
        //   EMA ≈ 1.10; ATR ≈ 0.001; touchBand = 0.25*0.001 = 0.00025
        //   Need bar.Low > 1.10025 → set L=1.150.
        var cfg = TrendPullbackConfig.Default;
        var state = BuildWarmState(cfg, 1.10m, warmBars: cfg.AtrPeriod + 2);
        var t = new DateTime(2025, 1, 6, 13, 30, 0, DateTimeKind.Utc);
        var bar = MakeBar(t, o: 1.1500m, h: 1.1520m, l: 1.1495m, c: 1.1515m);

        if (TryDetectPullbackRejection(cfg, state, bar, InsightDirection.Up, out _))
            throw new Exception("Bar far from EMA should NOT pass long rejection gate");
    }

    private static void SelfCheck_RejectionShortHappyPath()
    {
        // Mirror of long happy path: upper wick reaches through EMA, close near low.
        //   O=1.1000, H=1.1050, L=1.0980, C=1.0985
        //   body = 0.0015; upperWick = H - max(O,C) = 1.1050 - 1.1000 = 0.005 → 3.3× ✓
        //   range = 0.0070; closeLoc = (1.0985 - 1.0980)/0.0070 ≈ 0.07 → bottom 7% ✓
        var cfg = TrendPullbackConfig.Default;
        var state = BuildWarmState(cfg, 1.10m, warmBars: cfg.AtrPeriod + 2);
        var t = new DateTime(2025, 1, 6, 13, 30, 0, DateTimeKind.Utc);
        var bar = MakeBar(t, o: 1.1000m, h: 1.1050m, l: 1.0980m, c: 1.0985m);

        if (!TryDetectPullbackRejection(cfg, state, bar, InsightDirection.Down, out var rej))
            throw new Exception("Short rejection happy path should fire");
        if (rej != 1.1050m)
            throw new Exception($"Short rejectionExtreme expected 1.1050, got {rej}");
    }

    private static void SelfCheck_PriorSwingExcludesCurrentBar()
    {
        // Push 20 bars with rising highs; the 21st bar makes a NEW high. PriorSwingHigh
        // before pushing bar 21 must equal bar 20's high, NOT bar 21's.
        var cfg = TrendPullbackConfig.Default with { SwingLookbackBars = 5 };
        var sym = Symbol.Create("EURUSD", SecurityType.Forex, Market.Oanda);
        var state = new SymbolState(sym, cfg);
        var t = new DateTime(2025, 1, 6, 7, 15, 0, DateTimeKind.Utc);

        decimal[] highs = { 1.10m, 1.11m, 1.12m, 1.13m, 1.14m };
        foreach (var h in highs)
        {
            var b = MakeBar(t, h - 0.001m, h, h - 0.002m, h - 0.0005m);
            state.UpdateM15Indicators(b);
            state.PushSwing(b);
            t = t.AddMinutes(15);
        }
        // New bar with brand-new high — query swing BEFORE pushing.
        var sweep = MakeBar(t, 1.149m, 1.200m, 1.148m, 1.150m);
        state.UpdateM15Indicators(sweep);
        var swingBeforePush = state.PriorSwingHigh();
        if (swingBeforePush != 1.14m)
            throw new Exception($"PriorSwingHigh should be 1.14 (pre-push), got {swingBeforePush}");

        state.PushSwing(sweep);
        var swingAfterPush = state.PriorSwingHigh();
        if (swingAfterPush != 1.200m)
            throw new Exception($"After push, swing should reflect new high 1.200, got {swingAfterPush}");
    }

    private static void SelfCheck_TagFormat()
    {
        var tag = BuildTag(entry: 1.1015m, stop: 1.0944m, target: 1.1157m, rr: 2.0m,
                           targetSrc: "swing", trailBe1R: true,
                           kind: ForexShop.Regime.RegimeKind.Trending);
        // Spot-check the required fields. Hand-rolled JSON, so a substring check is fine.
        string[] required = { "\"entry\":1.1015", "\"stop\":1.0944", "\"target\":1.1157",
                              "\"rr\":2.0", "\"targetSrc\":\"swing\"", "\"trailBe1R\":true",
                              "\"riskBps\":0", "\"regimeOk\":true", "\"kind\":\"Trending\"" };
        foreach (var fragment in required)
            if (!tag.Contains(fragment))
                throw new Exception($"Tag missing fragment '{fragment}'. Tag: {tag}");

        var tagOff = BuildTag(1.10m, 1.09m, 1.12m, 2m, "rr", trailBe1R: false,
                              kind: ForexShop.Regime.RegimeKind.Trending);
        if (!tagOff.Contains("\"trailBe1R\":false"))
            throw new Exception($"Tag should report trailBe1R:false when disabled. Tag: {tagOff}");
    }
}
