using System.Net.Http.Json;
using System.Text.Json;
using EveBoardComputer.Computer;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

internal sealed class KillmailStream(HttpClient http, TimeProvider time) : IKillmailStream
{
    public async Task<IReadOnlyList<LiveKill>> PollAsync(string queueId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"https://killmail.stream/poll/{Uri.EscapeDataString(queueId)}?stream=fast", ct);
        var status = (int)response.StatusCode;
        if (status is 403 or 429 || status >= 500)
            throw new UpstreamUnavailableException("killmail.stream", $"Feed returned {status}.", status,
                response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } at ? at - time.GetUtcNow() : null));
        response.EnsureSuccessStatusCode();
        var rows = await response.Content.ReadFromJsonAsync<List<JsonElement>>(ct)
            ?? throw new JsonException("Missing killmail.stream batch.");
        var mails = new List<LiveKill>(rows.Count);
        foreach (var row in rows)
        {
            try
            {
                if (row.Deserialize<LiveKillEsi>() is { KillmailId: > 0 } esi)
                    mails.Add(new() { KillmailId = esi.KillmailId, Esi = esi, FeedName = "killmail.stream" });
            }
            catch (JsonException) { } // The server has already advanced the queue. Keep the usable rows.
        }
        if (mails.Count == 0 && rows.Count > 0) throw new JsonException("Unreadable killmail.stream batch.");
        return mails;
    }
}
