using System.Text.Json;
using System.Text.Json.Serialization;

namespace EveBoardComputer.Models;

// ESI rows of a character's own data, read by the tools and the board computer alike

public sealed class KillmailRef
{
    [JsonPropertyName("killmail_id")] public long KillmailId { get; set; }
    [JsonPropertyName("killmail_hash")] public string KillmailHash { get; set; } = "";
}

public sealed class NotificationRow
{
    [JsonPropertyName("notification_id")] public long NotificationId { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("sender_id")] public long SenderId { get; set; }
    [JsonPropertyName("sender_type")] public string SenderType { get; set; } = "";
    [JsonPropertyName("timestamp")] public DateTime Timestamp { get; set; }
    [JsonPropertyName("is_read")] public bool? IsRead { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
}

public sealed class ContractRow
{
    [JsonPropertyName("contract_id")] public long ContractId { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("issuer_id")] public long IssuerId { get; set; }
    [JsonPropertyName("assignee_id")] public long AssigneeId { get; set; }
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("date_expired")] public DateTime? DateExpired { get; set; }
    [JsonPropertyName("date_accepted")] public DateTime? DateAccepted { get; set; }
    [JsonPropertyName("days_to_complete")] public int DaysToComplete { get; set; }
}

public sealed class PlanetRow
{
    [JsonPropertyName("planet_id")] public long PlanetId { get; set; }
    [JsonPropertyName("planet_type")] public string PlanetType { get; set; } = "";
    [JsonPropertyName("solar_system_id")] public long SolarSystemId { get; set; }
    [JsonPropertyName("upgrade_level")] public int UpgradeLevel { get; set; }
    [JsonPropertyName("last_update")] public DateTime LastUpdate { get; set; }
}

public sealed class PlanetDetail
{
    [JsonPropertyName("pins")] public List<PlanetPin> Pins { get; set; } = [];
}

public sealed class PlanetPin
{
    [JsonPropertyName("pin_id")] public long PinId { get; set; }
    [JsonPropertyName("type_id")] public long TypeId { get; set; }
    [JsonPropertyName("expiry_time")] public DateTime? ExpiryTime { get; set; }
    [JsonPropertyName("schematic_id")] public long? SchematicId { get; set; }
    [JsonPropertyName("extractor_details")] public ExtractorDetails? ExtractorDetails { get; set; }
    [JsonPropertyName("factory_details")] public JsonElement? FactoryDetails { get; set; }
}

public sealed class ExtractorDetails
{
    [JsonPropertyName("product_type_id")] public long? ProductTypeId { get; set; }
    [JsonPropertyName("qty_per_cycle")] public long? QtyPerCycle { get; set; }
    [JsonPropertyName("cycle_time")] public long? CycleTime { get; set; }
}
