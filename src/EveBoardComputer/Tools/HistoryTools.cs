using System.ComponentModel;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Long-term trends from the board computer's history store.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly, OpenWorld = false)]
public static class HistoryTools
{
    [McpServerTool(Name = "eve_history"), Description("Read stored pilot net worth, skill points, wallet flows and system snapshot counts.")]
    public static Task<string> History(
        HistoryStore store,
        CharacterDataService me,
        SdeService sdeService,
        [Description("Days to cover (default 30, max 3650)")] int days = 30,
        [Description("Optional: character name or ID")] string? character = null,
        CancellationToken ct = default,
        [Description(ToolProjection.DetailParam)] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);

            var window = Math.Clamp(days, 1, 3650);
            var page = new ReferencePage(new { tool = "eve_history", pilot = who.CharacterId, grant = who.GrantId, window, detail },
                limit, cursor, ct);
            var since = DateTime.UtcNow.AddDays(-window);
            var snaps = store.Snapshots(who.CharacterId, since);
            var journal = store.Journal(who.CharacterId, since);
            var sde = await sdeService.GetAsync(ct);

            var daysWithSamples = snaps.GroupBy(s => s.Time.Date).OrderBy(g => g.Key).ToArray();
            var daily = daysWithSamples.Select(g => g.LastOrDefault(s => s.NetWorth.HasValue) ?? g.Last()).ToList();
            var trend = NetWorthTrend(snaps);
            var first = daily.FirstOrDefault();
            var latest = snaps.LastOrDefault();
            var spanDays = first is not null && latest is not null ? Math.Max(1, (latest.Time - first.Time).TotalDays) : 1;

            var byDay = journal.GroupBy(j => j.Date.Date).Select(g => (Day: g.Key, Net: g.Sum(j => j.Amount ?? 0))).OrderBy(d => d.Day).ToList();
            var result = new
            {
                character = who.Name,
                pilot_id = who.CharacterId,
                days = window,
                snapshots = snaps.Count,
                history_since = snaps.FirstOrDefault()?.Time,
                snapshot_at = latest?.Time,
                journal_entries = journal.Count,
                net_worth = latest is null ? null : new
                {
                    now = Format.IskAmount(latest.NetWorth),
                    partial = latest.NetWorth is null,
                    wallet = Format.IskAmount(latest.Wallet),
                    assets = Format.IskAmount(latest.AssetValue),
                    buy_escrow = Format.IskAmount(latest.BuyEscrow),
                    sell_stock = Format.IskAmount(latest.SellStock),
                    change = trend.Change,
                    per_day = trend.PerDay
                },
                skills = latest is null ? null : new
                {
                    total_sp = latest.TotalSp,
                    sp_gained = first?.TotalSp is { } s0 && latest.TotalSp is { } s1 ? s1 - s0 : (long?)null,
                    sp_per_day = first?.TotalSp is { } s2 && latest.TotalSp is { } s3 ? Math.Round((s3 - s2) / spanDays) : (double?)null
                },
                income_by_source = journal.Where(j => j.Amount > 0).GroupBy(j => j.RefType)
                    .Select(g => new { source = g.Key, isk = Math.Round(g.Sum(j => j.Amount ?? 0)), entries = g.Count() })
                    .OrderByDescending(x => x.isk).ThenBy(x => x.source, StringComparer.Ordinal).ToList(),
                spending_by_type = journal.Where(j => j.Amount < 0).GroupBy(j => j.RefType)
                    .Select(g => new { type = g.Key, isk = Math.Round(g.Sum(j => j.Amount ?? 0)), entries = g.Count() })
                    .OrderBy(x => x.isk).ThenBy(x => x.type, StringComparer.Ordinal).ToList(),
                best_day = byDay.Count > 0 ? new { day = byDay.MaxBy(d => d.Net).Day, net = Math.Round(byDay.Max(d => d.Net)) } : null,
                worst_day = byDay.Count > 0 ? new { day = byDay.MinBy(d => d.Net).Day, net = Math.Round(byDay.Min(d => d.Net)) } : null,
                time_spent = snaps.Where(s => s.SystemId is not null).GroupBy(s => s.SystemId!.Value)
                    .Select(g => new { system_id = g.Key, system = sde.Systems.GetValueOrDefault(g.Key)?.Name ?? g.Key.ToString(), snapshots = g.Count() })
                    .OrderByDescending(x => x.snapshots).ThenBy(x => x.system_id).ToList(),
                worth_by_day = daily.Select(d => new
                {
                    day = d.Time.ToString("yyyy-MM-dd"), worth = Format.IskAmount(d.NetWorth), partial = d.NetWorth is null,
                    wallet = Format.IskAmount(d.Wallet), assets = Format.IskAmount(d.AssetValue), buy_escrow = Format.IskAmount(d.BuyEscrow),
                    sell_stock = Format.IskAmount(d.SellStock), sp = d.TotalSp
                }).ToList(),
                note = "Net worth marks inventory and listed stock at CCP average prices, with adjusted prices as a fallback. Snapshots are recorded by the board computer."
            };
            return ToolProjection.Decision(result, page, detail, "worth_by_day",
                preview: ["/income_by_source", "/spending_by_type", "/time_spent"]);
        }, cancellationToken: ct);

    internal static (double? Change, double? PerDay) NetWorthTrend(IEnumerable<Snapshot> snapshots)
    {
        var comparable = snapshots.Where(s => s.NetWorth.HasValue).OrderBy(s => s.Time).ToList();
        if (comparable.Count < 2) return (null, null);
        var first = comparable[0];
        var last = comparable[^1];
        var change = last.NetWorth!.Value - first.NetWorth!.Value;
        return (Math.Round(change), Math.Round(change / Math.Max(1, (last.Time - first.Time).TotalDays)));
    }
}
