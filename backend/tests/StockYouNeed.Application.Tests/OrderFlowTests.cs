using StockYouNeed.Application.OrderFlow;
using StockYouNeed.Application.Paper;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.Tests;

public class OrderFlowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 30, 9, 15, 0, TimeSpan.FromHours(5.5));

    private static List<FlowSample> Samples(int n, decimal step, long oiStep, int gapAt = -1) =>
        Enumerable.Range(0, n).Select(i => new FlowSample(T0.AddMinutes(i + (gapAt >= 0 && i >= gapAt ? 10 : 0)),
            100 + step * i, 1000 * i, 5000 + oiStep * i, 100 + step * i - 0.05m, 100 + step * i + 0.05m, 100 + step * i)).ToList();

    [Theory]
    [InlineData(101, 100, 11, 10, "long_buildup")]
    [InlineData(99, 100, 11, 10, "short_buildup")]
    [InlineData(101, 100, 9, 10, "short_covering")]
    [InlineData(99, 100, 9, 10, "long_unwinding")]
    [InlineData(100, 100, 11, 10, "oi_flat")]
    public void BuildUp_uses_price_and_oi(int p, int p0, int oi, int oi0, string want) =>
        Assert.Equal(want, FuturesBuildUp.Classify(p, p0, oi, oi0, null));

    [Fact]
    public void Conflict_can_fire_on_both_sides()
    {
        Assert.True(FuturesBuildUp.IsConflict(SignalSides.Buy, FuturesBuildUp.Classify(99, 100, 11, 10, null)));
        Assert.True(FuturesBuildUp.IsConflict(SignalSides.Sell, FuturesBuildUp.Classify(101, 100, 11, 10, null)));
        Assert.False(FuturesBuildUp.IsConflict(SignalSides.Buy, FuturesBuildUp.Classify(101, 100, 11, 10, null)));
    }

    [Fact]
    public void Window_requires_full_unbroken_coverage()
    {
        Assert.Null(FlowRules.Window(Samples(15, 0.1m, 1)));
        Assert.Equal(16, FlowRules.Window(Samples(20, 0.1m, 1))!.Count);
        Assert.Null(FlowRules.Window(Samples(20, 0.1m, 1, gapAt: 12)));
    }

    [Fact]
    public void Oi_and_aggression_follow_side()
    {
        var up = FlowRules.Window(Samples(20, 0.1m, 10));
        Assert.True(FlowRules.OiOk(SignalSides.Buy, up));
        Assert.False(FlowRules.OiOk(SignalSides.Sell, up));
        Assert.True(FlowRules.AggressionOk(SignalSides.Buy, up));
        Assert.False(FlowRules.AggressionOk(SignalSides.Sell, up));
        // Price up on falling OI is short covering: rejected.
        Assert.False(FlowRules.OiOk(SignalSides.Buy, FlowRules.Window(Samples(20, 0.1m, -10))));
        Assert.True(FlowRules.OiOk(SignalSides.Sell, FlowRules.Window(Samples(20, -0.1m, 10))));
    }

    [Theory]
    [InlineData(true, true, true, false, true)]
    [InlineData(true, true, false, false, false)]
    [InlineData(false, true, true, true, false)]
    [InlineData(null, true, true, true, null)]
    [InlineData(true, true, null, true, true)]
    [InlineData(true, true, null, false, false)]
    [InlineData(true, null, null, true, null)]
    [InlineData(true, false, null, true, false)]
    public void Passed_needs_oi_and_two_more(bool? oi, bool? a, bool? v, bool? s, bool? want) =>
        Assert.Equal(want, new FlowChecks(oi, a, v, s).Passed);

    [Fact]
    public void Cross_happens_once_and_missed_crosses_are_ignored()
    {
        var s = new FlowSetup(Guid.NewGuid(), "X", SignalSides.Buy, "S", 60, 100, 98, 0.01m);
        FlowSample At(decimal spot) => new(T0, spot, 0, 1, 1, 1, spot);
        Assert.True(FlowRules.Crossed(s, At(99), At(101), new(11, 0)));
        Assert.False(FlowRules.Crossed(s, At(101), At(102), new(11, 0)));
        Assert.True(FlowRules.Crossed(s, null, At(101), new(9, 16)));
        Assert.False(FlowRules.Crossed(s, null, At(101), new(11, 0)));
    }

    [Fact]
    public void Stop_never_loosens_and_net_includes_charges()
    {
        Assert.Equal(101, FlowRules.Trail(SignalSides.Buy, 98, 102, 100, 1));
        Assert.Equal(98, FlowRules.Trail(SignalSides.Buy, 98, 95, 96, 1));
        Assert.Equal(99, FlowRules.Trail(SignalSides.Sell, 102, 97, 98, 1));
        Assert.Equal(102, FlowRules.Trail(SignalSides.Sell, 102, 105, 104, 1));
        Assert.Equal(1 - FlowRules.ChargesPct, FlowRules.NetPct(SignalSides.Buy, 100, 101));
        Assert.Equal(-1 - FlowRules.ChargesPct, FlowRules.NetPct(SignalSides.Sell, 100, 101));
    }

    [Theory]
    [InlineData("{\"exchTradeTime\":\"30-Nov-2026 09:20:00\"}", true)]
    [InlineData("{\"exchTradeTime\":\"27-Nov-2026 15:29:59\"}", false)]
    [InlineData("{}", false)]
    public void Stale_quotes_are_not_recorded(string json, bool want) =>
        Assert.Equal(want, OrderFlowRecorder.TradedToday(json, T0.AddMinutes(5)));

    [Fact]
    public void Setups_use_top_and_bottom_sectors_fresh_only_and_no_future_bars()
    {
        var day = new DateOnly(2026, 1, 1);
        var sector = new Dictionary<Guid, string>();
        var stocks = new List<PaperSeries>();
        decimal[] drift = [0.02m, 0.01m, 0m, -0.01m, -0.02m];
        for (var g = 0; g < 5; g++)
        for (var k = 0; k < 3; k++)
        {
            var id = Guid.NewGuid();
            sector[id] = "S" + g;
            var close = 100m;
            var bars = new List<MarketBarRow>();
            for (var i = 0; i < 40; i++)
            {
                if (i > 24) close *= 1 + drift[g];
                var c = close;
                // The k=0 stock repeats its previous close on the last bar, so it does not cross: fresh.
                if (k == 0 && i == 39) c = bars[^1].Close;
                bars.Add(new MarketBarRow { InstrumentId = id, TradeDate = day.AddDays(i), Open = c, Close = c,
                    High = c * 1.005m, Low = c * 0.995m, Volume = 1000 });
            }
            stocks.Add(new PaperSeries(id, $"{g}{k}", bars));
        }
        // S2 has no drift and would always look fresh, but it is neither top nor bottom two.
        var u = new PaperUniverse { Stocks = stocks };
        var s = FlowRules.Setups(u, day.AddDays(38), sector);
        Assert.Empty(s.Where(x => x.Sector != "S2" && x.Side == SignalSides.Buy && x.Level <= x.Stop));
        var scores = FlowRules.SectorScores(u, day.AddDays(39), sector);
        var buy = scores.Take(2).Select(x => x.Sector).ToList();
        var sell = scores.TakeLast(2).Select(x => x.Sector).ToList();
        s = FlowRules.Setups(u, day.AddDays(39), sector);
        Assert.NotEmpty(s);
        Assert.All(s, x => Assert.Contains(x.Sector, x.Side == SignalSides.Buy ? buy : sell));
        Assert.All(s.Where(x => x.Sector != "S2"), x => Assert.EndsWith("0", x.Symbol));

        var cut = new PaperUniverse { Stocks = stocks.Select(x => new PaperSeries(x.Id, x.Symbol, x.Bars.Take(36))).ToList() };
        Assert.Equal(FlowRules.SectorScores(cut, day.AddDays(35), sector), FlowRules.SectorScores(u, day.AddDays(35), sector));
    }

    [Fact]
    public void Sector_agrees_with_its_average_move()
    {
        var down = FlowRules.Window(Samples(20, -0.1m, 1));
        var flat = FlowRules.Window(Samples(20, 0, 1));
        var up = FlowRules.Window(Samples(20, 0.1m, 1));
        Assert.True(FlowRules.SectorOk(SignalSides.Sell, [down, down, up]));
        Assert.False(FlowRules.SectorOk(SignalSides.Buy, [down, down, up]));
        Assert.True(FlowRules.SectorOk(SignalSides.Buy, [up, up, flat]));
        // Fewer than three stocks with data, or no net move, cannot decide.
        Assert.Null(FlowRules.SectorOk(SignalSides.Buy, [up, up, null]));
        Assert.Null(FlowRules.SectorOk(SignalSides.Buy, [flat, flat, flat]));
    }

    [Fact]
    public void Every_strategy_skips_stops_wider_than_two_percent()
    {
        // INDIGO 4 Dec: entry 5633.5, stop 5499 = 2.39%.
        Assert.False(FlowRules.StopAllowed(FlowRules.FreshCross, SignalSides.Buy, 5633.5m, 5499));
        Assert.True(FlowRules.StopAllowed(FlowRules.FreshCross, SignalSides.Buy, 2654.8m, 2617.1m));
        Assert.False(FlowRules.StopAllowed("smc_sweep", SignalSides.Sell, 100, 102.5m));
    }
}
