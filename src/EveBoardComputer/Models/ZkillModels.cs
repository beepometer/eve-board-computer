using System.Text.Json.Serialization;

namespace EveBoardComputer.Models;

// ---- zKillboard: its API and the R2Z2 live feed ----

public sealed class LiveKill
{
    [JsonIgnore] internal string FeedName { get; init; } = "zKillboard";
    [JsonIgnore] internal string? Url => FeedName switch
    {
        "EVE-KILL" => $"https://eve-kill.com/kill/{KillmailId}",
        "zKillboard" => $"https://zkillboard.com/kill/{KillmailId}/",
        _ => null
    };
    [JsonPropertyName("killmail_id")] public long KillmailId { get; set; }
    [JsonPropertyName("esi")] public LiveKillEsi? Esi { get; set; }
    [JsonPropertyName("zkb")] public ZkillMeta? Zkb { get; set; }
}

public sealed class LiveKillEsi
{
    [JsonPropertyName("killmail_id")] public long KillmailId { get; set; }
    [JsonPropertyName("killmail_time")] public DateTime KillmailTime { get; set; }
    [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    [JsonPropertyName("victim")] public LiveVictim? Victim { get; set; }
    [JsonPropertyName("attackers")] public List<ZkillAttacker> Attackers { get; set; } = [];
}

public sealed class LiveVictim
{
    [JsonPropertyName("alliance_id")] public long? AllianceId { get; set; }
    [JsonPropertyName("position")] public KillPosition? Position { get; set; }
    [JsonPropertyName("character_id")] public long? CharacterId { get; set; }
    [JsonPropertyName("corporation_id")] public long? CorporationId { get; set; }
    [JsonPropertyName("ship_type_id")] public long ShipTypeId { get; set; }
    [JsonPropertyName("items")] public List<KillmailItem>? Items { get; set; }
}

public sealed record KillPosition(
    [property: JsonPropertyName("x")] double X,
    [property: JsonPropertyName("y")] double Y,
    [property: JsonPropertyName("z")] double Z);

public sealed class ZkillKill
{
    [JsonPropertyName("killmail_id")] public long KillmailId { get; set; }
    [JsonPropertyName("killmail_time")] public DateTime KillmailTime { get; set; }
    [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    [JsonPropertyName("victim")] public LiveVictim? Victim { get; set; }
    [JsonPropertyName("attackers")] public List<ZkillAttacker> Attackers { get; set; } = [];
    [JsonPropertyName("zkb")] public ZkillMeta? Zkb { get; set; }
}

public sealed class ZkillAttacker
{
    [JsonIgnore] public bool Player => CharacterId > 0 || CorporationId >= 98_000_000;
    internal static bool NpcOnly(List<ZkillAttacker> attackers, ZkillMeta? meta) =>
        attackers.Count > 0 ? attackers.All(a => !a.Player) : meta?.Npc == true;

    [JsonPropertyName("alliance_id")] public long? AllianceId { get; set; }
    [JsonPropertyName("corporation_id")] public long? CorporationId { get; set; }
    [JsonPropertyName("ship_type_id")] public long? ShipTypeId { get; set; }
    [JsonPropertyName("character_id")] public long? CharacterId { get; set; }
    [JsonPropertyName("weapon_type_id")] public long? WeaponTypeId { get; set; }
    [JsonPropertyName("final_blow")] public bool? FinalBlow { get; set; }
}

public sealed class ZkillMeta
{
    [JsonPropertyName("labels")] public string[]? Labels { get; set; }
    [JsonIgnore] public bool Ganked => Labels?.Contains("ganked") == true;
    [JsonPropertyName("locationID")] public long? LocationId { get; set; }
    [JsonPropertyName("hash")] public string? Hash { get; set; }
    [JsonPropertyName("totalValue")] public double? TotalValue { get; set; }
    [JsonPropertyName("npc")] public bool? Npc { get; set; }
    [JsonPropertyName("solo")] public bool? Solo { get; set; }
}
