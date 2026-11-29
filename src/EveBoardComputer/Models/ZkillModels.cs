using System.Text.Json.Serialization;

namespace EveBoardComputer.Models;

// ---- zKillboard: its API and the R2Z2 live feed ----

public sealed class LiveKill
{
    [JsonPropertyName("killmail_id")] public long KillmailId { get; set; }
    [JsonPropertyName("esi")] public LiveKillEsi? Esi { get; set; }
    [JsonPropertyName("zkb")] public ZkillMeta? Zkb { get; set; }
}

public sealed class LiveKillEsi
{
    [JsonPropertyName("killmail_time")] public DateTime KillmailTime { get; set; }
    [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    [JsonPropertyName("victim")] public LiveVictim? Victim { get; set; }
    [JsonPropertyName("attackers")] public List<ZkillAttacker> Attackers { get; set; } = [];
}

public sealed class LiveVictim
{
    [JsonPropertyName("character_id")] public long? CharacterId { get; set; }
    [JsonPropertyName("corporation_id")] public long? CorporationId { get; set; }
    [JsonPropertyName("ship_type_id")] public long ShipTypeId { get; set; }
}

public sealed class ZkillKill
{
    [JsonPropertyName("killmail_id")] public long KillmailId { get; set; }
    [JsonPropertyName("killmail_time")] public DateTime KillmailTime { get; set; }
    [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    [JsonPropertyName("attackers")] public List<ZkillAttacker> Attackers { get; set; } = [];
    [JsonPropertyName("zkb")] public ZkillMeta? Zkb { get; set; }
}

public sealed class ZkillAttacker
{
    [JsonPropertyName("alliance_id")] public long? AllianceId { get; set; }
    [JsonPropertyName("corporation_id")] public long? CorporationId { get; set; }
    [JsonPropertyName("ship_type_id")] public long? ShipTypeId { get; set; }
    [JsonPropertyName("character_id")] public long? CharacterId { get; set; }
    [JsonPropertyName("weapon_type_id")] public long? WeaponTypeId { get; set; }
}

public sealed class ZkillMeta
{
    [JsonPropertyName("locationID")] public long? LocationId { get; set; }
    [JsonPropertyName("hash")] public string? Hash { get; set; }
    [JsonPropertyName("totalValue")] public double? TotalValue { get; set; }
    [JsonPropertyName("npc")] public bool? Npc { get; set; }
    [JsonPropertyName("solo")] public bool? Solo { get; set; }
}
