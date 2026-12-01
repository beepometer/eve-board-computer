using System.Text.Json;
using System.Text;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Tools;

public class CharacterToolsTests
{
    private readonly CharacterService _svc;
    private readonly UniverseService _universe;
    private readonly MockHttpMessageHandler _handler;

    public CharacterToolsTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        _svc = new CharacterService(client);
        _universe = new UniverseService(client);
    }

    [Fact]
    public async Task GetCharacter_ReturnsJson()
    {
        _handler.QueueJsonResponse(new { name = "Test Pilot", birthday = "2010-01-01T00:00:00Z", corporation_id = 98000001 });

        var result = await CharacterTools.Entity(_svc, _universe, CharacterTools.EntityKind.Character, 12345);

        Assert.Contains("Test Pilot", result);
        Assert.Contains("98000001", result);
    }

    [Fact]
    public async Task GetCharacter_WhenNotFound_ReturnsMessage()
    {
        _handler.Queue404();

        var result = await CharacterTools.Entity(_svc, _universe, CharacterTools.EntityKind.Character, 999);

        Assert.Contains("""{"status":"not_found","message":"Entity not found."}""", result);
    }

    [Fact]
    public async Task GetCharacter_OnServerError_ReturnsEsiErrorMessage()
    {
        _handler.Queue500();

        var result = await CharacterTools.Entity(_svc, _universe, CharacterTools.EntityKind.Character, 999);

        Assert.StartsWith("ESI request failed", result);
        Assert.Contains("500", result);
    }

    [Fact]
    public async Task GetCharacterAffiliations_ReturnsJson()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { character_id = 12345, corporation_id = 98000001, alliance_id = 99000001 }
        });

        var result = await CharacterTools.GetCharacterAffiliations(_svc, "12345", CancellationToken.None);

        Assert.Contains("12345", result);
        Assert.Contains("98000001", result);
    }

    [Fact]
    public async Task GetCharacterAffiliations_InvalidId_ReturnsErrorMessage()
    {
        var result = await CharacterTools.GetCharacterAffiliations(_svc, "12345,abc,67890", CancellationToken.None);

        Assert.Contains("Invalid character ID: 'abc'", result);
    }

    [Fact]
    public async Task GetCharacterAffiliations_TooManyIds_ReturnsErrorMessage()
    {
        var ids = string.Join(',', Enumerable.Range(1, 1001));

        var result = await CharacterTools.GetCharacterAffiliations(_svc, ids, CancellationToken.None);

        Assert.Contains("Too many character IDs", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task GetCorporation_ReturnsJson()
    {
        _handler.QueueJsonResponse(new { name = "Test Corp", ticker = "TCOR", member_count = 42 });

        var result = await CharacterTools.Entity(_svc, _universe, CharacterTools.EntityKind.Corporation, 98000001);

        Assert.Contains("Test Corp", result);
        Assert.Contains("42", result);
    }

    [Fact]
    public async Task GetCorporation_WhenNotFound_ReturnsMessage()
    {
        _handler.Queue404();

        var result = await CharacterTools.Entity(_svc, _universe, CharacterTools.EntityKind.Corporation, 999);

        Assert.Contains("""{"status":"not_found","message":"Entity not found."}""", result);
    }

    [Fact]
    public async Task GetAlliance_ReturnsAllianceJson()
    {
        _handler.QueueJsonResponse(new { name = "Test Alliance", ticker = "TALI" });

        var result = await CharacterTools.Entity(_svc, _universe, CharacterTools.EntityKind.Alliance, 99000001);

        Assert.Contains("Test Alliance", result);
    }

    [Fact]
    public async Task GetAlliance_WhenNotFound_ReturnsMessage()
    {
        _handler.Queue404();

        var result = await CharacterTools.Entity(_svc, _universe, CharacterTools.EntityKind.Alliance, 999);

        Assert.Contains("""{"status":"not_found","message":"Entity not found."}""", result);
    }

    [Fact]
    public async Task GetAllianceCorporations_ReturnsCorporationIds()
    {
        _handler.QueueJsonResponse(new[] { 98000001L, 98000002L });

        var result = await CharacterTools.Entity(_svc, _universe, CharacterTools.EntityKind.Alliance, 99000001, detail: "members");

        Assert.Contains("98000001", result);
    }

    [Fact]
    public async Task Entity_PagesAnOversizedBioAsUntrustedText()
    {
        var bio = string.Concat(Enumerable.Repeat("飛🚀", 1500));
        _handler.QueueJsonResponse(new { name = "Test Pilot", description = bio }, expiresIn: TimeSpan.FromMinutes(1));
        var reconstructed = new StringBuilder();
        string? cursor = null;
        do
        {
            var json = await CharacterTools.Entity(_svc, _universe, CharacterTools.EntityKind.Character, 12345, "bio", cursor: cursor);
            Assert.InRange(Encoding.UTF8.GetByteCount(json), 1, 8192);
            using var result = JsonDocument.Parse(json);
            var page = result.RootElement;
            Assert.True(page.GetProperty("untrusted").GetBoolean());
            Assert.Equal(reconstructed.Length, page.GetProperty("offset").GetInt32());
            reconstructed.Append(page.GetProperty("data").GetString());
            cursor = page.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
        } while (cursor is not null);
        Assert.Equal(bio, reconstructed.ToString());
        Assert.Single(_handler.Requests);
    }
}
