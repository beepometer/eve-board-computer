using System.Text.Json;
using EveBoardComputer.Esi;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed record WriteReceipt(string Actor, long? PilotId, string Kind, string ObjectId, string ObjectName,
    DateTimeOffset At, string Outcome)
{
    internal static string? AssistantActor(string? actor) =>
        actor is null or "" or "You" or "Board Computer" ? null : actor;

    public string Text => Outcome switch
    {
        "Failed" or "Outcome unconfirmed" or "Watch unavailable" => $"{ObjectName} · {Outcome} · {Actor}",
        _ => $"{ObjectName} · {Outcome} by {Actor}"
    };
}

public sealed class WriteReceipts(ComputerOptions options, ILogger<WriteReceipts> logger, TimeProvider? time = null)
{
    private readonly AssistantFile _file = new(options.Folder, "write-receipts.jsonl");

    internal void Record(string actor, long? pilotId, string kind, string objectId, string name, string outcome)
    {
        try
        {
            var receipt = new WriteReceipt(actor, pilotId, kind, objectId, name,
                (time ?? TimeProvider.System).GetUtcNow(), outcome);
            _file.Locked(path =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                JsonLineAppend.Write(path, JsonSerializer.Serialize(receipt));
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not record {Kind} receipt for {Object}", kind, objectId);
        }
    }

    public IReadOnlyList<WriteReceipt> For(long? pilotId, string? kind = null, string? objectId = null)
        => Read(pilotId, kind, objectId, assistantOnly: false, limit: 100);

    internal WriteReceipt? LatestAssistant(long pilotId, string? kind, string? objectId)
    {
        try { return Read(pilotId, kind, objectId, assistantOnly: true, limit: 1).FirstOrDefault(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not read assistant receipts");
            return null;
        }
    }

    private IReadOnlyList<WriteReceipt> Read(long? pilotId, string? kind, string? objectId, bool assistantOnly, int limit)
    {
        return _file.Locked<IReadOnlyList<WriteReceipt>>(path =>
        {
            if (!File.Exists(path)) return [];
            var recent = new Queue<WriteReceipt>();
            foreach (var line in File.ReadLines(path))
            {
                WriteReceipt? receipt;
                try { receipt = JsonSerializer.Deserialize<WriteReceipt>(line); }
                catch (JsonException) { continue; }
                if (receipt is null || receipt.PilotId != pilotId || kind is not null && receipt.Kind != kind
                    || objectId is not null && receipt.ObjectId != objectId
                    || assistantOnly && WriteReceipt.AssistantActor(receipt.Actor) is null) continue;
                recent.Enqueue(receipt);
                if (recent.Count > limit) recent.Dequeue();
            }
            return recent.Reverse().ToArray();
        });
    }

    internal static string Failed(Exception ex) => ex is HttpRequestException or OperationCanceledException
        or EsiApiException { StatusCode: 0 or >= 500 } ? "Outcome unconfirmed" : "Failed";
}
