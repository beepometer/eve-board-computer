using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Logs;
using Microsoft.Extensions.Caching.Memory;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Lists the EVE client's local log files and reads game and chat logs.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly, OpenWorld = false)]
public static class LogTools
{
    [McpServerTool(Name = "eve_logs_list"), Description("List local game, chat, market-export and fleet files, newest first.")]
    public static Task<string> ListLogs(
        EveLogService logs,
        [Description("all | game | chat | market | fleet")] string kind = "all",
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(() =>
        {
            EnsureFolder(logs);
            var page = new ReferencePage(new { tool = "eve_logs_list", kind }, limit, cursor, ct);
            var rows = logs.FindFiles(ParseKinds(kind)).Select(file => new Lazy<LogFileInfo>(() => logs.Describe(file))).ToArray();
            return Task.FromResult<object?>(page.Rows(rows, field: "files", untrusted: true,
                project: entries => entries.Select(entry =>
                {
                    var file = entry.Value;
                    return new
                    {
                        file = file.File,
                        kind = file.Kind.ToString().ToLowerInvariant(),
                        listener = file.Listener,
                        channel = file.Channel,
                        session_started = file.SessionStarted,
                        last_write = file.LastWriteUtc,
                        size_kb = Math.Round(file.SizeBytes / 1024.0, 1)
                    };
                }).ToArray()));
        }, cancellationToken: ct);

    [JsonConverter(typeof(JsonStringEnumConverter<GamelogView>))]
    public enum GamelogView
    {
        [JsonStringEnumMemberName("summary")] Summary,
        [JsonStringEnumMemberName("lines")] Lines
    }

    [McpServerTool(Name = "eve_logs_gamelog"), Description("Summarize game logs by session and pilot, or read filtered log lines.")]
    public static Task<string> ReadGamelog(
        EveLogService logs,
        [Description("summary | lines")] GamelogView view = GamelogView.Summary,
        [Description("Game-log file from eve_logs_list.")] string? file = null,
        [Description("Hours to read without a file (max 2160).")] double hours = 24,
        [Description("Pilot name.")] string? character = null,
        [Description("Lines only. Comma-separated categories.")] string? categories = null,
        [Description("Lines only. Case-insensitive text filter.")] string? contains = null,
        [Description("Lines only. Keep the latest N matches (max 500).")] int? last = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(() =>
        {
            if (!Enum.IsDefined(view))
                throw new ArgumentException("Use summary or lines.", nameof(view));
            if (view == GamelogView.Summary && (categories is not null || contains is not null || last is not null))
                throw new ArgumentException("categories, contains and last require view=lines.");
            if (last is < 1 or > 500)
                throw new ArgumentException("last must be between 1 and 500.", nameof(last));
            EnsureFolder(logs);

            var scope = new { tool = "eve_logs_gamelog", view, file, hours, character, categories, contains, last };
            var sourceLimit = string.IsNullOrWhiteSpace(file) ? (int?)EveLogService.GameFileScanLimit : null;
            if (view == GamelogView.Summary)
            {
                var page = new ReferencePage(scope, limit, cursor, ct);
                var sessions = logs.GameLines(file, hours, character)
                    .GroupBy(line => (line.File, line.Listener)).Select(SummarizeSession).ToArray();
                return Task.FromResult<object?>(page.Rows(sessions, new { source_file_limit = sourceLimit },
                    defaultLimit: 5, untrusted: true, field: "sessions"));
            }

            var wanted = categories?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            const int snapshotLimit = 32;
            var snapshots = GameSnapshots.GetValue(logs, _ => new MemoryCache(new MemoryCacheOptions { SizeLimit = snapshotLimit }));
            var separator = cursor?.IndexOf('.') ?? -1;
            if (cursor is not null && separator != 32) throw ToolOutput.InvalidCursor();
            var snapshotId = cursor is null ? Guid.NewGuid().ToString("N") : cursor[..separator];
            var linePage = new ReferencePage(scope, limit, cursor, ct, cursorPrefix: snapshotId);
            var matches = new List<EveLogService.SourcedLine>();
            GameLogSnapshot? initialSnapshot = null;
            if (cursor is null)
            {
                var files = logs.GameSources(file, hours, character, out var cutoff);
                var bounds = new List<GameLogBound>();
                // Pin the number of matches per file in read order, including timestamp ties.
                foreach (var source in files)
                {
                    var before = matches.Count;
                    matches.AddRange(ReadMatches(source, cutoff));
                    if (matches.Count > before) bounds.Add(new(source, matches.Count - before));
                }
                initialSnapshot = new(cutoff, bounds);
            }
            else
            {
                if (!snapshots.TryGetValue<GameLogSnapshot>(snapshotId, out var snapshot) || snapshot is null)
                    throw ToolOutput.InvalidCursor();
                foreach (var bound in snapshot.Bounds)
                {
                    var before = matches.Count;
                    matches.AddRange(ReadMatches(bound.File, snapshot.Cutoff).Take(bound.Count));
                    if (matches.Count - before != bound.Count) throw ToolOutput.InvalidCursor();
                }
            }
            var selected = matches.OrderBy(l => l.Line.Time).Reverse().Take(last ?? matches.Count);
            var rows = selected.Select(l => new
            {
                time = l.Line.Time,
                category = l.Line.Category,
                untrusted_log_text = l.Line.Text,
                file = l.File,
                listener = l.Listener
            }).ToArray();
            var result = linePage.Rows(rows, new { matching_lines = matches.Count, source_file_limit = sourceLimit },
                untrusted: true, field: "lines", project: slice => slice.Reverse().ToArray());
            if (initialSnapshot is not null)
            {
                using var json = JsonDocument.Parse(result.Json);
                if (json.RootElement.TryGetProperty("next_cursor", out _))
                {
                    lock (snapshots)
                    {
                        if (snapshots.Count >= snapshotLimit) snapshots.Compact(0.25);
                        snapshots.Set(snapshotId, initialSnapshot, new MemoryCacheEntryOptions
                        {
                            Size = 1, SlidingExpiration = TimeSpan.FromMinutes(5)
                        });
                    }
                }
            }
            return Task.FromResult<object?>(result);

            IEnumerable<EveLogService.SourcedLine> ReadMatches(LogFileInfo source, DateTime? cutoff)
                => logs.GameLines(source, cutoff)
                    .Where(l => wanted is null || wanted.Count == 0 || wanted.Contains(l.Line.Category ?? "other"))
                    .Where(l => contains is null || l.Line.Text.Contains(contains, StringComparison.OrdinalIgnoreCase));
        }, cancellationToken: ct);

    private static readonly ConditionalWeakTable<EveLogService, MemoryCache> GameSnapshots = new();
    private sealed record GameLogBound(LogFileInfo File, int Count);
    private sealed record GameLogSnapshot(DateTime? Cutoff, List<GameLogBound> Bounds);

    private static object SummarizeSession(IGrouping<(string File, string? Listener), EveLogService.SourcedLine> lines)
    {
        var s = GamelogAnalyzer.Analyze(lines.Select(l => l.Line));
        var span = s.From is { } a && s.To is { } b ? (b - a).TotalHours : 0;
        return new
        {
            file = lines.Key.File,
            pilot = lines.Key.Listener,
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
        };
    }

    [McpServerTool(Name = "eve_logs_chat"), Description("Read a local chat file or the newest session for a channel.")]
    public static Task<string> ReadChat(
        EveLogService logs,
        [Description("Channel name. Used when file is omitted.")] string? channel = null,
        [Description("Chat file from eve_logs_list.")] string? file = null,
        [Description("Speaker name.")] string? speaker = null,
        [Description("Case-insensitive text filter.")] string? contains = null,
        [Description("Keep the latest N matches (max 500).")] int? last = null,
        [Description("Use /speakers for counts by speaker.")] string? detail = null,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(() =>
        {
            if (detail is not (null or "/speakers"))
                throw new ArgumentException("Use /speakers for counts by speaker.", nameof(detail));
            if (last is < 1 or > 500 || last is not null && detail is not null)
                throw new ArgumentException("last must be between 1 and 500 and applies only to messages.", nameof(last));
            EnsureFolder(logs);
            const int channelScanLimit = 1000;
            FileInfo target;
            if (!string.IsNullOrWhiteSpace(file))
                target = logs.Resolve(LogKind.Chat, file);
            else if (!string.IsNullOrWhiteSpace(channel))
            {
                var match = logs.ListFiles([LogKind.Chat], channelScanLimit)
                    .FirstOrDefault(f => string.Equals(f.Channel, channel.Trim(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"No chat log for channel '{channel}' among the latest {channelScanLimit} files.", nameof(channel));
                target = logs.Resolve(LogKind.Chat, match.File);
            }
            else
                throw new ArgumentException("Give a channel name or a file name.");

            var page = new ReferencePage(new { tool = "eve_logs_chat", channel, file, speaker, contains, last, detail,
                target.FullName, target.Length, target.LastWriteTimeUtc }, limit, cursor, ct);
            var info = logs.Describe(target, LogKind.Chat);
            var messages = logs.ReadEntries(target, LogKind.Chat)
                .Where(m => speaker is null || string.Equals(m.Speaker, speaker.Trim(), StringComparison.OrdinalIgnoreCase))
                .Where(m => contains is null || m.Text.Contains(contains, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var speakers = messages.Where(m => m.Speaker is not null && m.Speaker != "EVE System")
                .GroupBy(m => m.Speaker!).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .ToArray();
            var summary = new
            {
                file = info.File,
                channel = info.Channel is { } title ? ToolOutput.Excerpt(title, 150) : null,
                listener = info.Listener is { } listener ? ToolOutput.Excerpt(listener, 100) : null,
                session_started = info.SessionStarted,
                matching_messages = messages.Count,
                source_file_limit = string.IsNullOrWhiteSpace(file) ? (int?)channelScanLimit : null,
                detail_fields = new Dictionary<string, int> { ["/speakers"] = speakers.Length }
            };
            if (detail == "/speakers")
                return Task.FromResult<object?>(page.Rows(speakers, summary, untrusted: true, field: "speakers",
                    project: groups => groups.ToDictionary(g => g.Key, g => g.Count())));

            var rows = messages.OrderBy(m => m.Time).Reverse().Take(last ?? messages.Count)
                .Select(m => new { time = m.Time, speaker = m.Speaker, untrusted_chat_text = m.Text }).ToArray();
            return Task.FromResult<object?>(page.Rows(rows, summary, untrusted: true, field: "messages",
                project: slice => slice.Reverse().ToArray()));
        }, cancellationToken: ct);

    // ---- helpers ----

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
