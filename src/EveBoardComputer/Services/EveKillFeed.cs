using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

/// <summary>The public cursor-based feed at https://api.eve-kill.com/.</summary>
internal sealed class EveKillFeed(HttpClient http, TimeProvider time) : IEveKillFeed
{
    public async Task<EveKillPage> PollAsync(long after, CancellationToken ct)
    {
        using var response = await http.GetAsync(FormattableString.Invariant(
            $"https://api.eve-kill.com/api/feed/poll?after={after}&limit=100"), ct);
        if ((int)response.StatusCode is 403 or 429 || (int)response.StatusCode >= 500)
            throw new UpstreamUnavailableException("EVE-KILL", $"Feed returned {(int)response.StatusCode}.",
                (int)response.StatusCode, response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } at ? at - time.GetUtcNow() : null));
        response.EnsureSuccessStatusCode();
        var page = await JsonSerializer.DeserializeAsync<PollPage>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (page is not { Latest: { } head, Data: { } rows } || head < after || head == long.MaxValue)
            throw new JsonException("Invalid EVE-KILL feed head.");

        var cursor = after;
        var entries = new List<EveKillEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (row is not { Data: { } esi } || row.Sequence <= cursor || row.Sequence > head
                || row.KillmailId != esi.KillmailId)
                throw new JsonException("Invalid EVE-KILL feed entry.");

            entries.Add(new(row.Sequence, new LiveKill
            {
                KillmailId = row.KillmailId,
                Esi = esi,
                FromEveKill = true,
                Zkb = new ZkillMeta
                {
                    Hash = row.Hash,
                    Npc = esi.Attackers is { Count: > 0 }
                        && esi.Attackers.All(a => a is not null && a.CharacterId is not > 0 && a.CorporationId is not >= 98_000_000)
                }
            }));
            cursor = row.Sequence;
        }

        return new(head, entries);
    }

    private sealed record PollPage(
        [property: JsonPropertyName("latest")] long? Latest,
        [property: JsonPropertyName("data")] List<PollEntry>? Data);

    private sealed record PollEntry(
        [property: JsonPropertyName("seq")] long Sequence,
        [property: JsonPropertyName("killmail_id")] long KillmailId,
        [property: JsonPropertyName("killmail_hash")] string? Hash,
        [property: JsonPropertyName("data")] LiveKillEsi? Data);
}
