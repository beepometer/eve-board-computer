using System.Text;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Tests.Auth;

public sealed class AuthTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eve-auth-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private static string Jwt(object payload)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\"}"))}.{B64(JsonSerializer.SerializeToUtf8Bytes(payload))}.sig";
    }

    [Fact]
    public void JwtClaims_ReadsCharacterAndScopes()
    {
        var token = Jwt(new
        {
            iss = "https://login.eveonline.com",
            aud = new[] { "client-123", "EVE Online" },
            sub = "CHARACTER:EVE:90000001",
            name = "Test Pilot",
            scp = new[] { "esi-skills.read_skills.v1", "esi-wallet.read_character_wallet.v1" }
        });

        var claims = JwtClaims.Parse(token, "client-123");

        Assert.Equal(90000001, claims.CharacterId);
        Assert.Equal("Test Pilot", claims.Name);
        Assert.Equal(2, claims.Scopes.Count);
    }

    [Fact]
    public void JwtClaims_SingleScopeAsString()
    {
        var token = Jwt(new { iss = "login.eveonline.com", aud = "client-123", sub = "CHARACTER:EVE:1", name = "X", scp = "publicData" });

        Assert.Equal(["publicData"], JwtClaims.Parse(token, "client-123").Scopes);
    }

    [Theory]
    [InlineData("https://evil.example", "client-123", "CHARACTER:EVE:1")]
    [InlineData("https://login.eveonline.com", "other-app", "CHARACTER:EVE:1")]
    [InlineData("https://login.eveonline.com", "client-123", "CORPORATION:EVE:1")]
    public void JwtClaims_RejectsWrongIssuerAudienceOrSubject(string iss, string aud, string sub)
    {
        var token = Jwt(new { iss, aud = new[] { aud }, sub, name = "X" });

        Assert.Throws<SsoException>(() => JwtClaims.Parse(token, "client-123"));
    }

    [Fact]
    public void TokenStore_RoundTripsEncrypted()
    {
        var store = new TokenStore(new SsoOptions { TokenFile = Path.Combine(_dir, "tokens.bin") });
        store.Upsert(new StoredCharacter(1, "Alpha", "refresh-secret-1", ["a"], DateTimeOffset.UtcNow));
        store.Upsert(new StoredCharacter(2, "Beta", "refresh-secret-2", ["b"], DateTimeOffset.UtcNow));
        store.Upsert(new StoredCharacter(1, "Alpha", "refresh-secret-1b", ["a"], DateTimeOffset.UtcNow));

        var all = store.Load();
        Assert.Equal(2, all.Count);
        Assert.Equal("refresh-secret-1b", all.Single(c => c.CharacterId == 1).RefreshToken);

        // Not readable as plain text on disk
        var raw = File.ReadAllBytes(store.FilePath);
        Assert.DoesNotContain("refresh-secret", Encoding.UTF8.GetString(raw));
        Assert.DoesNotContain("refresh-secret", Encoding.Unicode.GetString(raw));

        Assert.True(store.Remove(2));
        Assert.Single(store.Load());
    }

    [Fact]
    public async Task EsiClient_SendsBearerAndCachesPerCharacter()
    {
        var (client, handler) = TestEsiClientFactory.Create();
        handler.QueueJsonResponse(new { name = "A" }, expiresIn: TimeSpan.FromMinutes(5));
        handler.QueueJsonResponse(new { name = "B" }, expiresIn: TimeSpan.FromMinutes(5));

        var a = await client.GetAsync<JsonElement>("/corporations/1/wallets/", new EsiAuth(1, "token-a"));
        var b = await client.GetAsync<JsonElement>("/corporations/1/wallets/", new EsiAuth(2, "token-b"));
        var aAgain = await client.GetAsync<JsonElement>("/corporations/1/wallets/", new EsiAuth(1, "token-a"));

        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization!.Scheme);
        Assert.Equal("token-a", handler.Requests[0].Headers.Authorization!.Parameter);
        Assert.Equal(2, handler.Requests.Count); // second call for char 1 came from cache
        Assert.Equal("A", a.GetProperty("name").GetString());
        Assert.Equal("B", b.GetProperty("name").GetString());
        Assert.Equal("A", aAgain.GetProperty("name").GetString());
    }

    [Fact]
    public void Eft_FormatsSlotsChargesAndBays()
    {
        var types = new Dictionary<long, CharacterDataService.TypeMeta>
        {
            [587] = new(587, "Rifter", 25, "Frigate", 6, null),
            [484] = new(484, "125mm Gatling AutoCannon I", 55, "Projectile Weapon", 7, null),
            [178] = new(178, "EMP S", 83, "Projectile Ammo", 8, null),
            [5973] = new(5973, "5MN Microwarpdrive I", 46, "Propulsion Module", 7, null),
            [2046] = new(2046, "Damage Control I", 60, "Damage Control", 7, null),
            [2454] = new(2454, "Hobgoblin I", 100, "Combat Drone", 18, null),
        };
        var items = new[]
        {
            new Eft.FitItem(484, "HiSlot1", 1),
            new Eft.FitItem(178, "HiSlot1", 100),
            new Eft.FitItem(484, "HiSlot0", 1),
            new Eft.FitItem(5973, "MedSlot0", 1),
            new Eft.FitItem(2046, "LoSlot0", 1),
            new Eft.FitItem(2454, "DroneBay", 2),
            new Eft.FitItem(178, "Cargo", 500),
        };

        var eft = Eft.Format("Rifter", "PvE", items, types);

        Assert.StartsWith("[Rifter, PvE]\nDamage Control I\n\n5MN Microwarpdrive I\n\n125mm Gatling AutoCannon I\n125mm Gatling AutoCannon I, EMP S\n", eft);
        Assert.Contains("Hobgoblin I x2", eft);
        Assert.Contains("EMP S x500", eft);
    }

    [Fact]
    public void DefaultScopes_IncludeActionScopes()
        => Assert.Contains("esi-ui.write_waypoint.v1", SsoOptions.DefaultScopes);

    [Fact]
    public void ReadScopes_ContainNoWriteScopes()
    {
        string[] forbidden = ["send_mail", "organize_mail", "respond_calendar", "write_fleet", "write_contacts", "write_fittings", "open_window", "write_waypoint"];

        Assert.DoesNotContain(SsoOptions.DefaultReadScopes, s => forbidden.Any(f => s.Contains(f)));
    }
}
