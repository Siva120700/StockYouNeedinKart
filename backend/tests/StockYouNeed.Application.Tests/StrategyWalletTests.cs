using StockYouNeed.Application.OrderFlow;
using StockYouNeed.Application.Paper;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.Tests;

public class StrategyWalletTests
{
    [Fact]
    public void Lots_respect_risk_and_margin()
    {
        // Rs 1,000 lot of 100 shares: 1% stop risks Rs 1,000 a lot; 2% of 3 lakh allows 6 lots; margin 18,000 a lot fits 16.
        Assert.Equal(6, WalletRules.Lots(300_000, 0, 1000, 990, 100));
        // Margin bound: 3 lakh equity with 2.9 lakh used leaves room for none.
        Assert.Equal(0, WalletRules.Lots(300_000, 290_000, 1000, 990, 100));
        // A lot whose stop alone exceeds 2% of equity does not fit.
        Assert.Equal(0, WalletRules.Lots(300_000, 0, 1000, 900, 100));
        Assert.Equal(0, WalletRules.Lots(300_000, 0, 1000, 1000, 100));
    }

    [Fact]
    public void Pnl_is_signed_and_after_charges()
    {
        var charges = 1000m * 2 * 50 * FlowRules.ChargesPct / 100m;
        Assert.Equal(1000m - charges, WalletRules.Pnl(SignalSides.Buy, 1000, 1010, 2, 50));
        Assert.Equal(-1000m - charges, WalletRules.Pnl(SignalSides.Sell, 1000, 1010, 2, 50));
    }

    [Fact]
    public void Families_and_hold_days()
    {
        Assert.Equal("smc", WalletRules.Family(SmcRules.OrderBlock));
        Assert.Equal(FlowRules.FreshCross, WalletRules.Family(FlowRules.FreshCross));
        Assert.Equal(5, WalletRules.MaxHoldDays(HourlyRules.Strategy));
        Assert.Equal(20, WalletRules.MaxHoldDays(SmcRules.Sweep));
        Assert.False(WalletRules.NeedsOrderFlow(FlowRules.FreshCross));
        Assert.True(WalletRules.NeedsOrderFlow(SmcRules.OrderBlock));
        Assert.True(WalletRules.NeedsOrderFlow(HourlyRules.Strategy));
    }

    [Theory]
    [InlineData(9, 15, 0)]
    [InlineData(9, 29, 0)]
    [InlineData(9, 30, 1)]
    [InlineData(10, 15, 4)]
    [InlineData(15, 0, 23)]
    [InlineData(15, 20, 24)]
    [InlineData(9, 0, -1)]
    public void Hour_slots(int h, int m, int want) => Assert.Equal(want, HourlyRules.Slot(new TimeOnly(h, m)));

    [Fact]
    public void Plan_uses_tighter_stop_and_requires_one_and_a_half()
    {
        // Body 1.5% away: the 1% stop is tighter. Target 100*1.04=104 from 101 entry: reward 3, risk 1.01.
        var p = HourlyRules.Plan(SignalSides.Buy, 101, 100, 99.5m, 0.04m, 0)!.Value;
        Assert.Equal(101 * 0.99m, p.Stop);
        Assert.Equal(104, p.Target);
        // Body 0.5% away is tighter than 1%.
        Assert.Equal(100.5m, HourlyRules.Plan(SignalSides.Buy, 101, 100, 100.5m, 0.04m, 0)!.Value.Stop);
        // Too little room left: reward 1 against risk 1.01.
        Assert.Null(HourlyRules.Plan(SignalSides.Buy, 101, 100, 99.5m, 0.02m, 0));
        // Short mirror, with futures basis added to levels.
        var s = HourlyRules.Plan(SignalSides.Sell, 99, 100, 101, 0.04m, 1)!.Value;
        Assert.Equal(99 * 1.01m, s.Stop);
        Assert.Equal(97, s.Target);
    }

    [Fact]
    public void Sector_and_flow_helpers()
    {
        Assert.True(HourlyRules.SectorAgrees(SignalSides.Buy, [5m, -2m]));
        Assert.False(HourlyRules.SectorAgrees(SignalSides.Sell, [5m, -2m]));
        Assert.Null(HourlyRules.SectorAgrees(SignalSides.Buy, null));
        Assert.Equal(200, HourlyRules.FlowStep(100, 102, 1000, 1100));
        Assert.Equal(0, HourlyRules.FlowStep(100, 102, 1000, 1000));
    }

    [Fact]
    public void Setups_are_fresh_per_side_and_include_unmapped_stocks()
    {
        var id = Guid.NewGuid();
        var day = new DateOnly(2026, 1, 1);
        // Rising highs every day: the last bar crossed upward, so only the sell side is fresh.
        var bars = Enumerable.Range(0, 10).Select(i => new MarketBarRow
        {
            InstrumentId = id, TradeDate = day.AddDays(i), Open = 100 + i, Close = 100.5m + i, High = 101 + i, Low = 99 + i, Volume = 1
        });
        var u = new PaperUniverse { Stocks = [new PaperSeries(id, "X", bars)] };
        var s = HourlyRules.Setups(u, day.AddDays(9), new Dictionary<Guid, string>());
        Assert.Single(s);
        Assert.Equal(SignalSides.Sell, s[0].Side);
        Assert.Equal("", s[0].Sector);
        Assert.Equal(107m, s[0].Level);
        Assert.Equal(new[] { 109m, 109.5m, 108m, 108.5m }.Max(), s[0].Stop);
    }
}
