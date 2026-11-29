using System.ComponentModel;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>Long-term trends from the board computer's history store.</summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class HistoryTools
{
    [McpServerTool(Name = "eve_history"), Description("Long-term trends for the character from stored history (kept beyond ESI's 30 days): net worth (wallet + assets) over time, ISK per day, SP per day, income and spending by source over the period, best and worst days, where they spent time. Takes a fresh snapshot first if the last is over an hour old. History grows while the board computer runs.")]
    public static Task<string> History(
        HistoryStore store,
        CharacterDataService me,
        SdeService sdeService,
        [Description("Days to cover (default 30, max 3650)")] int days = 30,
        [Description("Optional: character name or ID")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var who = me.ResolveCharacter(character);
            if (store.LastSnapshot(who.CharacterId) is not { } last || last < DateTime.UtcNow.AddHours(-1))
                await HistoryStore.CaptureAsync(store, me, who, ct);

            var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 3650));
            var snaps = store.Snapshots(who.CharacterId, since);
            var journal = store.Journal(who.CharacterId, since);
            var sde = await sdeService.GetAsync(ct);

            var daily = snaps.GroupBy(s => s.Time.Date).OrderBy(g => g.Key).Select(g => g.Last()).ToList();
            double? Worth(Snapshot s) => s.Wallet is null && s.AssetValue is null ? null : (s.Wallet ?? 0) + (s.AssetValue ?? 0);
            var first = daily.FirstOrDefault();
            var latest = daily.LastOrDefault();
            var spanDays = first is not null && latest is not null ? Math.Max(1, (latest.Time - first.Time).TotalDays) : 1;

            var byDay = journal.GroupBy(j => j.Date.Date).Select(g => (Day: g.Key, Net: g.Sum(j => j.Amount ?? 0))).OrderBy(d => d.Day).ToList();
            return new
            {
                character = who.Name,
                snapshots = snaps.Count,
                history_since = snaps.FirstOrDefault()?.Time,
                journal_entries = journal.Count,
                net_worth = latest is null ? null : new
                {
                    now = Worth(latest),
                    wallet = latest.Wallet,
                    assets = latest.AssetValue,
                    change = first is not null && Worth(first) is { } a && Worth(latest) is { } b ? Math.Round(b - a) : (double?)null,
                    per_day = first is not null && Worth(first) is { } a2 && Worth(latest) is { } b2 ? Math.Round((b2 - a2) / spanDays) : (double?)null
                },
                skills = latest is null ? null : new
                {
                    total_sp = latest.TotalSp,
                    sp_gained = first?.TotalSp is { } s0 && latest.TotalSp is { } s1 ? s1 - s0 : (long?)null,
                    sp_per_day = first?.TotalSp is { } s2 && latest.TotalSp is { } s3 ? Math.Round((s3 - s2) / spanDays) : (double?)null
                },
                income_by_source = journal.Where(j => j.Amount > 0).GroupBy(j => j.RefType)
                    .Select(g => new { source = g.Key, isk = Math.Round(g.Sum(j => j.Amount ?? 0)), entries = g.Count() })
                    .OrderByDescending(x => x.isk).Take(12).ToList(),
                spending_by_type = journal.Where(j => j.Amount < 0).GroupBy(j => j.RefType)
                    .Select(g => new { type = g.Key, isk = Math.Round(g.Sum(j => j.Amount ?? 0)), entries = g.Count() })
                    .OrderBy(x => x.isk).Take(8).ToList(),
                best_day = byDay.Count > 0 ? new { day = byDay.MaxBy(d => d.Net).Day, net = Math.Round(byDay.Max(d => d.Net)) } : null,
                worst_day = byDay.Count > 0 ? new { day = byDay.MinBy(d => d.Net).Day, net = Math.Round(byDay.Min(d => d.Net)) } : null,
                time_spent = snaps.Where(s => s.SystemId is not null).GroupBy(s => s.SystemId!.Value)
                    .Select(g => new { system = sde.Systems.GetValueOrDefault(g.Key)?.Name ?? g.Key.ToString(), snapshots = g.Count() })
                    .OrderByDescending(x => x.snapshots).Take(5).ToList(),
                worth_by_day = daily.Select(d => new { day = d.Time.ToString("yyyy-MM-dd"), worth = Worth(d), wallet = d.Wallet, sp = d.TotalSp }).TakeLast(60).ToList(),
                note = "Net worth uses CCP average prices for assets. Snapshots are taken hourly while the board computer runs (and whenever this tool is called)."
            };
        });
}
