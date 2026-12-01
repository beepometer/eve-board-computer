using System.ComponentModel;
using System.Text.Json.Serialization;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// MCP tools for character, corporation, and alliance public information.
/// </summary>
[McpServerToolType, ToolSafety(ToolSafety.ReadOnly)]
public static class CharacterTools
{
    /// <summary>ESI caps /characters/affiliation/ at 1000 IDs per request.</summary>
    private const int MaxAffiliationIds = 1000;

    [JsonConverter(typeof(JsonStringEnumConverter<EntityKind>))]
    public enum EntityKind
    {
        [JsonStringEnumMemberName("character")] Character,
        [JsonStringEnumMemberName("corporation")] Corporation,
        [JsonStringEnumMemberName("alliance")] Alliance,
        [JsonStringEnumMemberName("faction")] Faction,
        [JsonStringEnumMemberName("race")] Race,
        [JsonStringEnumMemberName("bloodline")] Bloodline,
        [JsonStringEnumMemberName("ancestry")] Ancestry
    }

    [McpServerTool(Name = "eve_entity"), Description("Look up a public profile or lore record.")]
    public static Task<string> Entity(
        CharacterService characters,
        UniverseService universe,
        [Description("Public profile or lore kind.")] EntityKind kind,
        [Description("Record ID. Omit to list factions, races, bloodlines or ancestries.")] long? id = null,
        [Description("bio for character, members for alliance, description for corporation or lore.")] string? detail = null,
        [Description("Rows per page (max 100).")] int? limit = null,
        [Description("next_cursor from the same request.")] string? cursor = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var page = new ReferencePage(new { tool = "eve_entity", kind, id, detail }, limit, cursor, ct);
            if (id is <= 0 || id is null && (detail is not null || kind is EntityKind.Character or EntityKind.Corporation or EntityKind.Alliance))
                throw new ArgumentException("Give a positive entity ID.", nameof(id));
            if (detail is not null && (kind, detail) is not
                ((EntityKind.Character, "bio") or (EntityKind.Alliance, "members")
                or (EntityKind.Corporation or EntityKind.Faction or EntityKind.Race or EntityKind.Bloodline or EntityKind.Ancestry, "description")))
                throw new ArgumentException("detail is unavailable for this kind.", nameof(detail));

            var key = id.GetValueOrDefault();
            object? Lore<T>(IReadOnlyList<T>? records, Func<T, long> recordId, Func<T, string> name, Func<T, string> description)
                where T : class
            {
                if (records is null) return null;
                if (id is null)
                    return page.Rows(records.OrderBy(recordId).Select(r => new { id = recordId(r), name = name(r) }).ToArray());
                var record = records.FirstOrDefault(r => recordId(r) == key);
                if (record is null) return null;
                return detail == "description"
                    ? page.Text(description(record), new { id = key, name = name(record) })
                    : page.Record(record, exclude: ["description"]);
            }

            switch (kind)
            {
                case EntityKind.Character:
                    var character = await characters.GetCharacterAsync(key, ct);
                    return detail == "bio" && character is not null
                        ? page.Text(character.Description, new { character_id = key, name = character.Name }, untrusted: true)
                        : page.Record(character, untrusted: true, id: key, exclude: ["description"]);
                case EntityKind.Corporation:
                    var corp = await characters.GetCorporationAsync(key, ct);
                    return detail == "description" && corp is not null
                        ? page.Text(corp.Description, new { corporation_id = key, name = corp.Name }, untrusted: true)
                        : page.Record(corp, untrusted: true, id: key, exclude: ["description"]);
                case EntityKind.Alliance:
                    if (detail == "members")
                    {
                        var members = await characters.GetAllianceCorporationsAsync(key, ct);
                        return members is null ? null
                            : page.Rows(members.Order().ToArray(), new { alliance_id = key }, defaultLimit: 50);
                    }
                    return page.Record(await characters.GetAllianceAsync(key, ct), untrusted: true, id: key);
                case EntityKind.Faction:
                    return Lore(await universe.GetFactionsAsync(ct), f => f.FactionId, f => f.Name, f => f.Description);
                case EntityKind.Race:
                    return Lore(await universe.GetRacesAsync(ct), r => r.RaceId, r => r.Name, r => r.Description);
                case EntityKind.Bloodline:
                    return Lore(await universe.GetBloodlinesAsync(ct), b => b.BloodlineId, b => b.Name, b => b.Description);
                case EntityKind.Ancestry:
                    return Lore(await universe.GetAncestriesAsync(ct), a => a.Id, a => a.Name, a => a.Description);
                default:
                    throw new ArgumentException("Choose an entity kind from the schema.", nameof(kind));
            }
        }, "Entity not found.", cancellationToken: ct);

    [McpServerTool(Name = "eve_get_character_affiliations"), Description("Look up corporate, alliance and faction affiliations for character IDs.")]
    public static Task<string> GetCharacterAffiliations(
        CharacterService svc,
        [Description("Comma-separated character IDs (max 1000).")] string characterIds,
        CancellationToken ct = default,
        [Description(ToolProjection.LimitParam)] int? limit = null,
        [Description(ToolProjection.CursorParam)] string? cursor = null)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var ids = SearchTools.ParseIdBatch(characterIds, nameof(characterIds), MaxAffiliationIds, "character ID", "character IDs");
            var page = new ReferencePage(new { tool = "eve_get_character_affiliations", ids }, limit, cursor, ct);
            var affiliations = await svc.GetAffiliationsAsync(ids, ct);
            if (affiliations is null)
                throw new HttpRequestException("ESI affiliations returned no response.");
            return page.Rows(affiliations.OrderBy(row => row.CharacterId).ToArray(),
                new { requested = ids.Count }, defaultLimit: 25, field: "affiliations");
        }, cancellationToken: ct);
}
