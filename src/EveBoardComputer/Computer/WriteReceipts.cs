using System.Text.Json;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public enum WriteSource { Unknown, Manual, Assistant, Computer }

public sealed record WriteReceipt(string Actor, long? PilotId, string Kind, string ObjectId, string ObjectName,
    DateTimeOffset At, string Outcome, WriteSource Source = WriteSource.Unknown, string? SettingValue = null)
{
    internal static string? AssistantActor(WriteSource source, string? actor) => source != WriteSource.Assistant ? null
        : string.IsNullOrWhiteSpace(actor) ? "Assistant"
        : actor.Equals("You", StringComparison.OrdinalIgnoreCase) || actor.Equals("Board Computer", StringComparison.OrdinalIgnoreCase)
            ? $"“{actor}” (Assistant)" : actor;
    private string DisplayActor => AssistantActor(Source, Actor) ?? Actor;

    public string Text => Outcome switch
    {
        "Failed" or "Outcome unconfirmed" or "Watch unavailable" => $"{ObjectName} · {Outcome} · {DisplayActor}",
        _ => $"{ObjectName} · {Outcome} by {DisplayActor}"
    };
}

public sealed class WriteReceipts(ComputerOptions options, ILogger<WriteReceipts> logger, TimeProvider? time = null,
    SdeService? sde = null, UniverseService? universe = null)
{
    private readonly AssistantFile _file = new(options.Folder, "write-receipts.jsonl");

    internal void Record(string actor, long? pilotId, string kind, string objectId, string name, string outcome,
        WriteSource source = WriteSource.Manual, string? settingValue = null)
    {
        try
        {
            var receipt = new WriteReceipt(actor, pilotId, kind, objectId, name,
                (time ?? TimeProvider.System).GetUtcNow(), outcome, source, settingValue);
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
        => Read(r => r.PilotId == pilotId && (kind is null || r.Kind == kind) && (objectId is null || r.ObjectId == objectId), 100);

    internal WriteReceipt? LatestAssistant(long pilotId, string? kind, string? objectId)
    {
        return Latest(r => r.PilotId == pilotId && r.Source == WriteSource.Assistant
            && (kind is null || r.Kind == kind) && (objectId is null || r.ObjectId == objectId));
    }

    private readonly object _settingsGate = new();
    private long _lastLength = -1;
    private DateTime _lastModified;
    private WriteReceipt? _contractWatch;

    internal WriteReceipt? ContractWatch()
    {
        lock (_settingsGate)
        {
            try
            {
                return _file.Locked(path =>
                {
                    var file = new FileInfo(path);
                    if (!file.Exists) return null;
                    if (file.Length != _lastLength || file.LastWriteTimeUtc != _lastModified)
                    {
                        _contractWatch = Read(path, r => r is { Kind: "setting", ObjectId: "ContractWatch", Outcome: "Changed" }, 1).FirstOrDefault();
                        _lastLength = file.Length;
                        _lastModified = file.LastWriteTimeUtc;
                    }
                    return _contractWatch;
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
            {
                logger.LogWarning(ex, "Could not read watch receipts");
                return null;
            }
        }
    }

    private WriteReceipt? Latest(Func<WriteReceipt, bool> include)
    {
        try { return Read(include, 1).FirstOrDefault(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not read assistant receipts");
            return null;
        }
    }

    private IReadOnlyList<WriteReceipt> Read(Func<WriteReceipt, bool> include, int limit)
    {
        var receipts = _file.Locked(path => Read(path, include, limit));
        var map = sde?.Loaded;
        return receipts.Select(receipt => receipt.Kind is "destination" or "route_watch"
            && long.TryParse(receipt.ObjectName, out var id)
            ? receipt with { ObjectName = RouteService.DestinationLabel(id, ReceiptSystem(receipt), null, map, universe) }
            : receipt).ToArray();

        long? ReceiptSystem(WriteReceipt receipt) => receipt.Kind == "route_watch" && long.TryParse(receipt.ObjectId, out var system)
            && map?.Systems.ContainsKey(system) == true ? system : null;
    }

    private static IReadOnlyList<WriteReceipt> Read(string path, Func<WriteReceipt, bool> include, int limit)
    {
        if (!File.Exists(path)) return [];
        var recent = new Queue<WriteReceipt>();
        foreach (var line in File.ReadLines(path))
        {
            WriteReceipt? receipt;
            try { receipt = JsonSerializer.Deserialize<WriteReceipt>(line); }
            catch (JsonException) { continue; }
            if (receipt is null || !include(receipt)) continue;
            recent.Enqueue(receipt);
            if (recent.Count > limit) recent.Dequeue();
        }
        return recent.Reverse().ToArray();
    }

    internal static string Failed(Exception ex) => ex is HttpRequestException or OperationCanceledException
        or EsiApiException { StatusCode: 0 or >= 500 } ? "Outcome unconfirmed" : "Failed";
}
