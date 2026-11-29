using System.Text.Json;
using System.Text.Json.Serialization;

namespace EveBoardComputer.Services;

/// <summary>
/// The compact JSON every tool returns and the engine channel speaks: nulls left out, names as
/// written in the types. Every byte of tool output lands in the model's context window.
/// </summary>
public static class CompactJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
