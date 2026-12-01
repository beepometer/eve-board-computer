using System.Text.Json.Serialization;

namespace EveBoardComputer.Services;

public sealed class Standing
{
    [JsonPropertyName("from_id")] public long FromId { get; set; }
    [JsonPropertyName("from_type")] public string FromType { get; set; } = "";
    [JsonPropertyName("standing")] public double Value { get; set; }
}
