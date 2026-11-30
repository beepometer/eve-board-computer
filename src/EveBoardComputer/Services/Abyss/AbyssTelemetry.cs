using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Services.Abyss;

internal sealed record AbyssObservedRoom(string Id, DateTimeOffset CapturedAt, int Position, double Seconds,
    AbyssMember[] Members, string Source);
internal sealed record AbyssTelemetryRun(string Id, DateTimeOffset CapturedAt, string Trace, int Tier, string Weather,
    int? Roll, double Seconds, bool Success, AbyssObservedRoom[] Rooms);
internal sealed record AbyssTelemetrySnapshot(DateTimeOffset FetchedAt, string Status, AbyssTelemetryRun[] Runs,
    bool EliteDramiel = false);

/// <summary>Bounded public reads. Only normalized NPC counts and scope are cached.</summary>
public sealed class AbyssTelemetry(HttpClient http, ComputerOptions options, ILogger<AbyssTelemetry> logger)
{
    public const string Credit = "Abyssal.Space (ShiVAs)";
    public const string Url = "https://abyssal.space/";
    public const string QsnaUrl = "https://www.qsna.eu/api/eve/custom/abyss/stats";
    private static readonly string[] WeatherOrder = ["dark", "electrical", "exotic", "firestorm", "gamma"];
    private readonly SemaphoreSlim _refresh = new(1);

    internal async Task<AbyssTelemetrySnapshot> LookupAsync(int tier, string weather, string trace, SdeLite sde, CancellationToken ct)
    {
        var path = Path.Combine(options.Folder, "abyss-telemetry", $"{tier}-{weather}-{trace}-{sde.Build}.json");
        await _refresh.WaitAsync(ct);
        try
        {
            var cached = AbyssHistory.Read<AbyssTelemetrySnapshot>(path).FirstOrDefault();
            var now = DateTimeOffset.UtcNow;
            if (cached is not null && now - cached.FetchedAt <
                (cached.Status == "fresh" ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1)))
                return cached with { Status = cached.Status == "fresh" ? "cached" : cached.Status };

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                var token = timeout.Token;
                var mask = 1 << tier | 1 << (8 + Array.IndexOf(WeatherOrder, weather)) | (trace switch
                {
                    "cruiser" => 1 << 16,
                    "destroyer" => 1 << 17,
                    _ => 1 << 18
                });
                using var listing = await GetAsync($"{Url}api/runs/25/1/{mask}", token);
                var ids = listing.RootElement.GetProperty("runs").EnumerateArray()
                    .Where(row => IsExpected(row, tier, weather, trace) && Number(row, "runDurationSeconds") > 0)
                    .Select(row => Field(row, "ID")).OfType<string>().Where(ValidId).Distinct().Take(3).ToArray();
                var found = new List<AbyssTelemetryRun>();
                bool partial = false;
                foreach (var id in ids)
                {
                    try
                    {
                        using var detail = await GetAsync($"{Url}api/run/{id}", token);
                        if (Normalize(detail.RootElement, id, tier, weather, trace, sde) is { } run) found.Add(run);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                               or KeyNotFoundException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        partial = true;
                        logger.LogDebug("Abyssal.Space run detail unavailable");
                    }
                }
                var elite = cached?.EliteDramiel == true;
                if (tier == 0 && !elite)
                {
                    try
                    {
                        using var qsna = await GetAsync(QsnaUrl, token);
                        elite = EliteDramielObserved(qsna.RootElement) && AbyssHistory.IsNpc(sde, 56347);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException
                                               or InvalidOperationException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        partial = true;
                        logger.LogDebug("QSNA T0 check unavailable");
                    }
                }
                return Cache(new(now, partial ? "partial" : "fresh",
                    found.Concat(cached?.Runs ?? []).DistinctBy(r => r.Id).Take(12).ToArray(), elite));
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                       or KeyNotFoundException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                logger.LogDebug("Abyssal.Space lookup unavailable");
                return Cache(new(now, cached is null || cached.Runs.Length == 0 ? "unavailable" : "stale",
                    cached?.Runs ?? [], cached?.EliteDramiel ?? false));
            }

            AbyssTelemetrySnapshot Cache(AbyssTelemetrySnapshot snapshot)
            {
                try { AbyssHistory.Save(path, new[] { snapshot }); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { logger.LogDebug("Abyssal telemetry cache is unavailable"); }
                return snapshot;
            }
        }
        finally { _refresh.Release(); }
    }

    private async Task<JsonDocument> GetAsync(string url, CancellationToken ct)
    {
        const int maxBytes = 4 * 1024 * 1024;
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > maxBytes)
            throw new JsonException("Abyss telemetry response is too large.");
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        using var json = new MemoryStream();
        var buffer = new byte[32 * 1024];
        while (await body.ReadAsync(buffer, ct) is > 0 and var n)
        {
            if (json.Length + n > maxBytes) throw new JsonException("Abyss telemetry response is too large.");
            json.Write(buffer, 0, n);
        }
        return JsonDocument.Parse(json.GetBuffer().AsMemory(0, checked((int)json.Length)));
    }

    internal static AbyssTelemetryRun? Normalize(JsonElement row, string id, int tier, string weather, string trace, SdeLite sde)
    {
        if (!ValidId(id) || !IsExpected(row, tier, weather, trace) || Field(row, "ID") != id ||
            !DateTimeOffset.TryParse(Field(row, "runStartTime"), out var captured) || captured.Year < 2018 ||
            captured > DateTimeOffset.UtcNow.AddMinutes(5) || Number(row, "runDurationSeconds") is not (> 0 and <= 1800) ||
            !row.TryGetProperty("success", out var success) || success.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !row.TryGetProperty("rooms", out var rooms) || rooms.ValueKind != JsonValueKind.Array ||
            rooms.GetArrayLength() is not (>= 1 and <= 3)) return null;
        var observed = new List<AbyssObservedRoom>();
        var position = 0;
        var npcs = sde.Types.Where(p => p.Value.GroupId is 1982 or 1997)
            .GroupBy(p => p.Value.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single().Key, StringComparer.OrdinalIgnoreCase);
        foreach (var room in rooms.EnumerateArray())
        {
            position++;
            if (Number(room, "Duration") is not (> 0 and <= 1200) ||
                !room.TryGetProperty("Spawn", out var spawn) || spawn.ValueKind != JsonValueKind.Array) continue;
            var members = new Dictionary<long, int>();
            bool complete = true;
            foreach (var npc in spawn.EnumerateArray())
            {
                if (!npc.TryGetProperty("NPC", out var flag) || flag.ValueKind != JsonValueKind.True) continue;
                var name = Field(npc, "Name");
                if (name is null || !npcs.TryGetValue(name, out var type) ||
                    !npc.TryGetProperty("Count", out var count) || !count.TryGetInt32(out var n) || n is < 1 or > 80)
                {
                    complete = false;
                    break;
                }
                members[type] = members.GetValueOrDefault(type) + n;
            }
            if (!complete || members.Count == 0 || members.Values.Sum() > 80) continue;
            observed.Add(new($"as-{id}-{position}", captured, position, Number(room, "Duration"),
                members.OrderBy(p => p.Key).Select(p => new AbyssMember(p.Key, p.Value, NonBlocking: p.Key == 48253)).ToArray(), Credit));
        }
        if (observed.Count == 0) return null;
        var roll = (int)Number(row, "weatherStrength");
        return new(id, captured, trace, tier, weather, AbyssWeather.Rolls(tier).Contains(roll) ? roll : null,
            Number(row, "runDurationSeconds"), success.GetBoolean(), [.. observed]);
    }

    internal static bool EliteDramielObserved(JsonElement root)
    {
        var group = root.GetProperty("tiers").GetProperty("tranquil").GetProperty("spawns").GetProperty("angelCartelExpedition");
        var enemies = group.GetProperty("enemies");
        if (!enemies.TryGetProperty("56347", out var elite)) return false;
        var rooms = Number(group, "roomsCount");
        return rooms > 0 && Number(group, "minimumEnemiesPerRoom") == 1 && Number(group, "maximumEnemiesPerRoom") == 1
            && Number(elite, "occurrence") > 0 && Number(elite, "occurrence") == Number(elite, "count")
            && Number(elite, "min") == 1 && Number(elite, "max") == 1
            && enemies.EnumerateObject().Sum(e => Number(e.Value, "occurrence")) == rooms;
    }

    private static bool IsExpected(JsonElement row, int tier, string weather, string trace) =>
        row.TryGetProperty("testServer", out var test) && test.ValueKind == JsonValueKind.False &&
        row.TryGetProperty("tier", out var value) && value.TryGetInt32(out var actual) && actual == tier &&
        string.Equals(Field(row, "weather"), weather, StringComparison.OrdinalIgnoreCase) &&
        (Field(row, "shipTypeName")?.TrimEnd('s').Equals(trace, StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool ValidId(string id) => id.Length == 24 && id.All(Uri.IsHexDigit);
    private static string? Field(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static double Number(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) ? n : 0;
}
