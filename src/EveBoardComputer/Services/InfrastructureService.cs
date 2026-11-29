using EveBoardComputer.Esi;
using EveBoardComputer.Models;

namespace EveBoardComputer.Services;

/// <summary>
/// Service for routes, industry, sovereignty, dogma, and loyalty store endpoints.
/// </summary>
public sealed class InfrastructureService
{
    private readonly EsiClient _client;

    public InfrastructureService(EsiClient client) => _client = client;

    public Task<List<long>?> GetRouteAsync(long originId, long destinationId, CancellationToken ct = default)
        => GetRouteAsync(originId, destinationId, "shortest", null, ct);

    /// <summary>
    /// Route via POST /route (the GET form 404s under current compatibility
    /// dates). flag keeps the legacy names: shortest, secure, insecure.
    /// </summary>
    public async Task<List<long>?> GetRouteAsync(long originId, long destinationId, string flag, IReadOnlyCollection<long>? avoid, CancellationToken ct = default)
    {
        var preference = flag?.Trim().ToLowerInvariant() switch
        {
            "shortest" => "Shorter",
            "secure" => "Safer",
            "insecure" => "LessSecure",
            _ => throw new ArgumentException("flag must be 'shortest', 'secure' or 'insecure'.", nameof(flag))
        };
        var body = new RouteRequest
        {
            Preference = preference,
            AvoidSystems = avoid is { Count: > 0 } ? avoid.ToList() : null
        };
        var result = await _client.PostAsync<RouteResponse>($"/route/{originId}/{destinationId}", body, ct);
        return result?.Route;
    }

    public Task<List<IndustryFacility>?> GetIndustryFacilitiesAsync(CancellationToken ct = default)
        => _client.GetAsync<List<IndustryFacility>>("/industry/facilities/", ct);

    public Task<List<IndustrySystem>?> GetIndustrySystemsAsync(CancellationToken ct = default)
        => _client.GetAsync<List<IndustrySystem>>("/industry/systems/", ct);

    /// <summary>Sovereignty owner, hub, vulnerability window and development for every K-space system.</summary>
    public async Task<List<SovereigntySystem>?> GetSovereigntySystemsAsync(CancellationToken ct = default)
        => (await _client.GetAsync<SovereigntySystemsResponse>("/sovereignty/systems", ct))?.SolarSystems;

    public Task<List<long>?> GetDogmaAttributesAsync(CancellationToken ct = default)
        => _client.GetAsync<List<long>>("/dogma/attributes/", ct);

    public Task<DogmaAttributeDetail?> GetDogmaAttributeAsync(long attributeId, CancellationToken ct = default)
        => _client.GetAsync<DogmaAttributeDetail>($"/dogma/attributes/{attributeId}/", ct);

    public Task<List<long>?> GetDogmaEffectsAsync(CancellationToken ct = default)
        => _client.GetAsync<List<long>>("/dogma/effects/", ct);

    public Task<DogmaEffectDetail?> GetDogmaEffectAsync(long effectId, CancellationToken ct = default)
        => _client.GetAsync<DogmaEffectDetail>($"/dogma/effects/{effectId}/", ct);

    public Task<List<LoyaltyStoreOffer>?> GetLoyaltyStoreOffersAsync(long corporationId, CancellationToken ct = default)
        => _client.GetAsync<List<LoyaltyStoreOffer>>($"/loyalty/stores/{corporationId}/offers/", ct);
}
