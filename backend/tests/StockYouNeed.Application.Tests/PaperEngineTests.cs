using System.Text.Json;
using StockYouNeed.Application.Paper;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.Tests;

public class PaperEngineTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly DateTime T0 = new(2025, 1, 1);

    private static PaperConfig Free() => new() { ChargeCosts = false, SlippageBps = 0, MaxStopPct = 100 };

    private static PaperSignal Sig(PaperEntry mode = PaperEntry.NextOpen, decimal entry = 100, string side = SignalSides.Buy)
        => new(Id, "X", "t", side, T0, entry, side == SignalSides.Buy ? 95 : 105, side == SignalSides.Buy ? 110 : 90, 0, mode);

    private static PaperState Run(PaperConfig cfg, PaperSignal sig, params (decimal O, decimal H, decimal L, decimal C)[] bars)
    {
        var s = new PaperState { Cash = cfg.Capital };
        PaperEngine.Step(s, cfg, T0, new Dictionary<Guid, PaperBar>(), [sig]);
        for (var i = 0; i < bars.Length; i++)
        {
            var t = T0.AddDays(i + 1);
            var b = bars[i];
            PaperEngine.Step(s, cfg, t, new Dictionary<Guid, PaperBar> { [Id] = new(t, b.O, b.H, b.L, b.C, 1) }, []);
        }
        return s;
    }

    [Theory]
    [InlineData("buy", 100, 98, true)]
    [InlineData("buy", 100, 97.99, false)]
    [InlineData("sell", 100, 102, true)]
    [InlineData("sell", 100, 102.01, false)]
    [InlineData("buy", 100, 100, false)]
    [InlineData("buy", 100, 101, false)]
    public void Two_percent_stop_rule(string side, double entry, double stop, bool ok)
        => Assert.Equal(ok, TradeRules.Allows(side, (decimal)entry, (decimal)stop));

    [Fact]
    public void Default_wallet_skips_wide_stops_without_tightening()
        => Assert.Empty(Run(new PaperConfig(), Sig(), (100, 101, 99, 100)).Positions);

    [Fact]
    public void Gap_that_pushes_the_stop_past_two_percent_is_skipped()
    {
        var sig = Sig() with { Stop = 98.5m };
        Assert.Single(Run(new PaperConfig(), sig, (100, 101, 99, 100)).Positions);
        Assert.Empty(Run(new PaperConfig(), sig, (101, 102, 100, 101)).Positions);
    }

    [Fact]
    public void Stops_can_be_tightened_but_not_widened_past_two_percent()
    {
        TradeRules.EnsureStopUpdate("buy", 100, 95, 96);
        TradeRules.EnsureStopUpdate("buy", 100, 99, 103);
        Assert.Throws<InvalidOperationException>(() => TradeRules.EnsureStopUpdate("buy", 100, 99, 97));
        Assert.Throws<InvalidOperationException>(() => TradeRules.EnsureEntry("buy", 100, 97));
    }

    [Fact]
    public void Starts_with_three_lakh() => Assert.Equal(300_000m, new PaperConfig().Capital);

    [Fact]
    public void Fills_at_next_open_not_signal_price()
        => Assert.Equal(102m, Run(Free(), Sig(), (102, 103, 101, 102)).Positions.Single().EntryPrice);

    [Fact]
    public void Risk_sizing_and_allocation_cap_both_bind()
    {
        var byRisk = Free();
        byRisk.MaxAllocPct = 100;
        byRisk.RiskPct = 0.5m; // 1500 / 5 per share
        Assert.Equal(300, Run(byRisk, Sig(), (100, 101, 99, 100)).Positions.Single().Quantity);
        var byAlloc = Free();
        byAlloc.MaxAllocPct = 10; // 30,000 / 100
        Assert.Equal(300, Run(byAlloc, Sig(), (100, 101, 99, 100)).Positions.Single().Quantity);
    }

    [Fact]
    public void Stop_wins_when_stop_and_target_share_a_bar()
        => Assert.Equal("stop", Run(Free(), Sig(), (100, 112, 94, 100)).Trades.Single().Reason);

    [Fact]
    public void Gap_through_stop_fills_at_open()
    {
        var t = Run(Free(), Sig(), (100, 101, 99, 100), (90, 92, 88, 91)).Trades.Single();
        Assert.Equal(90m, t.ExitPrice);
        Assert.Equal(-2m, t.RMultiple);
    }

    [Fact]
    public void Skips_entry_that_gaps_past_target()
        => Assert.Empty(Run(Free(), Sig(), (111, 112, 110, 111)).Positions);

    [Fact]
    public void Limit_not_touched_expires()
        => Assert.Empty(Run(Free(), Sig(PaperEntry.Limit), (102, 104, 101, 103), (99, 100, 98, 99)).Positions);

    [Fact]
    public void Stop_entry_gap_fills_at_open()
        => Assert.Equal(103m, Run(Free(), Sig(PaperEntry.Stop), (103, 104, 101, 103)).Positions.Single().EntryPrice);

    [Fact]
    public void Mid_bar_fill_gets_no_same_bar_target()
        => Assert.Empty(Run(Free(), Sig(PaperEntry.Limit), (102, 111, 99, 108)).Trades);

    [Fact]
    public void Cash_wallet_rejects_shorts()
        => Assert.Empty(Run(Free(), Sig(side: SignalSides.Sell), (100, 101, 99, 100)).Positions);

    [Fact]
    public void Short_profit_is_credited_when_allowed()
    {
        var cfg = Free();
        cfg.AllowShort = true;
        var s = Run(cfg, Sig(side: SignalSides.Sell), (100, 101, 99, 100), (95, 96, 89, 90));
        Assert.Equal(6000m, s.Trades.Single().NetPnl);
        Assert.Equal(306_000m, s.Cash);
    }

    [Fact]
    public void Cash_reconciles_with_net_pnl_after_costs()
    {
        var s = Run(new PaperConfig { MaxStopPct = 100 }, Sig(), (100, 101, 99, 100), (105, 112, 104, 111));
        Assert.True(s.Trades.Single().Charges > 100);
        Assert.InRange(s.Cash - 300_000m - s.Trades.Single().NetPnl, -0.02m, 0.02m);
    }

    [Fact]
    public void Same_day_round_trip_pays_intraday_charges_and_reconciles()
    {
        var cfg = new PaperConfig { MaxStopPct = 100, SlippageBps = 0 };
        var s = Run(cfg, Sig(), (100, 112, 99, 111));
        var t = s.Trades.Single();
        var buy = t.Quantity * 100m;
        var sell = t.Quantity * 110m;
        Assert.Equal(cfg.IntradayCharges(buy, false) + cfg.IntradayCharges(sell, true), t.Charges);
        Assert.True(t.Charges < (cfg.Charges(buy, false) + cfg.Charges(sell, true)) / 2);
        Assert.InRange(s.Cash - 300_000m - t.NetPnl, -0.02m, 0.02m);
    }

    [Fact]
    public void Same_bar_cannot_be_applied_twice()
    {
        var s = Run(Free(), Sig());
        Assert.Throws<InvalidOperationException>(
            () => PaperEngine.Step(s, Free(), T0, new Dictionary<Guid, PaperBar>(), []));
    }

    [Fact]
    public void State_survives_json_round_trip()
    {
        var s = Run(Free(), Sig(), (100, 101, 99, 100));
        var copy = JsonSerializer.Deserialize<PaperState>(JsonSerializer.Serialize(s))!;
        Assert.Equal(s.CurrentEquity, copy.CurrentEquity);
        Assert.Equal(s.Positions[0].Stop, copy.Positions[0].Stop);
    }

    [Theory]
    [InlineData("signals")]
    [InlineData("momentum_v2")]
    [InlineData("momentum_v3")]
    [InlineData("breakout")]
    [InlineData("signals_plus")]
    [InlineData("trend_breakout")]
    [InlineData("trend_pullback")]
    [InlineData("momentum_rotation")]
    public void Decisions_do_not_change_when_the_future_changes(string strategy)
    {
        var day0 = new DateOnly(2024, 1, 1);

        PaperSeries Make(int seed, bool corrupt)
        {
            var rnd = new Random(seed);
            var price = 100m;
            var bars = new List<MarketBarRow>();
            for (var i = 0; i < 420; i++)
            {
                var o = price;
                price *= 1 + (decimal)(rnd.NextDouble() - 0.45) * 0.04m;
                var f = corrupt && i > 400 ? 3m : 1m;
                bars.Add(new MarketBarRow
                {
                    TradeDate = day0.AddDays(i),
                    Open = o * f,
                    Close = price * f,
                    High = Math.Max(o, price) * 1.004m * f,
                    Low = Math.Min(o, price) * 0.996m * f,
                    Volume = rnd.Next(500, 3000)
                });
            }
            return new PaperSeries(new Guid(seed, 0, 0, new byte[8]), "S" + seed, bars);
        }

        PaperUniverse Build(bool corrupt) => new()
        {
            Stocks = Enumerable.Range(1, 12).Select(x => Make(x, corrupt)).ToList(),
            Nifty = Make(99, corrupt)
        };

        var (a, b) = (Build(false), Build(true));
        var seen = 0;
        for (var i = 300; i <= 400; i++)
        {
            var x = PaperStrategies.Evaluate(strategy, a, day0.AddDays(i));
            var y = PaperStrategies.Evaluate(strategy, b, day0.AddDays(i));
            Assert.Equal(x.Entries, y.Entries);
            Assert.True(x.Exits.SetEquals(y.Exits));
            seen += x.Entries.Count + x.Exits.Count;
        }
        Assert.True(seen > 0, "test universe produced no decisions");
    }
}
