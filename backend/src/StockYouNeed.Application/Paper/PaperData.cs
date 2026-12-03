using StockYouNeed.Domain;

namespace StockYouNeed.Application.Paper;

/// <summary>Daily history, oldest first, with date lookup and the few indicators the strategies need.</summary>
public sealed class PaperSeries
{
    public Guid Id { get; }
    public string Symbol { get; }
    public MarketBarRow[] Bars { get; }
    private readonly Dictionary<DateOnly, int> _index;
    private readonly decimal[] _sum;

    public PaperSeries(Guid id, string symbol, IEnumerable<MarketBarRow> bars)
    {
        Id = id;
        Symbol = symbol;
        Bars = bars.OrderBy(b => b.TradeDate).ToArray();
        _index = Bars.Select((b, i) => (b.TradeDate, i)).ToDictionary(x => x.TradeDate, x => x.i);
        _sum = new decimal[Bars.Length + 1];
        for (var i = 0; i < Bars.Length; i++) _sum[i + 1] = _sum[i] + Bars[i].Close;
    }

    public int IndexOf(DateOnly d) => _index.TryGetValue(d, out var i) ? i : -1;

    public decimal? Sma(int i, int n) => i + 1 < n ? null : (_sum[i + 1] - _sum[i + 1 - n]) / n;

    public List<MarketBarRow> NewestFirst(int i, int take)
    {
        var start = Math.Max(0, i + 1 - take);
        var l = new List<MarketBarRow>(i + 1 - start);
        for (var k = i; k >= start; k--) l.Add(Bars[k]);
        return l;
    }

    public decimal Atr(int i, int n = 14)
    {
        if (i < n) return 0;
        decimal sum = 0;
        for (var k = i - n + 1; k <= i; k++)
            sum += Math.Max(Bars[k].High - Bars[k].Low,
                Math.Max(Math.Abs(Bars[k].High - Bars[k - 1].Close), Math.Abs(Bars[k].Low - Bars[k - 1].Close)));
        return sum / n;
    }

    public decimal Rvol(int i, int n = 20)
    {
        if (i < n) return 0;
        decimal v = 0;
        for (var k = i - n; k < i; k++) v += Bars[k].Volume;
        return v <= 0 ? 0 : Bars[i].Volume / (v / n);
    }

    public decimal Rsi(int i, int n)
    {
        if (i < n) return 50;
        decimal g = 0, l = 0;
        for (var k = i - n + 1; k <= i; k++)
        {
            var d = Bars[k].Close - Bars[k - 1].Close;
            if (d > 0) g += d;
            else l -= d;
        }
        return g + l == 0 ? 50 : 100 * g / (g + l);
    }

    public decimal HighestHigh(int from, int to)
    {
        var h = 0m;
        for (var k = Math.Max(0, from); k <= to; k++) h = Math.Max(h, Bars[k].High);
        return h;
    }
}

public sealed class PaperUniverse
{
    public required IReadOnlyList<PaperSeries> Stocks { get; init; }
    public PaperSeries? Nifty { get; init; }
    public IReadOnlyDictionary<Guid, PaperSeries> SectorOf { get; init; } = new Dictionary<Guid, PaperSeries>();

    private List<DateOnly>? _dates;

    /// <summary>Sessions on which at least a quarter of the universe traded (drops stray bars).</summary>
    public List<DateOnly> Dates => _dates ??= Stocks.SelectMany(s => s.Bars).GroupBy(b => b.TradeDate)
        .Where(g => g.Count() * 4 >= Stocks.Count).Select(g => g.Key).Order().ToList();

    public Dictionary<Guid, PaperBar> BarsOn(DateOnly d)
    {
        var r = new Dictionary<Guid, PaperBar>();
        foreach (var s in Stocks)
        {
            var i = s.IndexOf(d);
            if (i < 0) continue;
            var b = s.Bars[i];
            r[s.Id] = new PaperBar(d.ToDateTime(TimeOnly.MinValue), b.Open, b.High, b.Low, b.Close, b.Volume);
        }
        return r;
    }

    /// <summary>Market regime: Nifty above its 200-day average. Missing data counts as off.</summary>
    public bool RiskOn(DateOnly d)
    {
        if (Nifty is null) return false;
        var i = Nifty.IndexOf(d);
        return i >= 0 && Nifty.Sma(i, 200) is decimal m && Nifty.Bars[i].Close > m;
    }
}
