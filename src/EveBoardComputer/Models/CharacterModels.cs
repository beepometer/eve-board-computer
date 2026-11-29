using System.Text.Json.Serialization;

namespace EveBoardComputer.Models;

public sealed class CharacterPublicInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("birthday")]
    public DateTime Birthday { get; set; }

    [JsonPropertyName("gender")]
    public string Gender { get; set; } = string.Empty;

    [JsonPropertyName("bloodline_id")]
    public long BloodlineId { get; set; }

    [JsonPropertyName("race_id")]
    public long RaceId { get; set; }

    [JsonPropertyName("corporation_id")]
    public long CorporationId { get; set; }

    [JsonPropertyName("alliance_id")]
    public long? AllianceId { get; set; }

    [JsonPropertyName("faction_id")]
    public long? FactionId { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("security_status")]
    public double? SecurityStatus { get; set; }

    /// <summary>Renamed from "title" at compatibility date 2026-06-09.</summary>
    [JsonPropertyName("corporation_title")]
    public string? CorporationTitle { get; set; }

    [JsonPropertyName("achievement_score")]
    public int? AchievementScore { get; set; }
}

public sealed class CorporationPublicInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("ticker")]
    public string Ticker { get; set; } = string.Empty;

    [JsonPropertyName("member_count")]
    public int MemberCount { get; set; }

    // Optional since 2026-07-21 (closed corporations)
    [JsonPropertyName("ceo_id")]
    public long? CeoId { get; set; }

    [JsonPropertyName("creator_id")]
    public long? CreatorId { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }

    [JsonPropertyName("war_eligible")]
    public bool? WarEligible { get; set; }

    [JsonPropertyName("alliance_id")]
    public long? AllianceId { get; set; }

    /// <summary>Faction warfare militia; renamed from "faction_id" at 2026-07-21.</summary>
    [JsonPropertyName("enlisted_faction_id")]
    public long? EnlistedFactionId { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("date_founded")]
    public DateTime? DateFounded { get; set; }

    [JsonPropertyName("home_station_id")]
    public long? HomeStationId { get; set; }

    /// <summary>Replaced "tax_rate" (0-1) at 2026-07-21; values are percent (0-100).</summary>
    [JsonPropertyName("tax_rates")]
    public CorporationTaxRates? TaxRates { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }
}

public sealed class CorporationTaxRates
{
    [JsonPropertyName("isk")]
    public double Isk { get; set; }

    [JsonPropertyName("loyalty_point")]
    public double LoyaltyPoint { get; set; }
}

public sealed class AlliancePublicInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("ticker")]
    public string Ticker { get; set; } = string.Empty;

    [JsonPropertyName("creator_id")]
    public long CreatorId { get; set; }

    [JsonPropertyName("creator_corporation_id")]
    public long CreatorCorporationId { get; set; }

    [JsonPropertyName("executor_corporation_id")]
    public long? ExecutorCorporationId { get; set; }

    [JsonPropertyName("date_founded")]
    public DateTime DateFounded { get; set; }

    [JsonPropertyName("faction_id")]
    public long? FactionId { get; set; }
}

public sealed class CharacterAffiliation
{
    [JsonPropertyName("character_id")]
    public long CharacterId { get; set; }

    [JsonPropertyName("corporation_id")]
    public long CorporationId { get; set; }

    [JsonPropertyName("alliance_id")]
    public long? AllianceId { get; set; }

    [JsonPropertyName("faction_id")]
    public long? FactionId { get; set; }
}
