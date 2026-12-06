using StockYouNeed.Application.OrderFlow;
using StockYouNeed.Application.Paper;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.Tests;

public class SmcRulesTests
{
    private static List<(decimal O, decimal H, decimal L, decimal C)> Walk(int n, int seed)
    {
        var r = new Random(seed);
        var p = 100m;
        return Enumerable.Range(0, n).Select(_ =>
        {
            var o = p;
            p *= 1 + (decimal)(r.NextDouble() - 0.49) * 0.04m;
            return (o, Math.Max(o, p) * 1.004m, Math.Min(o, p) * 0.996m, p);
        }).ToList();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Events_never_use_future_bars(int seed)
    {
        var b = Walk(400, seed);
        var full = SmcRules.Events(b);
        Assert.Contains(full, e => e.Strategy == SmcRules.Sweep);
        Assert.Contains(full, e => e.Strategy == SmcRules.OrderBlock);
        for (var cut = 50; cut < 400; cut += 37)
            Assert.Equal(full.Where(e => e.Index < cut), SmcRules.Events(b.Take(cut).ToList()));
    }

    [Fact]
    public void Stop_is_always_below_a_bullish_level() =>
        Assert.All(SmcRules.Events(Walk(600, 7)).Where(e => e.Level is not null), e => Assert.True(e.Stop < e.Level));

    private static FlowSetup Retest(string side = SignalSides.Buy) => new(Guid.NewGuid(), "X", side, "S", 60,
        100, side == SignalSides.Buy ? 98.5m : 101.5m, 0, SmcRules.OrderBlock, FlowEntry.Retest);

    [Fact]
    public void Retest_enters_on_the_reclaim_not_on_the_touch()
    {
        var t = new SmcTracker(Retest());
        var at = new TimeOnly(11, 0);
        Assert.Equal(SmcTracker.Step.Wait, t.Next(101, at, true));
        Assert.Equal(SmcTracker.Step.Wait, t.Next(99.5m, at, true));
        Assert.Equal(SmcTracker.Step.Enter, t.Next(100.2m, at, true));
    }

    [Fact]
    public void Short_retest_is_the_mirror()
    {
        var t = new SmcTracker(Retest(SignalSides.Sell));
        var at = new TimeOnly(11, 0);
        Assert.Equal(SmcTracker.Step.Wait, t.Next(99, at, true));
        Assert.Equal(SmcTracker.Step.Wait, t.Next(100.5m, at, true));
        Assert.Equal(SmcTracker.Step.Enter, t.Next(99.8m, at, true));
        Assert.Equal(SmcTracker.Step.Drop, new SmcTracker(Retest(SignalSides.Sell)).Next(101.6m, at, true));
    }

    [Fact]
    public void Stop_breach_drops_and_unjudged_reclaim_needs_a_new_touch()
    {
        var at = new TimeOnly(9, 20);
        Assert.Equal(SmcTracker.Step.Drop, new SmcTracker(Retest()).Next(98.4m, at, true));
        var t = new SmcTracker(Retest());
        t.Next(99.5m, at, false);
        Assert.Equal(SmcTracker.Step.Wait, t.Next(100.5m, at, false));
        Assert.Equal(SmcTracker.Step.Wait, t.Next(101, new(9, 40), true));
        t.Next(99.8m, new(9, 50), true);
        Assert.Equal(SmcTracker.Step.Enter, t.Next(100.1m, new(9, 51), true));
    }

    [Fact]
    public void Sweep_waits_for_the_window_and_expires_at_ten()
    {
        var s = Retest() with { Entry = FlowEntry.Open, Strategy = SmcRules.Sweep };
        var t = new SmcTracker(s);
        Assert.Equal(SmcTracker.Step.Wait, t.Next(100, new(9, 20), false));
        Assert.Equal(SmcTracker.Step.Enter, t.Next(100, new(9, 31), true));
        Assert.Equal(SmcTracker.Step.Drop, new SmcTracker(s).Next(100, new(10, 0), true));
    }

    [Theory]
    [InlineData(SmcRules.OrderBlock, "buy", 100, 98, true)]
    [InlineData(SmcRules.OrderBlock, "buy", 100, 97.9, false)]
    [InlineData(SmcRules.OrderBlock, "sell", 100, 102, true)]
    [InlineData(SmcRules.OrderBlock, "sell", 100, 102.1, false)]
    [InlineData(FlowRules.FreshCross, "buy", 100, 95, false)]
    [InlineData(FlowRules.FreshCross, "buy", 100, 98, true)]
    [InlineData(FlowRules.FreshCross, "buy", 100, 101, false)]
    public void Two_percent_limit_applies_to_every_strategy(string strategy, string side, double entry, double stop, bool want) =>
        Assert.Equal(want, FlowRules.StopAllowed(strategy, side, (decimal)entry, (decimal)stop));

    [Fact]
    public void Setups_respect_the_two_percent_limit_and_sector_side()
    {
        var day = new DateOnly(2025, 1, 1);
        var sector = new Dictionary<Guid, string>();
        var stocks = Enumerable.Range(0, 60).Select(k =>
        {
            var id = Guid.NewGuid();
            sector[id] = "S" + k % 6;
            return new PaperSeries(id, "T" + k, Walk(200, k + 1).Select((b, i) => new MarketBarRow
            {
                InstrumentId = id, TradeDate = day.AddDays(i), Open = b.O, High = b.H, Low = b.L, Close = b.C, Volume = 1000
            }));
        }).ToList();
        var u = new PaperUniverse { Stocks = stocks };
        var seen = 0;
        for (var i = 100; i < 200; i += 5)
        {
            var d = day.AddDays(i);
            var scores = FlowRules.SectorScores(u, d, sector);
            foreach (var s in SmcRules.Setups(u, d, sector))
            {
                seen++;
                Assert.True(TradeRules.Allows(s.Side, s.Level, s.Stop));
                Assert.Contains(s.Sector, (s.Side == SignalSides.Buy ? scores.Take(2) : scores.TakeLast(2)).Select(x => x.Sector));
            }
        }
        Assert.True(seen > 0);
    }
}
