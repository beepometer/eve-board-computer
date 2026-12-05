using System.Globalization;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

/// <summary>The public cursor-based feed at https://api.eve-kill.com/.</summary>
internal sealed partial class EveKillFeed(HttpClient http, TimeProvider time) : IEveKillFeed, IEveKillStream, IEveKillRouteHistory
{
    private const string Api = "https://api.eve-kill.com/api";
    private const string Base = Api + "/feed";

    public async IAsyncEnumerable<EveKillEntry> ReadAsync(long after, Action connected,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Base + "/stream?topics=all");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (after > 0) request.Headers.Add("Last-Event-ID", after.ToString(CultureInfo.InvariantCulture));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        EnsureSuccess(response);
        if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            throw new JsonException("EVE-KILL did not return an event stream.");

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        connected();
        var parser = SseParser.Create(stream);
        await foreach (var frame in parser.EnumerateAsync(ct))
        {
            if (frame.EventType != "killmail") continue;
            if (!long.TryParse(frame.EventId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || id is <= 0 or long.MaxValue)
                throw new JsonException("Invalid EVE-KILL event sequence.");
            yield return new(id, ReadEventKill(frame.Data));
        }
    }

    public async Task<long?> HeadAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Base + "/status");
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await http.SendAsync(request, ct);
        EnsureSuccess(response);
        if (response.Headers.Age > TimeSpan.Zero || response.Headers.Date < time.GetUtcNow() - KillfeedFeature.Freshness)
            return null;
        var status = await JsonSerializer.DeserializeAsync<FeedStatus>(await response.Content.ReadAsStreamAsync(ct),
            cancellationToken: ct);
        return status is { State: "ok", Latest: >= 0 and < long.MaxValue } ? status.Latest : null;
    }

    public async Task<EveKillPage> PollAsync(long after, CancellationToken ct)
    {
        using var response = await http.GetAsync(FormattableString.Invariant($"{Base}/poll?after={after}&limit=100"), ct);
        EnsureSuccess(response);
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
                    kill = ToKill(esi, entry.Hash);
            }
            catch (JsonException) { } // A usable sequence lets the consumer record a gap and continue.
            entries.Add(new(sequence, kill));
            cursor = sequence;
        }

        if (unsequenced && entries.Count == 0) throw new JsonException("Unreadable EVE-KILL feed page.");
        return new(head, entries) { UnsequencedRows = unsequenced, ObservedAt = observed };
    }

    private void EnsureSuccess(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (status is 403 or 429 || status >= 500)
            throw new UpstreamUnavailableException("EVE-KILL", $"Feed returned {status}.", status,
                response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } at ? at - time.GetUtcNow() : null));
        response.EnsureSuccessStatusCode();
    }

    private static LiveKill ToKill(LiveKillEsi esi, string? hash) => new()
    {
        KillmailId = esi.KillmailId,
        Esi = esi,
        FeedName = "EVE-KILL",
        Zkb = new ZkillMeta
        {
            Hash = hash,
            Npc = esi.Attackers is { Count: > 0 } && esi.Attackers.All(a => a is not null && !a.Player)
        }
    };

    private static LiveKill? ReadEventKill(string data)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            return json.RootElement.Deserialize<LiveKillEsi>() is { } esi
                ? ToKill(esi, json.RootElement.TryGetProperty("killmail_hash", out var hash)
                    && hash.ValueKind == JsonValueKind.String ? hash.GetString() : null)
                : null;
        }
        catch (JsonException) { return null; }
    }

    private sealed record PollPage(
        [property: JsonPropertyName("latest")] long? Latest,
        [property: JsonPropertyName("data")] List<JsonElement>? Data);

    private sealed record FeedStatus(
        [property: JsonPropertyName("status")] string? State,
        [property: JsonPropertyName("latestSeq")] long? Latest);

    private sealed record PollEntry(
        [property: JsonPropertyName("killmail_id")] long KillmailId,
        [property: JsonPropertyName("killmail_hash")] string? Hash,
        [property: JsonPropertyName("data")] LiveKillEsi? Data);
}
