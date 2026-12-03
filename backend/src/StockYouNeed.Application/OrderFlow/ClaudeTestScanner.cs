using StockYouNeed.Application.Paper;
using StockYouNeed.Domain;

namespace StockYouNeed.Application.OrderFlow;

/// <summary>A setup to watch today, in cash prices, with the levels each strategy would use if it triggered at the trigger price.</summary>
public sealed record ClaudeTestSetup(
    string Strategy, string Setup, string Symbol, string Side, string Sector, int SectorScore, decimal LastClose,
    decimal Trigger, decimal Stop, decimal Target, decimal StopPct, decimal RewardRisk, string HowToEnter);

public sealed record ClaudeTestSector(string Sector, int Score);

public sealed record ClaudeTestScan(DateOnly BasedOn, List<ClaudeTestSector> Sectors, List<ClaudeTestSetup> Setups);

/// <summary>Manual, read-only version of what the recorder watches: same rules, from the last completed session.</summary>
public sealed class ClaudeTestScanner(IPaperRepository paper, IOrderFlowRepository flow)
{
    public async Task<ClaudeTestScan> ScanAsync(string family, CancellationToken ct = default)
    {
        if (!WalletRules.Families.Contains(family)) throw new ArgumentException($"Unknown strategy '{family}'.");
        var u = await paper.LoadDailyAsync(ct);
        var sectors = await flow.SectorsAsync(ct);
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        var date = u.Dates.LastOrDefault(d => d < today);
        if (date == default) throw new InvalidOperationException("No daily history yet.");
        var close = u.Stocks.ToDictionary(s => s.Id, s => s.IndexOf(date) is var i && i >= 0 ? s.Bars[i].Close : 0m);
        var rows = new List<ClaudeTestSetup>();
        ClaudeTestSetup Row(FlowSetup s, decimal stop, decimal target, string how)
        {
            var risk = Math.Abs(s.Level - stop);
            return new(family, s.Strategy, s.Symbol, s.Side, s.Sector, s.SectorScore, close.GetValueOrDefault(s.InstrumentId),
                Math.Round(s.Level, 2), Math.Round(stop, 2), Math.Round(target, 2),
                s.Level > 0 ? Math.Round(risk / s.Level * 100m, 2) : 0, risk > 0 ? Math.Round(Math.Abs(target - s.Level) / risk, 2) : 0, how);
        }
        if (family == FlowRules.FreshCross)
            foreach (var s in FlowRules.Setups(u, date, sectors))
            {
                var d = s.Side == SignalSides.Buy ? 1 : -1;
                rows.Add(Row(s, s.Stop, s.Level * (1 + d * s.MovePct),
                    $"Price {(d > 0 ? "rises above" : "falls below")} the trigger; order flow must pass. Stop trails to the last 2 closes."));
            }
        else if (family == WalletRules.Smc)
            foreach (var s in SmcRules.Setups(u, date, sectors))
                rows.Add(Row(s, s.Stop, s.Level + (s.Level - s.Stop) * SmcRules.TargetR, s.Entry == FlowEntry.Open
                    ? "Sweep: enter about 09:30 if order flow passes; void after 10:00."
                    : $"Wait for price to touch the zone, then {(s.Side == SignalSides.Buy ? "close back above" : "close back below")} it; order flow must pass."));
        else
            foreach (var s in HourlyRules.Setups(u, date, sectors))
            {
                // Levels as if filled exactly at the trigger; a later fill moves the stop with it and may break 1.5:1.
                if (HourlyRules.Plan(s.Side, s.Level, s.Level, s.Stop, s.MovePct, 0) is not var (st, tg)) continue;
                rows.Add(Row(s, st, tg, $"A 15-minute candle (09:15-15:00) closes {(s.Side == SignalSides.Buy ? "above" : "below")} the trigger; " +
                                        "enter at the next 15-minute open if the sector's flow agrees and R:R is still 1.5+."));
            }
        return new ClaudeTestScan(date, FlowRules.SectorScores(u, date, sectors).Select(x => new ClaudeTestSector(x.Sector, x.Score)).ToList(),
            rows.OrderByDescending(r => r.RewardRisk).ToList());
    }
}
