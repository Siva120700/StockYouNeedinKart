using StockYouNeed.Application.Crypto;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.Tests;

public class CryptoRulesTests
{
    private static Candle C(decimal o, decimal h, decimal l, decimal c, decimal v = 100, decimal buy = 50, long t = 0) =>
        new(t, t + 59_999, o, h, l, c, v, buy);

    [Fact]
    public void Stop_is_the_tighter_of_strategy_stop_and_one_percent()
    {
        var wide = new CryptoSetup("X", SignalSides.Buy, CryptoRules.Cross15m, 100, 95, 0.05m, CryptoEntry.Cross);
        var p = CryptoRules.Plan(wide, 100.5m, out var why)!.Value;
        Assert.Null(why);
        Assert.Equal(100.5m * 0.99m, p.Stop);
        var tight = wide with { Stop = 100.2m };
        Assert.Equal(100.2m, CryptoRules.Plan(tight, 100.5m, out _)!.Value.Stop);
        // Target 105 is far enough: 1.5R holds. A tiny move does not.
        Assert.Null(CryptoRules.Plan(wide with { MovePct = 0.001m }, 100.5m, out why));
        Assert.Equal("rr_below_1.5", why);
    }

    [Fact]
    public void Smc_targets_two_r_and_shorts_mirror()
    {
        var s = new CryptoSetup("X", SignalSides.Sell, CryptoRules.Smc, 100, 101, 0, CryptoEntry.Retest);
        var p = CryptoRules.Plan(s, 100, out _)!.Value;
        Assert.Equal(101m, p.Stop);
        Assert.Equal(98m, p.Target);
    }

    [Fact]
    public void Leverage_scales_exposure_but_risk_is_capped()
    {
        // 20% margin x 5 = full equity; a 1% stop (+0.1% fees) risks 1.1%, under the 2% cap.
        Assert.Equal(100_000m, CryptoRules.Notional(100_000, 0, 5, 100, 99));
        Assert.Equal(40_000m, CryptoRules.Notional(100_000, 0, 2, 100, 99));
        // A 3% stop at 5x would risk 3.1%: cut to 2% of equity.
        Assert.Equal(Math.Round(2000m / 3.1m, 2) * 1, Math.Round(CryptoRules.Notional(100_000, 0, 5, 100, 97) / 100m, 2));
        Assert.Equal(0, CryptoRules.Notional(100_000, 100_000, 5, 100, 99));
        Assert.True(CryptoRules.Liquidation(SignalSides.Buy, 100, 5) < 99);
    }

    [Theory]
    [InlineData(true, true, null, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(null, true, true, null)]
    [InlineData(true, false, null, null)]
    public void Flow_needs_oi_plus_aggression_or_volume(bool? oi, bool? agg, bool? vol, bool? want) =>
        Assert.Equal(want, new CryptoFlow(oi, agg, vol, null).Passed);

    [Fact]
    public void Flow_reads_taker_share_and_oi_build_up()
    {
        var mins = Enumerable.Range(0, 15).Select(i => C(100 + i * 0.1m, 101 + i, 99, 100.1m + i * 0.1m, 100, 70)).ToList();
        var quarters = Enumerable.Range(0, 30).Select(_ => C(1, 1, 1, 1, 500)).ToList();
        var f = CryptoRules.Flow(SignalSides.Buy, mins, [10m, 11m], quarters);
        Assert.Equal(0.7m, f.BuyShare);
        Assert.True(f.AggressionOk);
        Assert.True(f.OiOk);
        Assert.True(f.VolumeOk);
        Assert.True(f.Passed);
        Assert.False(CryptoRules.Flow(SignalSides.Sell, mins, [10m, 11m], quarters).Passed);
    }

    [Fact]
    public void Only_the_first_close_beyond_the_level_counts()
    {
        var s = new CryptoSetup("X", SignalSides.Buy, CryptoRules.Cross15m, 100, 98, 0.02m, CryptoEntry.Cross);
        Assert.True(CryptoRules.FirstCloseBeyond(s, [C(99, 99, 99, 99), C(99, 101, 99, 100.5m)]));
        Assert.False(CryptoRules.FirstCloseBeyond(s, [C(99, 101, 99, 100.5m), C(99, 101, 99, 100.7m)]));
        Assert.False(CryptoRules.FirstCloseBeyond(s, [C(99, 101, 99, 99.5m)]));
    }

    [Fact]
    public void Setups_skip_days_that_already_crossed()
    {
        var d = Enumerable.Range(0, 10).Select(i => C(100, 102, 98, 100 + (i % 2))).ToList();
        var s = CryptoRules.CrossSetups("X", d);
        Assert.Contains(s, x => x.Strategy == CryptoRules.FreshCross && x.Side == SignalSides.Buy && x.Level == 102);
        d.Add(C(100, 103, 98, 101));
        Assert.DoesNotContain(CryptoRules.CrossSetups("X", d), x => x.Side == SignalSides.Buy);
    }

    [Fact]
    public void Daily_candles_give_only_the_fresh_cross()
    {
        var d = Enumerable.Range(0, 10).Select(i => C(100, 102, 98, 100 + (i % 2))).ToList();
        Assert.All(CryptoRules.CrossSetups("X", d), x => Assert.Equal(CryptoRules.FreshCross, x.Strategy));
    }

    [Fact]
    public void Hour_setups_use_the_last_two_hours_with_the_body_as_stop()
    {
        var h = Enumerable.Range(0, 8).Select(i => C(100, 101, 99, 100 + (i % 2) * 0.5m)).ToList();
        h.Add(C(100.2m, 101.4m, 99.6m, 100.8m));
        h.Add(C(100.8m, 101.2m, 99.9m, 100.4m));
        var s = CryptoRules.HourSetups("X", h);
        var buy = Assert.Single(s, x => x.Side == SignalSides.Buy);
        Assert.Equal(CryptoRules.Cross15m, buy.Strategy);
        Assert.Equal(101.4m, buy.Level);
        Assert.Equal(100.2m, buy.Stop);
        var sell = Assert.Single(s, x => x.Side == SignalSides.Sell);
        Assert.Equal(99.6m, sell.Level);
        Assert.Equal(100.8m, sell.Stop);
        // An hour that already broke the two before it is not fresh: no buy level for the next hour.
        h.Add(C(100.4m, 101.6m, 100.3m, 101.5m));
        Assert.DoesNotContain(CryptoRules.HourSetups("X", h), x => x.Side == SignalSides.Buy);
    }

    [Fact]
    public void Retest_needs_a_touch_then_a_close_back_beyond()
    {
        var p = new CryptoSetup("X", SignalSides.Buy, CryptoRules.FreshCross, 100, 98, 0.05m, CryptoEntry.Cross);
        var t = new CryptoRetestTracker(p, 0);
        Assert.Equal(CryptoRules.FreshRetest, t.Strategy);
        Assert.Null(t.Feed(C(100.5m, 101, 100.4m, 100.8m, t: 0)));      // no touch yet
        Assert.Null(t.Feed(C(100.8m, 100.9m, 99.8m, 99.9m, t: 60_000))); // touched, closed below
        var e = t.Feed(C(99.9m, 100.4m, 99.85m, 100.3m, t: 120_000));    // reclaimed
        Assert.NotNull(e);
        Assert.Equal(CryptoRules.FreshRetest, e!.Strategy);
        Assert.True(e.Stop < 99.8m && e.Stop > 99.7m);
        Assert.True(t.Done);
        // The stop is kept at least 0.3% away even when the retest low is right at the entry.
        Assert.Equal(100.3m * 0.997m, CryptoRules.Plan(e with { Stop = 100.29m }, 100.3m, out _)!.Value.Stop);
    }

    [Fact]
    public void Retest_is_cancelled_by_a_deep_pullback_or_time()
    {
        var p = new CryptoSetup("X", SignalSides.Sell, CryptoRules.Cross15m, 100, 102, 0.05m, CryptoEntry.Cross);
        var t = new CryptoRetestTracker(p, 0);
        Assert.True(t.Quarter);
        Assert.Null(t.Feed(C(100, 101.2m, 99.5m, 100.9m)));
        Assert.True(t.Done);
        var late = new CryptoRetestTracker(p, 0);
        Assert.Null(late.Feed(C(100, 100.05m, 99, 99.5m, t: 25 * 3_600_000L)));
        Assert.True(late.Done);
    }
}
