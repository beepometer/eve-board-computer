using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using System.Text.Json;

namespace EveBoardComputer.Tests.Tools;

public class GameplayToolsTests
{
    private readonly GameplayService _svc;
    private readonly MockHttpMessageHandler _handler;

    public GameplayToolsTests()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        _svc = new GameplayService(client);
    }

    [Fact]
    public async Task GetServerStatus_ReturnsJson()
    {
        _handler.QueueJsonResponse(new { players = 25000, server_version = "2134567" });

        var result = await GameplayTools.GetServerStatus(_svc, CancellationToken.None);

        Assert.Contains("25000", result);
    }

    [Fact]
    public async Task GetServerStatus_WhenEsiIsDown_ReturnsEsiErrorMessage()
    {
        _handler.Queue500();

        var result = await GameplayTools.GetServerStatus(_svc, CancellationToken.None);

        Assert.StartsWith("ESI request failed", result);
        Assert.Contains("500", result);
    }

    [Fact]
    public async Task GetKillmail_ReturnsKillmailJson()
    {
        _handler.QueueJsonResponse(new
        {
            killmail_id = 12345,
            killmail_time = "2024-01-01T12:00:00Z",
            solar_system_id = 30000142
        });

        var result = await GameplayTools.GetKillmail(_svc, 12345, ValidHash, CancellationToken.None);

        Assert.Contains("12345", result);
        Assert.Contains("30000142", result);
    }

    private const string ValidHash = "a1b2c3d4e5f6a7b8c9d0a1b2c3d4e5f6a7b8c9d0";

    [Fact]
    public async Task InsurancePrices_RoundsCostAndPayout()
    {
        _handler.QueueJsonResponse(new[] { new { type_id = 587, levels = new[]
        {
            new { name = "Basic", cost = 120514.09999999999, payout = 1931999.9999999998 }
        } } });
        using var result = JsonDocument.Parse(await GameplayTools.GetInsurancePrices(_svc, "587"));
        var level = result.RootElement.GetProperty("prices")[0].GetProperty("levels")[0];
        Assert.Equal("120514.1", level.GetProperty("cost").GetRawText());
        Assert.Equal("1932000", level.GetProperty("payout").GetRawText());
    }

    [Fact]
    public async Task GetKillmail_WhenNotFound_ReturnsMessage()
    {
        _handler.Queue404();

        var result = await GameplayTools.GetKillmail(_svc, 999, ValidHash, CancellationToken.None);

        Assert.Contains("""{"status":"not_found","message":"Killmail not found."}""", result);
    }

    [Fact]
    public async Task GetKillmail_InvalidHash_IsRejectedWithoutHttpCall()
    {
        var result = await GameplayTools.GetKillmail(_svc, 999, "../status/?x=", CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task GetWars_ReturnsWarIds()
    {
        _handler.QueueJsonResponse(new[] { 1000L, 999L });

        var result = await GameplayTools.War(_svc);

        Assert.Contains("1000", result);
    }

    [Fact]
    public async Task War_PagesWithinAndAcrossEsiPages()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { killmail_id = 11, killmail_hash = ValidHash },
            new { killmail_id = 12, killmail_hash = ValidHash }
        }, expiresIn: TimeSpan.FromMinutes(1), pages: 2);
        _handler.QueueJsonResponse(new[] { new { killmail_id = 10, killmail_hash = ValidHash } }, pages: 2);

        string? cursor = null;
        foreach (var (killmailId, sourcePage) in new[] { (12, 1), (11, 1), (10, 2) })
        {
            using var result = JsonDocument.Parse(await GameplayTools.War(_svc, 77, "killmails", limit: 1, cursor: cursor));
            var page = result.RootElement;
            Assert.Equal(sourcePage, page.GetProperty("summary").GetProperty("upstream_page").GetInt32());
            Assert.Equal(2, page.GetProperty("summary").GetProperty("total_pages").GetInt32());
            Assert.False(page.TryGetProperty("total", out _));
            var row = Assert.Single(page.GetProperty("data").EnumerateArray());
            Assert.Equal(killmailId, row.GetProperty("killmail_id").GetInt32());
            Assert.Equal(ValidHash, row.GetProperty("killmail_hash").GetString());
            cursor = page.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
        }
        Assert.Null(cursor);
        Assert.Collection(_handler.Requests,
            first => Assert.Contains("page=1", first.RequestUri!.Query),
            last => Assert.Contains("page=2", last.RequestUri!.Query));
    }

    [Fact]
    public async Task War_ListKeepsTheBeforeIdFilterAcrossDisplayPages()
    {
        _handler.QueueJsonResponse(new[] { 999L, 998L, 997L }, expiresIn: TimeSpan.FromMinutes(1));
        using var first = JsonDocument.Parse(await GameplayTools.War(_svc, maxWarId: 1000, limit: 2));
        var cursor = first.RootElement.GetProperty("next_cursor").GetString();
        Assert.Contains("Invalid parameter", await GameplayTools.War(_svc, maxWarId: 999, cursor: cursor));
        using var last = JsonDocument.Parse(await GameplayTools.War(_svc, maxWarId: 1000, cursor: cursor));
        Assert.Equal(997, Assert.Single(last.RootElement.GetProperty("data").EnumerateArray()).GetInt64());
        Assert.Contains("max_war_id=1000", Assert.Single(_handler.Requests).RequestUri!.Query);
    }

    [Fact]
    public async Task GetIncursions_ReturnsIncursionList()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { constellation_id = 20000001, state = "established" }
        });

        var result = await GameplayTools.GetIncursions(_svc, CancellationToken.None);

        Assert.Contains("established", result);
    }
}
