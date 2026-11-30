using System.ComponentModel;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP tools over the EVE client's local log files (Documents\EVE\logs):
/// game logs (combat, bounties, mining, notifications), chat logs, and
/// market exports. Read-only; nothing here talks to the game or to ESI.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class LogTools
{
    [McpServerTool(Name = "eve_logs_list"), Description("List the EVE client's local log files, newest first: game logs (combat/bounty/mining/notifications per session), chat logs (one per channel per session), market exports (from the market window's Export button), fleet logs. Use the file names with the other eve_logs_* tools. Times are EVE time (UTC).")]
    public static Task<string> ListLogs(
        EveLogService logs,
        [Description("'all' (default), 'game', 'chat', 'market' or 'fleet'")] string kind = "all",
        [Description("Max files to return (default 20, max 200)")] int limit = 20)
        => ToolRunner.RunAsync<object>(() =>
        {
            EnsureFolder(logs);
            var files = logs.ListFiles(ParseKinds(kind), Math.Clamp(limit, 1, 200));
            return Task.FromResult<object?>(files.Select(f => new
            {
                file = f.File,
                kind = f.Kind.ToString().ToLowerInvariant(),
                listener = f.Listener,
                channel = f.Channel,
                session_started = f.SessionStarted,
                last_write = f.LastWriteUtc,
                size_kb = Math.Round(f.SizeBytes / 1024.0, 1)
            }).ToList());
        });

    [McpServerTool(Name = "eve_logs_gamelog"), Description("Read game log lines (combat, bounty, mining, notify, info, warning, question...) from one session file, or from all sessions in the last N hours. Combat lines are verbose; prefer eve_logs_gamelog_summary for totals.")]
    public static Task<string> ReadGamelog(
        EveLogService logs,
        [Description("Optional: a gamelog file name from eve_logs_list. Omit to read across recent sessions.")] string? file = null,
        [Description("Without file: how many hours back to read (default 24)")] double hours = 24,
        [Description("Optional: comma-separated categories to keep, e.g. 'bounty,notify,warning'")] string? categories = null,
        [Description("Optional: only lines containing this text (case-insensitive)")] string? contains = null,
        [Description("Optional: only sessions of this character name")] string? character = null,
        [Description("Return the last N matching lines (default 100, max 500)")] int last = 100)
        => ToolRunner.RunAsync<object>(() =>
        {
            EnsureFolder(logs);
            var wanted = categories?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(c => c.ToLowerInvariant()).ToHashSet();
            var lines = GameLines(logs, file, hours, character)
                .Where(l => wanted is null || wanted.Count == 0 || wanted.Contains(l.Line.Category ?? "other"))
                .Where(l => contains is null || l.Line.Text.Contains(contains, StringComparison.OrdinalIgnoreCase))
                .OrderBy(l => l.Line.Time)
                .ToList();
            var take = Math.Clamp(last, 1, 500);
            return Task.FromResult<object?>(new
            {
                matching_lines = lines.Count,
                returned = Math.Min(take, lines.Count),
                lines = lines.TakeLast(take).Select(l => new
                {
                    time = l.Line.Time,
                    category = l.Line.Category,
                    text = l.Line.Text,
                    listener = l.Listener
                }).ToList()
            });
        });

    [McpServerTool(Name = "eve_logs_gamelog_summary"), Description("Session analytics from game logs: bounty ISK earned (and ISK/hour), damage dealt and taken (totals, hits/misses, by target/attacker, hit quality), ore mined by type, and notable warnings. For one file, or all sessions in the last N hours.")]
    public static Task<string> SummarizeGamelog(
        EveLogService logs,
        [Description("Optional: a gamelog file name. Omit to summarize recent sessions.")] string? file = null,
        [Description("Without file: how many hours back (default 24)")] double hours = 24,
        [Description("Optional: only sessions of this character name")] string? character = null)
        => ToolRunner.RunAsync<object>(() =>
        {
            EnsureFolder(logs);
            var lines = GameLines(logs, file, hours, character).ToList();
            var s = GamelogAnalyzer.Analyze(lines.Select(l => l.Line));
            var span = s.From is { } a && s.To is { } b ? (b - a).TotalHours : 0;
            return Task.FromResult<object?>(new
            {
                characters = lines.Select(l => l.Listener).OfType<string>().Distinct().ToList(),
                sessions = lines.Select(l => l.File).Distinct().Count(),
                from = s.From,
                to = s.To,
                hours_covered = Math.Round(span, 2),
                lines = s.Lines,
                categories = s.Categories,
                bounty = new
                {
                    isk = s.BountyIsk,
                    events = s.BountyEvents,
                    isk_per_hour = span > 0.1 ? Math.Round(s.BountyIsk / span) : (double?)null,
                    note = "Bounty lines show what is added to the next payout (paid every 20 min); ESS/tax may reduce it."
                },
                damage_dealt = s.DamageDealt,
                damage_taken = s.DamageTaken,
                mined_units = s.MinedUnits,
                notable_messages = s.Warnings
            });
        });

    [McpServerTool(Name = "eve_fight_review"), Description("Coaching after a fight or a ratting session, from the game log: who damaged you and which damage types that means (NPC factions recognised by ship names), how well your shots landed (glancing/grazing hits = range or tracking trouble, misses = tracking), damage dealt vs taken, and concrete advice including what to check with eve_fit_stats. Default: the last 2 hours.")]
    public static Task<string> FightReview(
        EveLogService logs, SdeService sdeService,
        [Description("Optional: a gamelog file name. Omit for recent sessions.")] string? file = null,
        [Description("Without file: how many hours back (default 2)")] double hours = 2,
        [Description("Optional: only sessions of this character name")] string? character = null, CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            EnsureFolder(logs);
            var lines = GameLines(logs, file, hours, character).Select(l => l.Line).ToList();
            var s = GamelogAnalyzer.Analyze(lines);
            if (s.DamageDealt.Hits + s.DamageDealt.Misses + s.DamageTaken.Hits == 0)
                return new { note = "No combat in the game log for that period." };
            var sde = File.Exists(sdeService.ZipPath) ? await sdeService.GetAsync(ct) : null;
            var r = Computer.FightCoach.Analyze(s, sde);
            return new
            {
                from = s.From,
                to = s.To,
                damage_taken = s.DamageTaken.Total,
                damage_dealt = s.DamageDealt.Total,
                incoming_by_faction = r.IncomingByFaction.Select(f => new { faction = f.Faction, damage = f.Damage, share_pct = f.Share, deals = Computer.FightCoach.DamageOf(f.Faction) }).ToList(),
                top_attackers = s.DamageTaken.ByCounterparty,
                your_hit_quality = s.DamageDealt.HitQuality,
                weak_hits_pct = r.WeakHitShare,
                miss_pct = r.MissShare,
                advice = r.Advice
            };
        });

    [McpServerTool(Name = "eve_logs_chat"), Description("Read a chat log: Local, Corp, Fleet, private convos or any joined channel. Give a channel name to read its most recent session, or a file name from eve_logs_list. Local chat shows who spoke in system (it does not list everyone present).")]
    public static Task<string> ReadChat(
        EveLogService logs,
        [Description("Channel name (e.g. 'Local', 'Corp') — reads its most recent log. Ignored when file is given.")] string? channel = null,
        [Description("Optional: a chat log file name from eve_logs_list")] string? file = null,
        [Description("Optional: only messages from this speaker")] string? speaker = null,
        [Description("Optional: only messages containing this text (case-insensitive)")] string? contains = null,
        [Description("Return the last N messages (default 100, max 500)")] int last = 100)
        => ToolRunner.RunAsync<object>(() =>
        {
            EnsureFolder(logs);
            FileInfo target;
            if (!string.IsNullOrWhiteSpace(file))
                target = logs.Resolve(LogKind.Chat, file);
            else if (!string.IsNullOrWhiteSpace(channel))
            {
                var match = logs.ListFiles([LogKind.Chat], 1000)
                    .FirstOrDefault(f => string.Equals(f.Channel, channel.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"No chat log for channel '{channel}'.", nameof(channel));
                target = logs.Resolve(LogKind.Chat, match.File);
            }
            else
                throw new ArgumentException("Give a channel name or a file name.");

            var info = logs.Describe(target, LogKind.Chat);
            var messages = logs.ReadEntries(target, LogKind.Chat)
                .Where(m => speaker is null || string.Equals(m.Speaker, speaker.Trim(), StringComparison.OrdinalIgnoreCase))
                .Where(m => contains is null || m.Text.Contains(contains, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var take = Math.Clamp(last, 1, 500);
            return Task.FromResult<object?>(new
            {
                file = info.File,
                channel = info.Channel,
                listener = info.Listener,
                session_started = info.SessionStarted,
                matching_messages = messages.Count,
                speakers = messages.Where(m => m.Speaker is not null && m.Speaker != "EVE System")
                    .GroupBy(m => m.Speaker!).ToDictionary(g => g.Key, g => g.Count()),
                messages = messages.TakeLast(take).Select(m => new { time = m.Time, speaker = m.Speaker, text = m.Text }).ToList()
            });
        });

    [McpServerTool(Name = "eve_logs_market_export"), Description("Summarize a market export file (created in game with the market window's Export button): best sell/buy with jumps from where you exported, spread, depth, and the top orders. Free and instant — no ESI calls. Omit file for the newest export.")]
    public static Task<string> ReadMarketExport(
        EveLogService logs,
        [Description("Optional: a market export file name from eve_logs_list (kind 'market'). Omit for the newest.")] string? file = null,
        [Description("Top orders to list per side (default 10, max 50)")] int top = 10)
        => ToolRunner.RunAsync<object>(() =>
        {
            EnsureFolder(logs);
            var name = file ?? logs.ListFiles([LogKind.Market], 1).FirstOrDefault()?.File
                ?? throw new ArgumentException("No market exports yet. In game: open an item's market details and press Export to File.");
            var target = logs.Resolve(LogKind.Market, name);
            var info = logs.Describe(target, LogKind.Market);
            var rows = logs.ReadMarketExport(target);
            var n = Math.Clamp(top, 1, 50);
            var sells = rows.Where(r => !r.IsBuy).OrderBy(r => r.Price).ToList();
            var buys = rows.Where(r => r.IsBuy).OrderByDescending(r => r.Price).ToList();

            object Side(List<MarketExportRow> side) => new
            {
                orders = side.Count,
                total_volume = side.Sum(r => r.VolumeRemaining),
                best_price = Format.IskAmount(side.FirstOrDefault()?.Price),
                top = side.Take(n).Select(r => new
                {
                    price = Format.IskAmount(r.Price),
                    volume = r.VolumeRemaining,
                    min_volume = r.MinVolume > 1 ? r.MinVolume : (long?)null,
                    jumps = r.Jumps,
                    station_id = r.StationId,
                    system_id = r.SystemId
                }).ToList()
            };

            var spread = sells.Count > 0 && buys.Count > 0 ? (1 - buys[0].Price / sells[0].Price) * 100 : double.NaN;
            return Task.FromResult<object?>(new
            {
                file = info.File,
                market = info.Channel,
                exported = info.SessionStarted,
                type_id = rows.FirstOrDefault()?.TypeId,
                spread_pct = double.IsFinite(spread) ? Math.Round(spread, 2) : (double?)null,
                sell = Side(sells),
                buy = Side(buys)
            });
        });

    // ---- helpers ----

    internal sealed record SourcedLine(LogLine Line, string File, string? Listener);

    internal static IEnumerable<SourcedLine> GameLines(EveLogService logs, string? file, double hours, string? character)
    {
        IEnumerable<LogFileInfo> files;
        DateTime? cutoff = null;
        if (!string.IsNullOrWhiteSpace(file))
            files = [logs.Describe(logs.Resolve(LogKind.Game, file), LogKind.Game)];
        else
        {
            if (hours <= 0)
                throw new ArgumentException("hours must be positive.", nameof(hours));
            cutoff = DateTime.UtcNow.AddHours(-Math.Min(hours, 24 * 90));
            files = logs.ListFiles([LogKind.Game], 1000).Where(f => f.LastWriteUtc >= cutoff);
        }

        if (!string.IsNullOrWhiteSpace(character))
            files = files.Where(f => string.Equals(f.Listener, character.Trim(), StringComparison.OrdinalIgnoreCase));

        // Keep file order deterministic when event times tie
        foreach (var f in files.OrderBy(f => f.SessionStarted ?? f.LastWriteUtc))
            foreach (var line in logs.ReadEntries(logs.Resolve(LogKind.Game, f.File), LogKind.Game))
                if (cutoff is null || line.Time >= cutoff)
                    yield return new SourcedLine(line, f.File, f.Listener);
    }

    private static IEnumerable<LogKind> ParseKinds(string kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "all" or null or "" => Enum.GetValues<LogKind>(),
        "game" => [LogKind.Game],
        "chat" => [LogKind.Chat],
        "market" => [LogKind.Market],
        "fleet" => [LogKind.Fleet],
        _ => throw new ArgumentException("kind must be 'all', 'game', 'chat', 'market' or 'fleet'.", nameof(kind))
    };

    internal static void EnsureFolder(EveLogService logs)
    {
        if (!logs.Exists)
            throw new ArgumentException($"EVE log folder not found at '{logs.Root}'. Set EveLogs__Path to the folder that contains Gamelogs and Chatlogs.");
    }
}
