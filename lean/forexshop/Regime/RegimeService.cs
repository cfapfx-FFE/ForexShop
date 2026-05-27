using ForexShop.Regime.Data;
using ForexShop.Regime.Indicators;
using ForexShop.Regime.News;
using QuantConnect;
using QuantConnect.Data.Market;

namespace ForexShop.Regime;

/// <summary>
/// Real orchestration. Owns per-trading-pair <see cref="IndicatorBank"/>s, computes the
/// synthetic DXY log-return whenever all six contributors have synchronized M15 bars, and
/// publishes a <see cref="RegimeSnapshot"/> per symbol on every <see cref="RefreshAll"/>.
///
/// Determinism:
///  - Symbols are sorted by ticker before publishing (Dictionary enumeration order isn't
///    portable across two instances even with the same inserts).
///  - All indicator math is deterministic (no Random, no DateTime.Now, fixed-iteration loops).
///  - DXY synchronization walks timestamps in chronological order.
/// </summary>
public sealed class RegimeService : IRegimeService
{
    private readonly RegimeConfig _cfg;
    private readonly NewsBlackout _news;
    private readonly TickVolumeStore? _tickVolume;     // null = no volume data available
    private readonly DukascopyVolumeStore? _dukaVolume; // null = no bid/ask volume data (OFI stale)
    private readonly GlobalVolHistory? _globalVol;     // null = no VIX data available
    private readonly HashSet<string> _tradingTickers;
    private readonly HashSet<string> _dxyTickers;

    private readonly Dictionary<Symbol, IndicatorBank> _banks = new();
    private readonly Dictionary<Symbol, string> _tickerByPair = new();

    // Per-ticker rolling history of recent log-returns, keyed by bar end-time (UTC).
    // Capped to avoid unbounded growth if a contributor goes missing for a long time.
    private const int MaxPendingPerTicker = 600;
    private readonly Dictionary<string, SortedDictionary<DateTime, double>> _retsByTicker = new();
    private readonly Dictionary<string, decimal> _lastClose = new();

    // Highest bar-end timestamp we've already pushed into DxyCorr for synced contributors.
    private DateTime _lastDxyAdvancedTime = DateTime.MinValue;

    private readonly Dictionary<Symbol, RegimeSnapshot> _latest = new();
    private readonly CrossPairCorrelationTracker _crossCorr;
    private CrossCorrelationMatrix? _latestCrossCorr;
    private GlobalVolSnapshot? _latestGlobalVol;
    private DateTime _lastGlobalVolDate = DateTime.MinValue;   // last date we successfully published

    public RegimeService(RegimeConfig cfg, NewsBlackout news,
                         TickVolumeStore? tickVolume = null,
                         GlobalVolHistory? globalVol = null,
                         DukascopyVolumeStore? dukaVolume = null)
    {
        _cfg = cfg;
        _news = news;
        _tickVolume = tickVolume;
        _dukaVolume = dukaVolume;
        _globalVol = globalVol;
        _tradingTickers = new HashSet<string>(cfg.TradingPairs, StringComparer.Ordinal);
        _dxyTickers = new HashSet<string>(SyntheticDxy.RequiredTickers, StringComparer.Ordinal);
        _crossCorr = new CrossPairCorrelationTracker(cfg.TradingPairs, cfg.CrossPairCorrWindow);
    }

    public IReadOnlyDictionary<Symbol, RegimeSnapshot> Latest => _latest;
    public CrossCorrelationMatrix? LatestCrossCorrelation => _latestCrossCorr;
    public GlobalVolSnapshot? LatestGlobalVol => _latestGlobalVol;

    public bool TryGet(Symbol symbol, out RegimeSnapshot snapshot)
        => _latest.TryGetValue(symbol, out snapshot!);

    public event Action<RegimeSnapshot>? SnapshotPublished;
    public event Action<CrossCorrelationMatrix>? CrossCorrelationMatrixPublished;
    public event Action<GlobalVolSnapshot>? GlobalVolPublished;

    public void OnM15Bar(Symbol symbol, QuoteBar bar)
    {
        var ticker = symbol.Value;
        var endUtc = bar.EndTime.ToUniversalTime();

        // 1. Compute log-return relative to prior close (skip first bar — no prior close).
        double? ret = null;
        if (_lastClose.TryGetValue(ticker, out var prevClose) && prevClose > 0 && bar.Close > 0)
        {
            ret = System.Math.Log((double)(bar.Close / prevClose));
        }
        _lastClose[ticker] = bar.Close;

        // 2. Record return for DXY synchronization (both DXY contributors AND trading pairs
        //    need their return histories so we can pair them up at synced timestamps).
        if (ret.HasValue)
        {
            if (!_retsByTicker.TryGetValue(ticker, out var hist))
            {
                hist = new SortedDictionary<DateTime, double>();
                _retsByTicker[ticker] = hist;
            }
            hist[endUtc] = ret.Value;
            // Trim oldest if we're holding too much.
            while (hist.Count > MaxPendingPerTicker)
                hist.Remove(hist.Keys.First());
        }

        // 3. Feed per-symbol indicators (only for trading pairs — DXY-only pairs have no bank).
        if (_tradingTickers.Contains(ticker))
        {
            if (!_banks.TryGetValue(symbol, out var bank))
            {
                bank = new IndicatorBank(_cfg);
                _banks[symbol] = bank;
                _tickerByPair[symbol] = ticker;
            }

            bank.AtrPercentile.Update((double)bar.High, (double)bar.Low, (double)bar.Close);
            // Feed VoV with the freshly-computed ATR percentile. Skipped while ATR pct is stale.
            if (bank.AtrPercentile.IsReady)
                bank.VolOfVol.Update(bank.AtrPercentile.CurrentPercentile);
            bank.RangeExpansion.Update(endUtc, (double)bar.High, (double)bar.Low, (double)bar.Close);
            bank.Adx.Update((double)bar.High, (double)bar.Low, (double)bar.Close);

            if (ret.HasValue)
            {
                bank.Hurst.Update(ret.Value);
                bank.Lag1.Update(ret.Value);
                bank.Kurtosis.Update(ret.Value);
            }

            // Spread = ask.close - bid.close from the consolidated QuoteBar.
            if (bar.Ask is not null && bar.Bid is not null)
            {
                var spread = (double)(bar.Ask.Close - bar.Bid.Close);
                if (spread >= 0) bank.Spread.Update(endUtc, spread);
            }

            // Tick volume: sum the per-minute store across the bar's [Time, EndTime) window.
            if (_tickVolume is not null)
            {
                var fromUtc = bar.Time.ToUniversalTime();
                var sum = _tickVolume.SumOver(ticker, fromUtc, endUtc);
                if (sum > 0) bank.TickVolume.Update(endUtc, sum);
            }

            // OFI: sum Dukascopy bid/ask posted volumes across [Time, EndTime). Both sides
            // zero = no data for this minute window; skip rather than push (0,0) which would
            // pollute the per-MOD baseline with a fake "balanced" sample.
            if (_dukaVolume is not null)
            {
                var fromUtc = bar.Time.ToUniversalTime();
                var v = _dukaVolume.SumOver(ticker, fromUtc, endUtc);
                if (v.BidVol > 0 || v.AskVol > 0)
                    bank.OrderFlowImbalance.Update(endUtc, v.BidVol, v.AskVol);
            }
        }
    }

    public void RefreshAll(DateTime utcNow)
    {
        // ORDER MATTERS:
        //  1. Advance DxyCorr (consumes _retsByTicker but does NOT GC anymore).
        //  2. Advance CrossPair tracker (also consumes _retsByTicker).
        //  3. GC _retsByTicker based on the MIN watermark — so neither consumer loses data.
        //  4. Compute Hurst (lazy, expensive).
        //  5. Publish per-symbol snapshots in deterministic order.
        //  6. Publish the cross-pair matrix (after all snapshots, so subscribers can correlate).
        AdvanceDxyCorr();
        _crossCorr.Advance(_retsByTicker);
        GcReturnsHistory();

        foreach (var bank in _banks.Values) bank.Hurst.Compute();

        foreach (var kv in _banks.OrderBy(kv => kv.Key.Value, StringComparer.Ordinal))
        {
            var symbol = kv.Key;
            var bank = kv.Value;
            var snap = BuildSnapshot(symbol, bank, utcNow);
            _latest[symbol] = snap;
            SnapshotPublished?.Invoke(snap);
        }

        _latestCrossCorr = _crossCorr.Snapshot(utcNow);
        CrossCorrelationMatrixPublished?.Invoke(_latestCrossCorr);

        MaybePublishGlobalVol(utcNow);
    }

    /// <summary>
    /// Look up today's VIX close. If it advanced past the last published date AND we have
    /// enough history for a percentile, build a snapshot and fire the event.
    /// </summary>
    private void MaybePublishGlobalVol(DateTime utcNow)
    {
        if (_globalVol is null) return;
        var today = utcNow.Date;
        if (today <= _lastGlobalVolDate) return;

        var level = _globalVol.GetForDate(utcNow);
        if (level is null) return;
        var pct = _globalVol.PercentileOf(utcNow, level.Value, _cfg.GlobalVolPercentileWindow);
        if (pct is null) return;

        _latestGlobalVol = new GlobalVolSnapshot(
            AsOf: today,
            Level: SafeDec(level.Value, 0m),
            Percentile: SafeDec(pct.Value, 0m));
        _lastGlobalVolDate = today;
        GlobalVolPublished?.Invoke(_latestGlobalVol);
    }

    /// <summary>Drop returns history older than the slowest consumer's watermark.</summary>
    private void GcReturnsHistory()
    {
        var hwm = _lastDxyAdvancedTime;
        if (hwm == DateTime.MinValue) return;
        foreach (var hist in _retsByTicker.Values)
        {
            while (hist.Count > 0 && hist.Keys.First() < hwm)
                hist.Remove(hist.Keys.First());
        }
    }

    /// <summary>Cast double→decimal, returning <paramref name="fallback"/> if value is NaN
    /// or infinite. (decimal) NaN throws OverflowException — this is the guarded variant.</summary>
    private static decimal SafeDec(double v, decimal fallback) =>
        double.IsFinite(v) ? (decimal)v : fallback;

    private RegimeSnapshot BuildSnapshot(Symbol symbol, IndicatorBank bank, DateTime utcNow)
    {
        var atrReady = bank.AtrPercentile.IsReady && double.IsFinite(bank.AtrPercentile.CurrentPercentile);
        var bucket = atrReady
            ? AtrPercentileIndicator.BucketOf(
                bank.AtrPercentile.CurrentPercentile, (double)_cfg.AtrBucketLow, (double)_cfg.AtrBucketHigh)
            : AtrBucket.Normal;

        var stale =
            !atrReady ||
            !bank.VolOfVol.IsReady       || !double.IsFinite(bank.VolOfVol.Current) ||
            !bank.Hurst.IsReady          || !double.IsFinite(bank.Hurst.Current) ||
            !bank.Adx.IsReady            || !double.IsFinite(bank.Adx.Current) ||
            !bank.Lag1.IsReady           || !double.IsFinite(bank.Lag1.Current) ||
            !bank.Kurtosis.IsReady       || !double.IsFinite(bank.Kurtosis.Current) ||
            !bank.RangeExpansion.IsReady || !double.IsFinite(bank.RangeExpansion.Current) ||
            !bank.DxyCorr.IsReady        || !double.IsFinite(bank.DxyCorr.Current) ||
            !bank.Spread.IsReady         || !double.IsFinite(bank.Spread.Current) ||
            !bank.TickVolume.IsReady     || !double.IsFinite(bank.TickVolume.Current) ||
            !bank.OrderFlowImbalance.IsReady || !double.IsFinite(bank.OrderFlowImbalance.CurrentPercentile);

        return new RegimeSnapshot(
            Symbol: symbol,
            AsOf: utcNow,
            AtrPercentile: atrReady ? SafeDec(bank.AtrPercentile.CurrentPercentile, 0m) : 0m,
            AtrBucket: bucket,
            VolOfVol: SafeDec(bank.VolOfVol.Current, 0m),
            HurstExponent: SafeDec(bank.Hurst.Current, 0.5m),
            Adx: SafeDec(bank.Adx.Current, 0m),
            Lag1AutoCorr:  SafeDec(bank.Lag1.Current, 0m),
            ReturnKurtosis: SafeDec(bank.Kurtosis.Current, 3m),
            RangeExpansionRatio: SafeDec(bank.RangeExpansion.Current, 1m),
            Session: SessionClassifier.Classify(utcNow),
            DayOfWeek: utcNow.DayOfWeek,
            DxyCorrAbs: SafeDec(bank.DxyCorr.Current, 0m),
            SpreadPercentile: SafeDec(bank.Spread.Current, 0m),
            TickVolumePercentile: SafeDec(bank.TickVolume.Current, 0m),
            OrderFlowImbalancePercentile: SafeDec(bank.OrderFlowImbalance.CurrentPercentile, 0m),
            OrderFlowImbalanceSign: bank.OrderFlowImbalance.CurrentSign,
            NewsBlackout: _news.IsBlackout(utcNow),
            IsStale: stale,
            Kind: ClassifyKind(
                stale,
                SafeDec(bank.Hurst.Current, 0.5m),
                SafeDec(bank.Adx.Current, 0m)));
    }

    /// <summary>
    /// Map raw Hurst → discrete regime class. Stale snapshots are <see cref="RegimeKind.Unknown"/>
    /// so alphas have a single thing to check instead of two (IsStale AND Kind).
    /// </summary>
    private RegimeKind ClassifyKind(bool stale, decimal hurst, decimal adx)
    {
        if (stale) return RegimeKind.Unknown;
        // MeanReverting: anti-persistent AND directionally weak. Hurst alone was
        // 77% pure on forward VR<1; conditional analysis showed adding ADX<low
        // lifts purity to ~85% (the anti-persistent-but-directional case is
        // "trending with pullbacks", not what VwapReversion exploits).
        if (hurst < _cfg.HurstMeanRevertingBelow && adx < _cfg.AdxMeanRevertingMax)
            return RegimeKind.MeanReverting;
        // Trending: persistent AND directionally strong. Either alone admits
        // weak pseudo-trends that don't sustain (Hurst-only Trending labels
        // were the fuzzy half pre-upgrade — only 38% of forward windows had
        // VR>1; with ADX>=25 that rose to ~50%, with ADX>=30 to ~55%).
        if (hurst > _cfg.HurstTrendingAbove && adx >= _cfg.AdxTrendingMin)
            return RegimeKind.Trending;
        return RegimeKind.Choppy;
    }

    /// <summary>
    /// Walk forward from <see cref="_lastDxyAdvancedTime"/>. For every bar-end timestamp where
    /// ALL six DXY contributors have a return, compute the synthetic DXY return, then for
    /// every trading pair that also has a return at that same timestamp, push the pair into
    /// its DxyCorr indicator. Garbage-collect history older than the new high-water mark.
    /// </summary>
    private void AdvanceDxyCorr()
    {
        // Collect candidate timestamps = union of timestamps across DXY contributors
        // strictly after the last advanced time.
        var candidates = new SortedSet<DateTime>();
        foreach (var ticker in _dxyTickers)
        {
            if (!_retsByTicker.TryGetValue(ticker, out var hist)) continue;
            foreach (var t in hist.Keys)
                if (t > _lastDxyAdvancedTime) candidates.Add(t);
        }

        foreach (var t in candidates)
        {
            // Need all six contributors at this exact timestamp.
            var contribRets = new Dictionary<string, double>(_dxyTickers.Count);
            bool complete = true;
            foreach (var ticker in _dxyTickers)
            {
                if (_retsByTicker.TryGetValue(ticker, out var hist) &&
                    hist.TryGetValue(t, out var r))
                {
                    contribRets[ticker] = r;
                }
                else
                {
                    complete = false;
                    break;
                }
            }
            if (!complete) continue;

            var dxyRet = SyntheticDxy.ComputeLogReturn(contribRets);
            if (dxyRet is null) continue;

            // Push to every trading pair with a return at this timestamp.
            foreach (var (symbol, bank) in _banks)
            {
                var ticker = symbol.Value;
                if (_retsByTicker.TryGetValue(ticker, out var hist) &&
                    hist.TryGetValue(t, out var pairRet))
                {
                    bank.DxyCorr.Update(pairRet, dxyRet.Value);
                }
            }

            _lastDxyAdvancedTime = t;
        }
        // GC moved out of here so CrossPair tracker can also consume _retsByTicker.
    }
}
