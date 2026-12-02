using System.Text;
using System.Text.Json;
using EveBoardComputer.Logs;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Logs;

/// <summary>Log tools against a temporary folder laid out like Documents\EVE\logs.</summary>
public sealed class LogToolsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "eve-logs-test-" + Guid.NewGuid().ToString("N"));
    private readonly EveLogService _logs;

    public LogToolsTests()
    {
        foreach (var dir in new[] { "Gamelogs", "Chatlogs", "Marketlogs", "Fleetlogs" })
            Directory.CreateDirectory(Path.Combine(_root, dir));
        _logs = new EveLogService(new EveLogOptions { Path = _root });
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Now(int minutesAgo = 0) => DateTime.UtcNow.AddMinutes(-minutesAgo).ToString("yyyy.MM.dd HH:mm:ss");

    private void WriteGamelog(string name, string listener, params string[] lines)
        => WriteSession(name, listener, Now(60), lines);

    private void WriteSession(string name, string listener, string started, params string[] lines)
    {
        var header = $"""
            ------------------------------------------------------------
              Gamelog
              Listener: {listener}
              Session Started: {started}
            ------------------------------------------------------------
            """;
        File.WriteAllText(Path.Combine(_root, "Gamelogs", name), header + "\n" + string.Join("\n", lines) + "\n", new UTF8Encoding(false));
    }

    [Fact]
    public void GameLogReadinessSkipsOtherPilotsAndReportsUnreadableLogs()
    {
        WriteGamelog("20261128_193506_90000002.txt", "Other Pilot");
        Assert.Equal(EveLogService.GameLogState.Waiting, _logs.GameLogReadiness(90000001, "Test Pilot").State);

        const string log = "20261128_193507_90000001.txt";
        WriteGamelog(log, "Test Pilot");
        var (state, lastWrite) = _logs.GameLogReadiness(90000001, "Test Pilot");
        Assert.Equal(EveLogService.GameLogState.Detected, state);
        Assert.NotNull(lastWrite);

        using var locked = File.Open(Path.Combine(_root, "Gamelogs", log), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(EveLogService.GameLogState.Unreadable, _logs.GameLogReadiness(90000001, "Test Pilot").State);
        Assert.Equal(EveLogService.GameLogState.Detected, _logs.GameLogReadiness(90000002, "Other Pilot").State);
    }

    [Fact]
    public void GameLinesSkipsOldUnreadableHeadersAndLogsRemovedAfterEnumeration()
    {
        const string stale = "stale.txt";
        const string first = "a-first.txt";
        const string removed = "b-removed.txt";
        const string last = "c-last.txt";
        string FullPath(string name) => Path.Combine(_root, "Gamelogs", name);
        var started = Now(30);
        foreach (var name in new[] { stale, first, removed, last })
            WriteSession(name, "Pilot", started, $"[ {Now()} ] (info) {name}");
        File.SetLastWriteTimeUtc(FullPath(stale), DateTime.UtcNow.AddDays(-1));

        using var locked = File.Open(FullPath(stale), FileMode.Open, FileAccess.Read, FileShare.None);
        using var lines = _logs.GameLines(file: null, hours: 1, character: "Pilot").GetEnumerator();
        Assert.True(lines.MoveNext());
        Assert.Equal(first, lines.Current.File);
        File.Delete(FullPath(removed));
        Assert.True(lines.MoveNext());
        Assert.Equal(last, lines.Current.File);
        Assert.False(lines.MoveNext());
    }

    [Theory]
    [InlineData(LogKind.Game, "20261128_230322.txt", null)]
    [InlineData(LogKind.Chat, "Local_20261128_230322.txt", null)]
    [InlineData(LogKind.Game, "20261128_230322_90000001.txt", 90000001L)]
    [InlineData(LogKind.Chat, "Local_20261128_230322_90000001.txt", 90000001L)]
    public void DescribeReadsCharacterIdOnlyAfterDateAndTime(LogKind kind, string name, long? expected)
    {
        var folder = kind == LogKind.Game ? "Gamelogs" : "Chatlogs";
        File.WriteAllText(Path.Combine(_root, folder, name), "Listener: Test Pilot");

        var log = _logs.Describe(_logs.Resolve(kind, name), kind);

        Assert.Equal(expected, log.CharacterId);
        Assert.Equal("Test Pilot", log.Listener);
    }

    [Fact]
    public async Task GamelogSummary_ParsesBountiesCombatAndMining()
    {
        WriteGamelog("20261128_193506_90000001.txt", "Test Pilot",
            $"[ {Now(50)} ] (bounty) <font size=12><b><color=0xff00aa00>23,437 ISK</b> added to next bounty payout",
            $"[ {Now(40)} ] (bounty) <font size=12><b><color=0xff00aa00>10,000.50 ISK</b> added to next bounty payout",
            $"[ {Now(30)} ] (combat) <color=0xff00ffff><b>52</b> <color=0x77ffffff><font size=10>to</font> <b><color=0xffffffff>Guristas Despoiler</b><font size=10><color=0x77ffffff> - Light Missile - Hits</font>",
            $"[ {Now(29)} ] (combat) <color=0xff00ffff><b>48</b> <color=0x77ffffff><font size=10>to</font> <b><color=0xffffffff>Guristas Despoiler</b><font size=10><color=0x77ffffff> - Light Missile - Smashes</font>",
            $"[ {Now(28)} ] (combat) <color=0xffcc0000><b>34</b> <color=0x77ffffff><font size=10>from</font> <b><color=0xffffffff>Guristas Despoiler</b><font size=10><color=0x77ffffff> - Glances Off</font>",
            $"[ {Now(27)} ] (combat) Guristas Despoiler misses you completely",
            $"[ {Now(20)} ] (mining) You mined <color=#ff8dc169>1,233</color> units of <color=#ffffffff><font size=12>Veldspar</font>",
            $"[ {Now(10)} ] (notify) Your skill queue has skills that can only be trained when you have Clone State Omega.");

        var result = await LogTools.ReadGamelog(_logs);

        using var doc = JsonDocument.Parse(result);
        var root = Assert.Single(doc.RootElement.GetProperty("sessions").EnumerateArray());
        Assert.Equal(33437.5, root.GetProperty("bounty").GetProperty("isk").GetDouble());
        Assert.Equal(100, root.GetProperty("damage_dealt").GetProperty("Total").GetInt64());
        Assert.Equal(2, root.GetProperty("damage_dealt").GetProperty("Hits").GetInt32());
        Assert.Equal(34, root.GetProperty("damage_taken").GetProperty("Total").GetInt64());
        Assert.Equal(1, root.GetProperty("damage_taken").GetProperty("Misses").GetInt32());
        Assert.Equal(1233, root.GetProperty("mined_units").GetProperty("Veldspar").GetInt64());
        Assert.Equal("Test Pilot", root.GetProperty("pilot").GetString());
        Assert.Contains("Clone State Omega", root.GetProperty("notable_messages")[0].GetString());
    }

    [Fact]
    public async Task OverlappingGamelogs_UseEventTimeForLatestLineAndBountyRate()
    {
        var now = DateTime.UtcNow;
        string At(int minutesAgo) => now.AddMinutes(-minutesAgo).ToString("yyyy.MM.dd HH:mm:ss");
        WriteSession("early.txt", "Pilot", At(80),
            $"[ {At(70)} ] (bounty) 1,000 ISK added",
            $"[ {At(10)} ] (combat) 42 to Latest Target - Hits");
        WriteSession("late.txt", "Pilot", At(50), $"[ {At(30)} ] (combat) 66 from Demo Pilot - Hits");
        WriteSession("alt.txt", "Demo Pilot 2", At(45), $"[ {At(25)} ] (combat) 91 from Demo Pilot - Hits");

        using var latest = JsonDocument.Parse(await LogTools.ReadGamelog(_logs, LogTools.GamelogView.Lines, last: 1));
        Assert.Equal("42 to Latest Target - Hits", latest.RootElement.GetProperty("lines")[0].GetProperty("untrusted_log_text").GetString());
        using var summary = JsonDocument.Parse(await LogTools.ReadGamelog(_logs));
        var sessions = summary.RootElement.GetProperty("sessions").EnumerateArray().ToArray();
        Assert.Equal(["early.txt", "late.txt", "alt.txt"], sessions.Select(session => session.GetProperty("file").GetString()));
        Assert.Equal(1000, sessions[0].GetProperty("bounty").GetProperty("isk_per_hour").GetDouble());
        Assert.Equal([42, 0, 0], sessions.Select(session => session.GetProperty("damage_dealt").GetProperty("Total").GetInt32()));
        Assert.Equal([0, 66, 91], sessions.Select(session => session.GetProperty("damage_taken").GetProperty("Total").GetInt32()));
        Assert.Equal("Demo Pilot 2", sessions[2].GetProperty("pilot").GetString());
    }

    [Fact]
    public async Task NamedGamelog_IgnoresImpossibleDatesInSummary()
    {
        const string file = "invalid-date.txt";
        WriteGamelog(file, "Pilot",
            "[ 2026.02.30 09:00:00 ] (bounty) 9,000 ISK added",
            "[ 2026.03.01 09:00:00 ] (bounty) 1,000 ISK added",
            "[ 2026.03.01 10:00:00 ] (combat) 42 to Target - Hits");

        using var summary = JsonDocument.Parse(await LogTools.ReadGamelog(_logs, file: file));
        var result = Assert.Single(summary.RootElement.GetProperty("sessions").EnumerateArray());
        Assert.Equal(new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc), result.GetProperty("from").GetDateTime());
        Assert.Equal(2, result.GetProperty("lines").GetInt32());
        Assert.Equal(42, result.GetProperty("damage_dealt").GetProperty("Total").GetInt64());
        Assert.Equal(1000, result.GetProperty("bounty").GetProperty("isk_per_hour").GetDouble());
    }

    [Fact]
    public async Task Gamelog_FiltersByCategoryAndStripsTags()
    {
        WriteGamelog("20261128_193506_90000001.txt", "Test Pilot",
            $"[ {Now(5)} ] (info) Jumping from Amarr to Sarum Prime",
            $"[ {Now(4)} ] (bounty) <b>5,000 ISK</b> added to next bounty payout");

        var result = await LogTools.ReadGamelog(_logs, LogTools.GamelogView.Lines, categories: "bounty");

        Assert.Contains("5,000 ISK added", result);
        Assert.DoesNotContain("Sarum", result);
        Assert.DoesNotContain("<b>", result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GamelogLineCursorKeepsOriginalWindowAfterAppend(bool namedFile)
    {
        const string file = "active.txt";
        var time = Now(1);
        WriteGamelog(file, "Pilot", $"[ {Now(2)} ] (info) Oldest", $"[ {time} ] (info) Newest");
        Task<string> Read(string? cursor = null) => LogTools.ReadGamelog(_logs, LogTools.GamelogView.Lines,
            file: namedFile ? file : null, last: 2, limit: 1, cursor: cursor);

        using var first = JsonDocument.Parse(await Read());
        Assert.Equal("Newest", first.RootElement.GetProperty("lines")[0].GetProperty("untrusted_log_text").GetString());
        File.AppendAllText(Path.Combine(_root, "Gamelogs", file), $"[ {time} ] (info) Appended\n");
        WriteGamelog("later.txt", "Pilot", $"[ {Now()} ] (info) New file");

        using var second = JsonDocument.Parse(await Read(first.RootElement.GetProperty("next_cursor").GetString()));
        Assert.Equal("Oldest", second.RootElement.GetProperty("lines")[0].GetProperty("untrusted_log_text").GetString());
        Assert.Equal(2, second.RootElement.GetProperty("matching_lines").GetInt32());
        Assert.False(second.RootElement.TryGetProperty("next_cursor", out _));
        using var fresh = JsonDocument.Parse(await Read());
        Assert.Equal(namedFile ? "Appended" : "New file", fresh.RootElement.GetProperty("lines")[0].GetProperty("untrusted_log_text").GetString());
    }

    [Fact]
    public async Task Gamelog_PagesAnOversizedLineAndBindsCursorToViewAndFilters()
    {
        const string file = "long.txt";
        var text = string.Concat(Enumerable.Repeat("↔😀", 1500));
        var at = Now(4);
        WriteGamelog(file, "Pilot", $"[ {at} ] (info) second", $"[ {at} ] (info) {text}");
        Task<string> Read(string? cursor = null) => LogTools.ReadGamelog(_logs, LogTools.GamelogView.Lines, file, limit: 1, cursor: cursor);
        var assembled = new StringBuilder();
        string? next = null;
        int returned;
        do
        {
            var output = await Read(next);
            Assert.InRange(ToolOutput.ByteCount(output), 1, ToolOutput.ByteBudget);
            using var page = JsonDocument.Parse(output);
            var row = page.RootElement;
            Assert.True(row.GetProperty("untrusted").GetBoolean());
            Assert.Equal(assembled.Length, row.GetProperty("fragment_offset").GetInt32());
            assembled.Append(row.GetProperty("fragment").GetString());
            next = row.GetProperty("next_cursor").GetString();
            returned = row.GetProperty("returned").GetInt32();
        }
        while (returned == 0);
        using var line = JsonDocument.Parse(assembled.ToString());
        Assert.Equal(text, line.RootElement[0].GetProperty("untrusted_log_text").GetString());
        Assert.Contains("cursor", await LogTools.ReadGamelog(_logs, file: file, cursor: next));
        using var second = JsonDocument.Parse(await Read(next));
        Assert.Equal("second", second.RootElement.GetProperty("lines")[0].GetProperty("untrusted_log_text").GetString());
        Assert.Contains("view=lines", await LogTools.ReadGamelog(_logs, file: file, categories: "info"));
    }

    // Real chat logs start each line with a literal U+FEFF
    private const char Bom = '﻿';

    [Theory]
    [InlineData(null, 1000)]
    [InlineData(25, 25)]
    public async Task LogMessagesPageBackwardWithEachPageInChronologicalOrder(int? last, int total)
    {
        var at = Now(5);
        var messages = Enumerable.Range(1, 1_000).Select(i => $"Message {i}").ToArray();
        WriteGamelog("combat.txt", "Pilot", messages.Select(text => $"[ {at} ] (info) {text}").ToArray());
        WriteLocal("Local_20261128_193506_90000001.txt", messages);

        await Check("lines", "untrusted_log_text", cursor => LogTools.ReadGamelog(_logs, LogTools.GamelogView.Lines,
            file: "combat.txt", last: last, cursor: cursor));
        await Check("messages", "untrusted_chat_text", cursor => LogTools.ReadChat(_logs, "Local", last: last, cursor: cursor));

        async Task Check(string table, string column, Func<string?, Task<string>> read)
        {
            using var first = JsonDocument.Parse(await read(null));
            var page = first.RootElement;
            Assert.Equal(total, page.GetProperty("total").GetInt32());
            Assert.Equal(messages[980..], page.GetProperty(table).EnumerateArray().Select(row => row.GetProperty(column).GetString()));
            using var next = JsonDocument.Parse(await read(page.GetProperty("next_cursor").GetString()));
            Assert.Equal(messages[Math.Max(960, 1_000 - total)..980],
                next.RootElement.GetProperty(table).EnumerateArray().Select(row => row.GetProperty(column).GetString()));
        }
    }

    [Fact]
    public async Task ChatCursorRejectsANewerLocalSessionAndChangesToTheSelectedFile()
    {
        const string firstFile = "Local_20261128_193506_90000001.txt";
        WriteLocal(firstFile, ["Earlier", "Latest"]);
        using var first = JsonDocument.Parse(await LogTools.ReadChat(_logs, "Local", limit: 1));
        var cursor = first.RootElement.GetProperty("next_cursor").GetString();
        var secondFile = WriteLocal("Local_20261128_203506_90000001.txt", ["Newer", "Newest"]);
        File.SetLastWriteTimeUtc(secondFile, DateTime.UtcNow.AddMinutes(1));
        Assert.Contains("cursor", await LogTools.ReadChat(_logs, "Local", cursor: cursor));

        using var named = JsonDocument.Parse(await LogTools.ReadChat(_logs, file: firstFile, limit: 1));
        var namedCursor = named.RootElement.GetProperty("next_cursor").GetString();
        using var next = JsonDocument.Parse(await LogTools.ReadChat(_logs, file: firstFile, cursor: namedCursor));
        Assert.Equal("Earlier", next.RootElement.GetProperty("messages")[0].GetProperty("untrusted_chat_text").GetString());
        WriteLocal(firstFile, ["Earlier", "Latest", "Appended"]);
        Assert.Contains("cursor", await LogTools.ReadChat(_logs, file: firstFile, cursor: namedCursor));
    }

    private string WriteLocal(string file, IEnumerable<string> messages)
    {
        var target = Path.Combine(_root, "Chatlogs", file);
        var at = Now(5);
        File.WriteAllLines(target, new[] { "Channel Name: Local", "Listener: Test Pilot" }
            .Concat(messages.Select(message => $"{Bom}[ {at} ] Demo Pilot > {message}")), Encoding.Unicode);
        return target;
    }

    [Fact]
    public async Task Chat_ReadsUtf16LocalByChannelName()
    {
        var text = $"""


                    ---------------------------------------------------------------

                      Channel ID:      local
                      Channel Name:    Local
                      Listener:        Test Pilot
                      Session started: {Now(60)}
                    ---------------------------------------------------------------

            {Bom}[ {Now(50)} ] EVE System > Channel changed to Local : Amarr
            {Bom}[ {Now(40)} ] Demo Pilot > best price HyperNet offer: Rattlesnake 18/48
            {Bom}[ {Now(30)} ] Some Pilot > o7
            """;
        File.WriteAllText(Path.Combine(_root, "Chatlogs", "Local_20261128_193506_90000001.txt"), text, Encoding.Unicode);

        var result = await LogTools.ReadChat(_logs, "local");

        using var doc = JsonDocument.Parse(result);
        var root = doc.RootElement;
        Assert.Equal("Local", root.GetProperty("channel").GetString());
        Assert.Equal(3, root.GetProperty("matching_messages").GetInt32());
        Assert.Equal("Demo Pilot", root.GetProperty("messages")[1].GetProperty("speaker").GetString());
        using var counts = JsonDocument.Parse(await LogTools.ReadChat(_logs, "local", detail: "/speakers", limit: 1));
        var first = counts.RootElement.GetProperty("speakers");
        Assert.Equal(1, first.GetProperty("Demo Pilot").GetInt32());
        var cursor = counts.RootElement.GetProperty("next_cursor").GetString();
        using var next = JsonDocument.Parse(await LogTools.ReadChat(_logs, "local", detail: "/speakers", cursor: cursor));
        var rest = next.RootElement.GetProperty("speakers");
        Assert.Equal(1, rest.GetProperty("Some Pilot").GetInt32());
        Assert.False(rest.TryGetProperty("EVE System", out _));
    }

    [Fact]
    public async Task MarketExport_SummarizesNewestExport()
    {
        const string csv = """
            price,volRemaining,typeID,range,orderID,volEntered,minVolume,bid,issueDate,duration,stationID,regionID,solarSystemID,jumps,
            4.5,1000.0,34,32767,1,1000,1,False,2026-11-28 10:00:00.000,90,60003760,10000002,30000142,0,
            4.0,500.0,34,32767,2,500,1,False,2026-11-28 10:00:00.000,90,60003760,10000002,30000142,0,
            3.0,2000.0,34,-1,3,2000,1,True,2026-11-28 10:00:00.000,90,60003760,10000002,30000142,0,
            """;
        File.WriteAllText(Path.Combine(_root, "Marketlogs", "The Forge-Tritanium-2026.11.28 193506.txt"), csv);

        var result = await LogTools.ReadMarketExport(_logs, limit: 10);

        using var doc = JsonDocument.Parse(result);
        var root = doc.RootElement;
        Assert.Equal("The Forge / Tritanium", root.GetProperty("market").GetString());
        Assert.Equal(4.0, root.GetProperty("sell").GetProperty("best_price").GetDouble());
        Assert.Equal(3.0, root.GetProperty("buy").GetProperty("best_price").GetDouble());
        Assert.Equal(25.0, root.GetProperty("spread_pct").GetDouble());
    }

    [Fact]
    public async Task MarketCursorRejectsANewerExportForAnotherItem()
    {
        const string firstFile = "The Forge-Tritanium-2026.11.28 193506.txt";
        WriteExport(firstFile, 34);
        using var first = JsonDocument.Parse(await LogTools.ReadMarketExport(_logs, limit: 1));
        Assert.Equal(34, first.RootElement.GetProperty("type_id").GetInt64());
        var cursor = first.RootElement.GetProperty("next_cursor").GetString();
        var secondFile = WriteExport("The Forge-Pyerite-2026.11.28 203506.txt", 35);
        File.SetLastWriteTimeUtc(secondFile, DateTime.UtcNow.AddMinutes(1));
        Assert.Contains("cursor", await LogTools.ReadMarketExport(_logs, cursor: cursor));
        using var fresh = JsonDocument.Parse(await LogTools.ReadMarketExport(_logs, limit: 1));
        Assert.Equal(35, fresh.RootElement.GetProperty("type_id").GetInt64());

        string WriteExport(string file, int typeId)
        {
            var target = Path.Combine(_root, "Marketlogs", file);
            File.WriteAllText(target, $"""
                price,volRemaining,typeID,range,minVolume,bid,stationID,solarSystemID,jumps,
                4,500.0,{typeId},32767,1,False,60003760,30000142,0,
                5,500.0,{typeId},32767,1,False,60003760,30000142,0,
                """);
            return target;
        }
    }

    [Fact]
    public async Task MarketExport_SkipsMalformedRows()
    {
        const string csv = """
            price,volRemaining,typeID,range,minVolume,bid,stationID,solarSystemID,jumps,
            4,500.0,34,32767,1,False,60003760,30000142,0,
            3,500.0,34,-1,1,True,60003760,30000142,0,
            1,500.0,34,-1,1,False,60003760,
            1,500.0,34,-1,1,Sell,60003760,30000142,0,
            0,500.0,34,-1,1,False,60003760,30000142,0,
            NaN,500.0,34,-1,1,False,60003760,30000142,0,
            Infinity,500.0,34,-1,1,False,60003760,30000142,0,
            """;
        File.WriteAllText(Path.Combine(_root, "Marketlogs", "test.txt"), csv);

        using var summary = JsonDocument.Parse(await LogTools.ReadMarketExport(_logs, "test.txt"));
        Assert.Equal(1, summary.RootElement.GetProperty("sell").GetProperty("orders").GetInt32());
        Assert.Equal(1, summary.RootElement.GetProperty("buy").GetProperty("orders").GetInt32());
        Assert.Equal(25, summary.RootElement.GetProperty("spread_pct").GetDouble());
    }

    [Theory]
    [InlineData("..\\secret.txt")]
    [InlineData("../secret.txt")]
    [InlineData("C:\\Windows\\win.ini")]
    public async Task FileNames_CannotEscapeLogFolder(string name)
    {
        var result = await LogTools.ReadGamelog(_logs, file: name);

        Assert.StartsWith("Invalid parameter", result);
    }

    [Fact]
    public async Task List_ReportsListenerAndChannel()
    {
        WriteGamelog("20261128_193506_90000001.txt", "Test Pilot", $"[ {Now(1)} ] (info) hi");

        var result = await LogTools.ListLogs(_logs, "game", 20);

        Assert.Contains("Test Pilot", result);
        Assert.Contains("\"kind\":\"game\"", result);
    }

    [Fact]
    public async Task MissingFolder_ReturnsHelpfulMessage()
    {
        var missing = new EveLogService(new EveLogOptions { Path = Path.Combine(_root, "nope") });

        var result = await LogTools.ListLogs(missing, "all", 20);

        Assert.Contains("EveLogs__Path", result);
    }

    [Theory]
    [InlineData("23,437 ISK added", 23437)]
    [InlineData("10,000.50 ISK", 10000.5)]
    [InlineData("1.234.567,89 ISK", 1234567.89)]
    [InlineData("1 234 ISK", 1234)]
    public void TryParseIsk_HandlesSeparators(string text, double expected)
    {
        Assert.True(GamelogAnalyzer.TryParseIsk(text, out var isk));
        Assert.Equal(expected, isk, 2);
    }
}
