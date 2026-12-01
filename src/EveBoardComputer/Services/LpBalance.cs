namespace EveBoardComputer.Services;

internal sealed class LpBalance
{
    [System.Text.Json.Serialization.JsonPropertyName("corporation_id")] public long CorporationId { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("loyalty_points")] public long LoyaltyPoints { get; set; }
}
