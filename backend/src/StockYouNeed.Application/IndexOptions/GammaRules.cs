namespace StockYouNeed.Application.IndexOptions;

/// <summary>One minute of the Nifty option chain around the money.</summary>
public sealed record GammaFrame(DateTimeOffset Time, decimal Spot, IReadOnlyList<GammaStrike> Ladder);

public sealed record GammaStrike(decimal Strike, long CallOi, long PutOi, decimal? CallLtp, decimal? PutLtp);

/// <summary>The five signs for one direction. Null when the data cannot decide a sign.</summary>
public sealed record GammaChecks(bool? NearWall, bool? WritersCovering, bool? PremiumRising, bool? StraddleRising, bool? Momentum)
{
    public int Score => new[] { NearWall, WritersCovering, PremiumRising, StraddleRising, Momentum }.Count(x => x == true);

    public override string ToString() =>
        $"wall {M(NearWall)} · covering {M(WritersCovering)} · premium {M(PremiumRising)} · straddle {M(StraddleRising)} · momentum {M(Momentum)}";

    private static string M(bool? b) => b switch { true => "✓", false => "✗", null => "?" };
}

public sealed record GammaRead(
    decimal Spot, decimal? CallWall, decimal? PutWall, decimal? Pcr,
    GammaChecks Up, GammaChecks Down,
    /// <summary>The first out-of-the-money strike in each direction: the option a blast would multiply.</summary>
    decimal? UpOption, decimal? DownOption);

/// <summary>
/// Signs that often come before a gamma blast on expiry day: the index pinned near the strike where option writers
/// hold the most open interest, those writers starting to cover, cheap options gaining value when time decay should be
/// crushing them, the at-the-money straddle getting dearer, and the index already moving. Each sign is a plain
/// threshold; none of them was fitted to past data, because no past expiry-day chain data exists here yet.
/// </summary>
public static class GammaRules
{
    public const decimal NearWallPct = 0.30m;
    public const decimal CoveringDrop = 0.10m;
    public const decimal PremiumRise = 0.30m;
    public const decimal StraddleRise = 0.05m;
    public const decimal MomentumPct = 0.25m;
    public const int LookbackMinutes = 15;
    public const int AlertScore = 3;
    /// <summary>The straddle normally loses value all afternoon; only after this time is a rise read as a sign.</summary>
    public static readonly TimeOnly StraddleFrom = new(13, 30);
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    /// <summary>Reads the latest frame against the one about 15 minutes earlier and the day's history.</summary>
    public static GammaRead? Read(IReadOnlyList<GammaFrame> frames)
    {
        if (frames.Count == 0) return null;
        var now = frames[^1];
        if (now.Ladder.Count == 0 || now.Spot <= 0) return null;
        var past = frames.LastOrDefault(f => f.Time <= now.Time.AddMinutes(-LookbackMinutes) && f.Time >= now.Time.AddMinutes(-LookbackMinutes - 5));

        var callWall = now.Ladder.MaxBy(s => s.CallOi)!;
        var putWall = now.Ladder.MaxBy(s => s.PutOi)!;
        long calls = now.Ladder.Sum(s => s.CallOi), puts = now.Ladder.Sum(s => s.PutOi);
        var pcr = calls > 0 ? Math.Round((decimal)puts / calls, 3) : (decimal?)null;

        var upOption = now.Ladder.Where(s => s.Strike > now.Spot).MinBy(s => s.Strike)?.Strike;
        var downOption = now.Ladder.Where(s => s.Strike < now.Spot).MaxBy(s => s.Strike)?.Strike;
        var atm = now.Ladder.MinBy(s => Math.Abs(s.Strike - now.Spot))!.Strike;
        var clock = TimeOnly.FromDateTime(now.Time.ToOffset(Ist).DateTime);

        bool? straddle = null;
        if (clock >= StraddleFrom && past is not null
            && Straddle(now, atm) is decimal sNow && Straddle(past, atm) is decimal sPast && sPast > 0)
            straddle = sNow >= sPast * (1 + StraddleRise);
        else if (clock < StraddleFrom) straddle = false;
        decimal? move = past is not null && past.Spot > 0 ? (now.Spot / past.Spot - 1) * 100m : null;

        GammaChecks Side(bool up)
        {
            var wall = up ? callWall : putWall;
            var oi = (GammaStrike s) => up ? s.CallOi : s.PutOi;
            var near = Math.Abs(wall.Strike - now.Spot) / now.Spot * 100m <= NearWallPct;
            // Writers covering: the wall's open interest is clearly below its highest reading today.
            var peak = frames.Select(f => f.Ladder.FirstOrDefault(s => s.Strike == wall.Strike)).Where(s => s is not null).Max(s => oi(s!));
            bool? covering = peak > 0 ? oi(wall) <= peak * (1 - CoveringDrop) : null;
            var opt = up ? upOption : downOption;
            bool? premium = null;
            if (opt is decimal k && past is not null)
            {
                var a = Ltp(now, k, up);
                var b = Ltp(past, k, up);
                if (a is > 0 && b is > 0) premium = a >= b * (1 + PremiumRise);
            }
            bool? momentum = move is decimal m ? (up ? m >= MomentumPct : m <= -MomentumPct) : null;
            return new GammaChecks(near, covering, premium, straddle, momentum);
        }

        return new GammaRead(now.Spot, callWall.Strike, putWall.Strike, pcr, Side(true), Side(false), upOption, downOption);
    }

    public static decimal? Ltp(GammaFrame f, decimal strike, bool call)
    {
        var s = f.Ladder.FirstOrDefault(x => x.Strike == strike);
        return s is null ? null : call ? s.CallLtp : s.PutLtp;
    }

    private static decimal? Straddle(GammaFrame f, decimal strike)
    {
        var s = f.Ladder.FirstOrDefault(x => x.Strike == strike);
        return s?.CallLtp is decimal c && s.PutLtp is decimal p ? c + p : null;
    }
}
