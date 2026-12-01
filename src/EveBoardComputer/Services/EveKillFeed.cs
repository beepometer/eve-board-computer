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
        var received = time.GetUtcNow();
        var cachedAt = received - (response.Headers.Age ?? TimeSpan.Zero);
        DateTime? observed = response.Headers.Date is { } date ? (date < cachedAt ? date : cachedAt).UtcDateTime : null;
        var page = await JsonSerializer.DeserializeAsync<PollPage>(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (page is not { Latest: { } head, Data: { } rows } || head < after || head == long.MaxValue)
            throw new JsonException("Invalid EVE-KILL feed head.");

        var cursor = after;
        var unsequenced = false;
        var entries = new List<EveKillEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("seq", out var seq)
                || seq.ValueKind != JsonValueKind.Number || !seq.TryGetInt64(out var sequence)
                || sequence <= cursor || sequence > head)
            {
                unsequenced = true;
                continue;
            }

            LiveKill? kill = null;
            try
            {
                if (row.Deserialize<PollEntry>() is { Data: { } esi } entry && entry.KillmailId == esi.KillmailId)
                    kill = new LiveKill
                    {
                        KillmailId = entry.KillmailId,
                        Esi = esi,
                        FromEveKill = true,
                        Zkb = new ZkillMeta
                        {
                            Hash = entry.Hash,
                            Npc = esi.Attackers is { Count: > 0 }
                                && esi.Attackers.All(a => a is not null && a.CharacterId is not > 0 && a.CorporationId is not >= 98_000_000)
                        }
                    };
            }
            catch (JsonException) { } // A usable sequence lets the consumer record a gap and continue.
            entries.Add(new(sequence, kill));
            cursor = sequence;
        }

        if (unsequenced && entries.Count == 0) throw new JsonException("Unreadable EVE-KILL feed page.");
        return new(head, entries) { UnsequencedRows = unsequenced, ObservedAt = observed };
    }

    private sealed record PollPage(
        [property: JsonPropertyName("latest")] long? Latest,
        [property: JsonPropertyName("data")] List<JsonElement>? Data);

    private sealed record PollEntry(
        [property: JsonPropertyName("killmail_id")] long KillmailId,
        [property: JsonPropertyName("killmail_hash")] string? Hash,
        [property: JsonPropertyName("data")] LiveKillEsi? Data);
}
