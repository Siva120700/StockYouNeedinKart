using StockYouNeed.Application.IndexOptions;
using Xunit;

namespace StockYouNeed.Application.Tests;

public class GammaRulesTests
{
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    private static DateTimeOffset At(int h, int m) => new(2026, 12, 8, h, m, 0, Ist);

    private static GammaFrame Frame(DateTimeOffset t, decimal spot, long wallCallOi, decimal otmCall, decimal atmCall = 40, decimal atmPut = 40) =>
        new(t, spot,
        [
            new GammaStrike(24950, 500_000, 2_000_000, atmCall + 50, 5),
            new GammaStrike(25000, 900_000, 1_200_000, atmCall, atmPut),
            new GammaStrike(25050, wallCallOi, 400_000, otmCall, 60),
            new GammaStrike(25100, 1_500_000, 100_000, 3, 110),
        ]);

    [Fact]
    public void Quiet_afternoon_scores_low()
    {
        var frames = new List<GammaFrame>
        {
            Frame(At(13, 40), 25010, 3_000_000, otmCall: 20),
            Frame(At(13, 55), 25005, 3_050_000, otmCall: 16),
        };
        var r = GammaRules.Read(frames)!;
        Assert.Equal(25050, r.CallWall);
        Assert.Equal(24950, r.PutWall);
        Assert.False(r.Up.WritersCovering);
        Assert.False(r.Up.PremiumRising);
        Assert.False(r.Up.Momentum);
        Assert.True(r.Up.Score < GammaRules.AlertScore);
    }

    [Fact]
    public void Index_pushing_into_the_call_wall_while_writers_cover_scores_an_up_alert()
    {
        var frames = new List<GammaFrame>
        {
            Frame(At(14, 0), 24960, 3_000_000, otmCall: 12, atmCall: 30, atmPut: 40),
            // 15 minutes later: index up 0.3%, wall OI down 20%, the 25050 call up 2.5x, straddle dearer.
            Frame(At(14, 15), 25035, 2_400_000, otmCall: 30, atmCall: 60, atmPut: 20),
        };
        var r = GammaRules.Read(frames)!;
        Assert.Equal(25050, r.CallWall);
        Assert.Equal(25050, r.UpOption);
        Assert.True(r.Up.NearWall);
        Assert.True(r.Up.WritersCovering);
        Assert.True(r.Up.PremiumRising);
        Assert.True(r.Up.StraddleRising);
        Assert.True(r.Up.Momentum);
        Assert.Equal(5, r.Up.Score);
        Assert.False(r.Down.Momentum);
    }

    [Fact]
    public void Straddle_rise_is_ignored_before_13_30()
    {
        var frames = new List<GammaFrame>
        {
            Frame(At(12, 0), 25000, 3_000_000, otmCall: 12, atmCall: 30, atmPut: 30),
            Frame(At(12, 15), 25000, 3_000_000, otmCall: 12, atmCall: 50, atmPut: 30),
        };
        Assert.False(GammaRules.Read(frames)!.Up.StraddleRising);
    }

    [Fact]
    public void Without_a_frame_15_minutes_back_the_changes_are_unknown()
    {
        var r = GammaRules.Read([Frame(At(14, 0), 25040, 3_000_000, otmCall: 12)])!;
        Assert.Null(r.Up.PremiumRising);
        Assert.Null(r.Up.Momentum);
        Assert.True(r.Up.NearWall);
    }
}
