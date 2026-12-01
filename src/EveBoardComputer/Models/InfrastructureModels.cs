using System.Text.Json.Serialization;

namespace EveBoardComputer.Models;

public sealed class RouteResult
{
    [JsonPropertyName("route")]
    public List<long> Route { get; set; } = [];
}

public sealed class IndustryFacility
{
    [JsonPropertyName("facility_id")]
    public long FacilityId { get; set; }

    [JsonPropertyName("owner_id")]
    public long OwnerId { get; set; }

    [JsonPropertyName("region_id")]
    public long RegionId { get; set; }

    [JsonPropertyName("solar_system_id")]
    public long SolarSystemId { get; set; }

    [JsonPropertyName("type_id")]
    public long TypeId { get; set; }

    [JsonPropertyName("tax")]
    public double? Tax { get; set; }
}

public sealed class IndustrySystem
{
    [JsonPropertyName("solar_system_id")]
    public long SolarSystemId { get; set; }

    [JsonPropertyName("cost_indices")]
    public List<CostIndex> CostIndices { get; set; } = [];
}

public sealed class CostIndex
{
    [JsonPropertyName("activity")]
    public string Activity { get; set; } = string.Empty;

    [JsonPropertyName("cost_index")]
    public double? CostIndexValue { get; set; }
}

/// <summary>GET /sovereignty/systems (compatibility date 2026-05-19+), which replaced /sovereignty/map and /sovereignty/structures.</summary>
public sealed class SovereigntySystemsResponse
{
    [JsonPropertyName("solar_systems")]
    public List<SovereigntySystem> SolarSystems { get; set; } = [];
}

public sealed class SovereigntySystem
{
    [JsonPropertyName("solar_system_id")]
    public long SolarSystemId { get; set; }

    [JsonPropertyName("claim")]
    public SovereigntyClaim? Claim { get; set; }
}

/// <summary>Exactly one of Faction, Alliance or Unclaimed is set.</summary>
public sealed class SovereigntyClaim
{
    [JsonPropertyName("faction")]
    public SovereigntyFactionClaim? Faction { get; set; }

    [JsonPropertyName("alliance")]
    public SovereigntyAllianceClaim? Alliance { get; set; }

    [JsonPropertyName("unclaimed")]
    public bool? Unclaimed { get; set; }
}

public sealed class SovereigntyFactionClaim
{
    [JsonPropertyName("faction_id")]
    public long FactionId { get; set; }
}

public sealed class SovereigntyAllianceClaim
{
    [JsonPropertyName("alliance_id")]
    public long AllianceId { get; set; }

    [JsonPropertyName("corporation_id")]
    public long? CorporationId { get; set; }

    [JsonPropertyName("claimed_since")]
    public DateTime? ClaimedSince { get; set; }

    [JsonPropertyName("is_capital_system")]
    public bool? IsCapitalSystem { get; set; }

    [JsonPropertyName("sovereignty_hub")]
    public SovereigntyHub? SovereigntyHub { get; set; }

    /// <summary>Development indices (military/industrial/strategic levels, ADM); kept raw as CCP extends it.</summary>
    [JsonPropertyName("development")]
    public System.Text.Json.JsonElement? Development { get; set; }
}

public sealed class SovereigntyHub
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("vulnerability_window")]
    public VulnerabilityWindow? VulnerabilityWindow { get; set; }
}

public sealed class VulnerabilityWindow
{
    [JsonPropertyName("start")]
    public DateTime Start { get; set; }

    [JsonPropertyName("end")]
    public DateTime End { get; set; }
}

/// <summary>POST /route/{origin}/{destination} request (compatibility date 2025-09-30+).</summary>
public sealed class RouteRequest
{
    [JsonPropertyName("preference")]
    public string Preference { get; set; } = "Shorter";

    [JsonPropertyName("avoid_systems")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<long>? AvoidSystems { get; set; }
}

public sealed class RouteResponse
{
    [JsonPropertyName("route")]
    public List<long> Route { get; set; } = [];
}

public sealed class InsurancePrice
{
    [JsonPropertyName("type_id")]
    public long TypeId { get; set; }

    [JsonPropertyName("levels")]
    public List<InsuranceLevel> Levels { get; set; } = [];
}

public sealed class InsuranceLevel
{
    [JsonPropertyName("cost")]
    public double Cost { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("payout")]
    public double Payout { get; set; }
}

public sealed class SystemJumps
{
    [JsonPropertyName("system_id")]
    public long SystemId { get; set; }

    [JsonPropertyName("ship_jumps")]
    public long ShipJumps { get; set; }
}

public sealed class SystemKills
{
    [JsonPropertyName("system_id")]
    public long SystemId { get; set; }

    [JsonPropertyName("ship_kills")]
    public long ShipKills { get; set; }

    [JsonPropertyName("npc_kills")]
    public long NpcKills { get; set; }

    [JsonPropertyName("pod_kills")]
    public long PodKills { get; set; }
}

public sealed class DogmaAttributeDetail
{
    [JsonPropertyName("attribute_id")]
    public long AttributeId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("default_value")]
    public double? DefaultValue { get; set; }

    [JsonPropertyName("high_is_good")]
    public bool? HighIsGood { get; set; }

    [JsonPropertyName("icon_id")]
    public long? IconId { get; set; }

    [JsonPropertyName("published")]
    public bool? Published { get; set; }

    [JsonPropertyName("stackable")]
    public bool? Stackable { get; set; }

    [JsonPropertyName("unit_id")]
    public long? UnitId { get; set; }
}

public sealed class DogmaEffectDetail
{
    [JsonPropertyName("effect_id")]
    public long EffectId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [JsonPropertyName("effect_category")]
    public int? EffectCategory { get; set; }

    [JsonPropertyName("is_assistance")]
    public bool? IsAssistance { get; set; }

    [JsonPropertyName("is_offensive")]
    public bool? IsOffensive { get; set; }

    [JsonPropertyName("is_warp_safe")]
    public bool? IsWarpSafe { get; set; }

    [JsonPropertyName("published")]
    public bool? Published { get; set; }

    [JsonPropertyName("icon_id")]
    public long? IconId { get; set; }

    [JsonPropertyName("discharge_attribute_id")]
    public long? DischargeAttributeId { get; set; }

    [JsonPropertyName("duration_attribute_id")]
    public long? DurationAttributeId { get; set; }

    [JsonPropertyName("falloff_attribute_id")]
    public long? FalloffAttributeId { get; set; }

    [JsonPropertyName("range_attribute_id")]
    public long? RangeAttributeId { get; set; }

    [JsonPropertyName("tracking_speed_attribute_id")]
    public long? TrackingSpeedAttributeId { get; set; }
}

public sealed class LoyaltyStoreOffer
{
    [JsonPropertyName("offer_id")]
    public long OfferId { get; set; }

    [JsonPropertyName("type_id")]
    public long TypeId { get; set; }

    [JsonPropertyName("quantity")]
    public long Quantity { get; set; }

    [JsonPropertyName("lp_cost")]
    public long LpCost { get; set; }

    [JsonPropertyName("isk_cost")]
    public long IskCost { get; set; }

    [JsonPropertyName("ak_cost")]
    public long? AkCost { get; set; }

    [JsonPropertyName("required_items")]
    public List<RequiredItem> RequiredItems { get; set; } = [];
}

public sealed class RequiredItem
{
    [JsonPropertyName("type_id")]
    public long TypeId { get; set; }

    [JsonPropertyName("quantity")]
    public long Quantity { get; set; }
}
