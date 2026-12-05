using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

internal sealed partial class EveKillFeed
{
    internal const int SearchSystemsLimit = 15;

    public async Task<IReadOnlyList<LiveKill>> SearchAsync(long[] systems, DateTime from, DateTime through, CancellationToken ct)
    {
        var kills = new List<LiveKill>();
        var area = systems.ToHashSet();
        long? after = null;
        // Bound the work on a busy route, even if the provider keeps paginating.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        for (var page = 0; page < 10; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Api + "/killmails/search");
            request.Headers.CacheControl = new() { NoCache = true };
            request.Content = JsonContent.Create(new Search(from, through, systems, after));
            using var response = await http.SendAsync(request, timeout.Token);
            EnsureSuccess(response);
            if (response.Headers.Age > TimeSpan.Zero || response.Headers.Date < through.AddSeconds(-1))
                throw new JsonException("Stale EVE-KILL search response.");
            var result = await response.Content.ReadFromJsonAsync<SearchPage>(cancellationToken: timeout.Token);
            if (result is not { Data: { Count: <= 100 } rows, Pagination.HasMore: { } more })
                throw new JsonException("Invalid EVE-KILL search page.");

            var previous = after ?? long.MaxValue;
            foreach (var row in rows)
            {
                if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("attackers", out var attackers)
                    || attackers.ValueKind != JsonValueKind.Array || row.Deserialize<LiveKillEsi>() is not
                    { KillmailId: > 0 and var id, Victim: not null } esi || id >= previous || !area.Contains(esi.SolarSystemId)
                    || esi.KillmailTime < from || esi.KillmailTime > through || esi.Attackers.Any(a => a is null))
                    throw new JsonException("Invalid EVE-KILL search killmail.");
                var hash = row.TryGetProperty("killmail_hash", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
                kills.Add(ToKill(esi, hash));
                previous = id;
            }
            if (!more) return kills;
            if (rows.Count == 0 || result.Pagination.Cursor != previous)
                throw new JsonException("Invalid EVE-KILL search cursor.");
            after = previous;
        }
        throw new JsonException("EVE-KILL search exceeded the route history page limit.");
    }

    private sealed record Search(
        [property: JsonPropertyName("from")] DateTime From,
        [property: JsonPropertyName("to")] DateTime To,
        [property: JsonPropertyName("system_ids")] long[] Systems,
        [property: JsonPropertyName("after"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? After,
        int Limit = 100);

    private sealed record SearchPage(List<JsonElement>? Data, SearchCursor? Pagination);
    private sealed record SearchCursor(long? Cursor, bool? HasMore);
}
