using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Dogma;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using EveBoardComputer.WebUi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Tools;

/// <summary>In-game action and character tools against a mocked ESI with a fake logged-in pilot.</summary>
public sealed class ActionToolsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "evebc-actions-" + Guid.NewGuid().ToString("N"));
    private readonly MockHttpMessageHandler _handler;
    private readonly CharacterDataService _me;
    private readonly EveSsoService _sso;
    private readonly TokenStore _tokens;
    private readonly SearchService _search;
    private readonly SdeService _sde;

    public ActionToolsTests() : this(SsoOptions.DefaultReadScopes.Concat(SsoOptions.ActionScopes).ToList()) { }

    private ActionToolsTests(List<string> scopes)
    {
        DataPathOptions.CreatePrivateDirectory(_dir);
        var (client, handler) = TestEsiClientFactory.Create();
        _handler = handler;
        var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(_dir, "tokens.bin") };
        _tokens = new TokenStore(options);
        _tokens.Upsert(new StoredCharacter(90000001, "Test Pilot", "refresh", scopes, DateTimeOffset.UtcNow));
        _sso = new EveSsoService(options, _tokens, new HttpClient(), NullLogger<EveSsoService>.Instance);
        _sso.SeedAccessToken(90000001, "access-token", TimeSpan.FromMinutes(20));
        _search = new SearchService(client);
        _me = new CharacterDataService(client, _sso, new UniverseService(client), _search, new MarketService(client));
        _sde = new SdeService(new SdeOptions { Path = Path.Combine(_dir, "no-sde") }, NullLogger<SdeService>.Instance);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "failed")]
    [InlineData(HttpStatusCode.BadGateway, "outcome_unconfirmed")]
    public async Task FleetInvitePreservesCompletedAndUnattemptedTargetsWhenEsiFails(HttpStatusCode status, string resultStatus)
    {
        _handler.QueueJsonResponse(new { fleet_id = 80, role = "fleet_commander" })
            .QueueJsonResponse(new { characters = new[] {
                new { id = 1, name = "Demo Pilot One" }, new { id = 2, name = "Demo Pilot Two" },
                new { id = 3, name = "Demo Pilot Three" } } })
            .QueueJsonResponse(new { })
            .QueueResponse(status, new { error = "Invite did not return success" });

        using var result = JsonDocument.Parse(await ActionTools.FleetWrite(_me, _sso, _search, "invite",
            "Demo Pilot One, demo pilot one, Demo Pilot Two, Demo Pilot Three, Demo Pilot Missing"));
        var rows = result.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(["completed", resultStatus, "unattempted", "not_found"], rows.Select(r => r.GetProperty("Status").GetString()));
        Assert.Equal([true, true, false, false], rows.Select(r => r.GetProperty("Attempted").GetBoolean()));
        Assert.Equal(2, _handler.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("/fleets/80/members")));
    }

    [Fact]
    public async Task OversizedWriteBatchesAreRejectedBeforeCallingEsi()
    {
        var names = string.Join(',', Enumerable.Range(1, 26).Select(i => $"Pilot {i}"));
        Assert.Contains("25 names", await ActionTools.FleetWrite(_me, _sso, _search, "kick", names));
        Assert.Contains("25 names", await ActionTools.SetContact(_me, _sso, _search, names));
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public async Task ContactAddRequiresExplicitFiniteStanding(double? standing)
    {
        _handler.QueueJsonResponse(new { characters = new[] { new { id = 90000002, name = "Contact" } } })
            .QueueResponse(HttpStatusCode.NoContent);

        var result = standing is null ? await ActionTools.SetContact(_me, _sso, _search, "Contact")
            : await ActionTools.SetContact(_me, _sso, _search, "Contact", standing.Value);

        Assert.Contains("standing is required and must be a finite number", result);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("mail", "timeout")]
    [InlineData("mail", "network")]
    [InlineData("mail", "gateway")]
    [InlineData("mail", "forbidden")]
    [InlineData("contact", "timeout")]
    [InlineData("contact", "network")]
    [InlineData("contact", "gateway")]
    [InlineData("contact", "forbidden")]
    [InlineData("calendar", "timeout")]
    [InlineData("calendar", "network")]
    [InlineData("calendar", "gateway")]
    [InlineData("calendar", "forbidden")]
    public async Task InGameWriteErrorsDistinguishUnconfirmedOutcomes(string tool, string failure)
    {
        if (tool != "calendar")
            _handler.QueueJsonResponse(new { characters = new[] { new { id = 90000002, name = "Contact" } } });
        _handler.QueueResponse(failure == "forbidden" ? HttpStatusCode.Forbidden : HttpStatusCode.BadGateway);
        _handler.BeforeResponse = (request, _) => request.RequestUri!.AbsolutePath.TrimEnd('/') == "/universe/ids" ? Task.CompletedTask
            : failure switch
            {
                "timeout" => Task.FromException(new TaskCanceledException()),
                "network" => Task.FromException(new HttpRequestException()),
                _ => Task.CompletedTask
            };

        var (result, failed) = await ToolRunner.WithErrorTrackingAsync(async () => tool switch
        {
            "mail" => await ActionTools.SendMail(_me, _sso, _search, "Contact", "Hello", "Test"),
            "contact" => await ActionTools.SetContact(_me, _sso, _search, "Contact", 7),
            _ => await ActionTools.RespondToCalendar(_me, _sso, 10, "accepted")
        });

        Assert.True(failed);
        Assert.Single(_handler.Requests, request => request.RequestUri!.AbsolutePath.StartsWith("/characters/"));
        if (failure == "forbidden")
        {
            Assert.Contains("403", result);
            Assert.DoesNotContain("outcome_unconfirmed", result);
        }
        else
        {
            using var json = JsonDocument.Parse(result);
            Assert.Equal("outcome_unconfirmed", json.RootElement.GetProperty("status").GetString());
            Assert.Contains("in game before retrying", json.RootElement.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task RecipientLookupFailureDoesNotClaimAnUnconfirmedSend()
    {
        _handler.QueueResponse(HttpStatusCode.BadGateway);

        var result = await ActionTools.SendMail(_me, _sso, _search, "Contact", "Hello", "Test");

        Assert.Contains("502", result);
        Assert.DoesNotContain("outcome_unconfirmed", result);
        Assert.Single(_handler.Requests);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(21)]
    public async Task ContactRemovalLimitsDistinctResolvedIds(int distinct)
    {
        var names = Enumerable.Range(1, 21).Select(i => $"Contact {i}").ToArray();
        _handler.QueueJsonResponse(new
        {
            characters = names.Select((name, index) => new { name, id = 90000002 + index % distinct }).ToArray()
        }).QueueResponse(HttpStatusCode.NoContent);

        var result = await ActionTools.SetContact(_me, _sso, _search, string.Join(',', names), remove: true);
        if (distinct == 21)
        {
            Assert.Contains("20 distinct contacts", result);
            Assert.Single(_handler.Requests);
        }
        else
        {
            using var json = JsonDocument.Parse(result);
            Assert.Equal(20, json.RootElement.GetProperty("affected").GetInt32());
            Assert.Equal(HttpMethod.Delete, _handler.LastRequest.Method);
            Assert.Equal("?contact_ids=" + string.Join(',', Enumerable.Range(90000002, 20)) + "&datasource=tranquility",
                _handler.LastRequest.RequestUri!.Query);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContactRemovalRejectsReplacedGrantAfterLookupOrBeforeRetry(bool duringRetry)
    {
        const string contact = "Demo Contact";
        _handler.QueueJsonResponse(new { characters = new[] { new { id = 90000002, name = contact } } });
        if (duringRetry) _handler.Queue429();
        _handler.BeforeResponse = (request, _) =>
        {
            if (duringRetry != (request.Method == HttpMethod.Delete)) return Task.CompletedTask;
            var pilot = _me.ResolveCharacter(null);
            Assert.True(_sso.Logout(pilot.CharacterId));
            _tokens.Upsert(pilot with { GrantId = Guid.NewGuid(), RefreshToken = "replacement-refresh" });
            _sso.SeedAccessToken(pilot.CharacterId, "replacement-access", TimeSpan.FromMinutes(20));
            return Task.CompletedTask;
        };

        var result = await ActionTools.SetContact(_me, _sso, _search, contact, remove: true);

        Assert.Equal("Pilot login changed.", result);
        Assert.Equal(duringRetry ? 1 : 0, _handler.Requests.Count(r => r.Method == HttpMethod.Delete));
        Assert.DoesNotContain(_handler.Requests, r => r.Headers.Authorization?.Parameter == "replacement-access");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task History_ReportsAvailableComponentsFromPartialCaptures()
    {
        using var data = new FakeSde();
        var captureStore = new EveBoardComputer.Computer.HistoryStore(new EveBoardComputer.Computer.ComputerOptions { DataPath = Path.Combine(_dir, "captures") });
        var history = new EveBoardComputer.Computer.HistoryStore(new EveBoardComputer.Computer.ComputerOptions { DataPath = Path.Combine(_dir, "archive") });
        var pilot = _me.ResolveCharacter(null);

        async Task<EveBoardComputer.Computer.Snapshot> Capture(bool wallet, bool assets)
        {
            if (wallet) _handler.QueueJsonResponse(100_000_000);
            else _handler.QueueResponse(HttpStatusCode.Forbidden);
            _handler.Queue404().Queue404().Queue404(); // skills, location, ship
            if (assets)
                _handler.QueueJsonResponse(new[] { new { item_id = 1, type_id = 587, quantity = 1 } });
            else
                _handler.Queue500();
            _handler.QueueJsonResponse(new[]
            {
                new { order_id = 1, type_id = 587, volume_remain = 2, is_buy_order = false, escrow = 0, is_corporation = false },
                new { order_id = 2, type_id = 587, volume_remain = 3, is_buy_order = true, escrow = 50_000_000, is_corporation = false },
                new { order_id = 3, type_id = 587, volume_remain = 9, is_buy_order = false, escrow = 0, is_corporation = true }
            });
            _handler.QueueJsonResponse(new[] { new { type_id = 587, adjusted_price = 900_000_000 } });
            _handler.QueueJsonResponse(Array.Empty<object>()); // fills
            _handler.QueueJsonResponse(Array.Empty<object>()); // journal
            return await EveBoardComputer.Computer.HistoryStore.CaptureAsync(captureStore, _me, pilot, default);
        }

        var complete = await Capture(wallet: true, assets: true);
        var walletOnly = await Capture(wallet: true, assets: false);
        var assetsOnly = await Capture(wallet: false, assets: true);
        var now = DateTime.UtcNow;
        history.Add(complete with { Time = now.AddDays(-2) });
        history.Add(walletOnly with { Time = now.AddDays(-1) });
        history.Add(assetsOnly with { Time = now });

        using var result = System.Text.Json.JsonDocument.Parse(await HistoryTools.History(history, _me, data.Service));
        var root = result.RootElement;
        var net = root.GetProperty("net_worth");
        Assert.True(net.GetProperty("partial").GetBoolean());
        Assert.False(net.TryGetProperty("change", out _));
        Assert.False(net.TryGetProperty("now", out _));
        var rows = root.GetProperty("worth_by_day");
        Assert.Equal(2_850_000_000, rows[0].GetProperty("worth").GetDouble());
        Assert.Equal(50_000_000, rows[0].GetProperty("buy_escrow").GetDouble());
        Assert.Equal(1_800_000_000, rows[0].GetProperty("sell_stock").GetDouble());
        Assert.Equal(100_000_000, rows[1].GetProperty("wallet").GetDouble());
        Assert.False(rows[1].TryGetProperty("assets", out _));
        Assert.True(rows[1].GetProperty("partial").GetBoolean());
        Assert.Equal(900_000_000, rows[2].GetProperty("assets").GetDouble());
        Assert.False(rows[2].TryGetProperty("wallet", out _));
    }

    private static object JitaIds() => new
    {
        systems = new[] { new { id = 30000142, name = "Jita" } },
        corporations = new[] { new { id = 383768304, name = "Jita" } }
    };

    [Fact]
    public async Task Orders_DisclosesCoverageAndKeepsKnownUndercuts()
    {
        var now = DateTime.UtcNow;
        _handler.QueueJsonResponse(new[]
        {
            new { type_id = 1, order_id = 1, price = 10, location_id = 60003760, region_id = 10000002,
                issued = now, duration = 1, volume_remain = 10, is_buy_order = false, range = "station" },
            new { type_id = 1, order_id = 2, price = 10, location_id = 60003760, region_id = 10000002,
                issued = now, duration = 1, volume_remain = 10, is_buy_order = true, range = "region" }
        });
        _handler.QueueJsonResponse(new[] { new { order_id = 100, price = 9, location_id = 60003760,
            issued = now, duration = 1, volume_remain = 100 } }, pages: 4);
        _handler.QueueJsonResponse(Array.Empty<object>(), pages: 4);
        _handler.QueueJsonResponse(Array.Empty<object>(), pages: 4);
        _handler.QueueJsonResponse(Array.Empty<object>()); // names

        var trading = new TradingOrderService(_me, _sso, new HistoryStore(new ComputerOptions { DataPath = _dir }));
        using var result = JsonDocument.Parse(await MeTools.Orders(_me, trading));
        var rows = result.RootElement.GetProperty("data");
        Assert.Equal("partial", rows[0].GetProperty("coverage").GetString());
        Assert.Equal("undercut", rows[0].GetProperty("status").GetString());
        Assert.False(rows[0].TryGetProperty("rival_price", out _));
        Assert.False(rows[0].TryGetProperty("suggested", out _));
        Assert.Equal("unchecked", rows[1].GetProperty("coverage").GetString());
        Assert.Equal("unknown", rows[1].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Orders_FocusKeepsPilotTotalsAndOpenParametersDoNotApplyToClosedOrders()
    {
        var trading = new TradingOrderService(_me, _sso, new HistoryStore(new ComputerOptions { DataPath = _dir }));
        var invalid = await MeTools.Orders(_me, trading, view: MeTools.OrdersView.Closed, orderId: 2);
        Assert.StartsWith("Invalid parameter", invalid);
        Assert.Empty(_handler.Requests);

        _handler.QueueJsonResponse(Enumerable.Range(1, 2).Select(id => new
        {
            order_id = id, type_id = 34, is_buy_order = true, range = "region", price = 5,
            location_id = 60003760, issued = DateTime.UtcNow, duration = 30, volume_remain = 5
        })).QueueJsonResponse(Array.Empty<object>());
        using var result = JsonDocument.Parse(await MeTools.Orders(_me, trading, orderId: 2, buyExitPrice: 6));
        var root = result.RootElement;
        Assert.Equal(2, root.GetProperty("summary").GetProperty("open_orders").GetInt32());
        Assert.Equal(2, Assert.Single(root.GetProperty("data").EnumerateArray()).GetProperty("order_id").GetInt64());
    }

    [Fact]
    public async Task KillmailValuation_IncludesDroppedAndDestroyedNestedCargo()
    {
        using var sde = new FakeSde(tamaSecurity: 0.0346);
        _handler.QueueJsonResponse(new[] { new { killmail_id = 1, killmail_hash = new string('a', 40) } });
        _handler.QueueJsonResponse(new[] { new { type_id = 587, average_price = 100 }, new { type_id = 34, average_price = 10 } });
        _handler.QueueJsonResponse(new
        {
            killmail_id = 1, solar_system_id = 30002813,
            victim = new { character_id = 90000001, ship_type_id = 587, items = new[]
            {
                new { item_type_id = 34, quantity_dropped = 1, items = new[]
                {
                    new { item_type_id = 34, quantity_destroyed = 2, items = new[]
                    {
                        new { item_type_id = 34, quantity_dropped = 3, quantity_destroyed = 4 }
                    } }
                } }
            } }
        });
        _handler.QueueJsonResponse(Array.Empty<object>());

        using var result = JsonDocument.Parse(await AdvisorTools.Killmails(_me, new GameplayService(_me.Client), sde.Service));
        var root = result.RootElement;
        Assert.Equal(200, root.GetProperty("isk_lost").GetDouble());
        var killmail = root.GetProperty("killmails")[0];
        Assert.Equal(200, killmail.GetProperty("estimated_isk").GetDouble());
        Assert.Equal(0.1, killmail.GetProperty("security").GetDouble());
    }

    [Fact]
    public async Task MissionToolsKeepSmallPositiveSecurityVisible()
    {
        const long tama = 30002813, station = 60003760, agent = 3000123;
        using var data = new FakeSde(tamaSecurity: 0.0346);
        using (var zip = ZipFile.Open(data.Service.ZipPath, ZipArchiveMode.Update))
        using (var writer = new StreamWriter(zip.CreateEntry("epicArcs.jsonl").Open()))
            writer.WriteLine(JsonSerializer.Serialize(new { name = new { en = "Test arc" }, missions = new[] { new { agentID = agent } } }));
        var map = await data.Service.GetAsync();
        map.StationSystem[station] = tama;
        map.Divisions[1] = "Security";
        map.Agents.Add(new(agent, "Test agent", 1000035, station, 1, 1, 2, false));
        _handler.QueueJsonResponse(new { solar_system_id = tama }).QueueJsonResponse(Array.Empty<object>())
            .QueueJsonResponse(new { skills = Array.Empty<object>() }).QueueJsonResponse(new { charisma = 19 })
            .QueueJsonResponse(new { solar_system_id = tama });

        using var agents = JsonDocument.Parse(await StrategyTools.FindAgents(data.Service, _me, highSecOnly: false));
        using var arcs = JsonDocument.Parse(await WorldTools.EpicArcs(data.Service, new EpicArcStore(data.Service), _me, _search));

        Assert.Equal(0.1, agents.RootElement.GetProperty("agents")[0].GetProperty("security").GetDouble());
        Assert.Equal(0.1, arcs.RootElement.GetProperty("arcs")[0].GetProperty("security").GetDouble());
    }

    [Fact]
    public async Task SkillAndRemapPlans_UseExactTechNamesAndExplicitSkillLevels()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[100] = new("Heavy Pulse Laser I", 1, true, 1);
        sde.Types[101] = new("Heavy Pulse Laser II", 1, true, 1);
        sde.Types[110] = new("Energy Turrets", 2, true, 1);
        sde.Types[111] = new("Pulse Specialization", 2, true, 1);
        sde.Types[112] = new("Drones", 2, true, 1);
        sde.Skills[110] = new(1, 167, 168);
        sde.Skills[111] = new(2, 167, 168);
        sde.Skills[112] = new(1, 166, 167);
        sde.AlphaCaps[112] = 5;
        sde.Requirements[100] = [new(110, 2)];
        sde.Requirements[101] = [new(111, 3)];
        sde.Index();
        var attributes = new { charisma = 20, intelligence = 20, memory = 20, perception = 20, willpower = 20 };
        var skills = new { total_sp = 250, skills = new[] { new
        {
            skill_id = 112, active_skill_level = 1, trained_skill_level = 1, skillpoints_in_skill = 250
        } } };
        _handler.QueueJsonResponse(attributes).QueueJsonResponse(Array.Empty<long>()).QueueJsonResponse(skills);

        using var remap = JsonDocument.Parse(await AdvisorTools.RemapPlan(data.Service, _me,
            "Heavy Pulse Laser I, Heavy Pulse Laser II, Drones IV"));
        var expected = SkillPlanner.SpForLevel(1, 2) + SkillPlanner.SpForLevel(2, 3) + SkillPlanner.SpForLevel(1, 4) - 250;
        Assert.Equal(expected, remap.RootElement.GetProperty("sp").GetInt64());

        _handler.QueueJsonResponse(skills).QueueJsonResponse(attributes);
        using var plan = JsonDocument.Parse(await SkillPlanTools.SkillPlan(data.Service, _me,
            "Heavy Pulse Laser I, Heavy Pulse Laser II, Drones IV"));
        Assert.Equal("Test Pilot", plan.RootElement.GetProperty("character").GetString());
        Assert.Equal(expected, plan.RootElement.GetProperty("training").GetProperty("sp").GetInt64());
        Assert.Equal(new[] { "Heavy Pulse Laser I", "Heavy Pulse Laser II", "Drones IV" },
            plan.RootElement.GetProperty("targets").EnumerateArray().Select(target => target.GetProperty("target").GetString()));

        Assert.Equal((100L, "Heavy Pulse Laser I", (int?)null), SkillTarget.Resolve(sde, "Heavy Pulse Laser I")!.Value);
        Assert.Equal((101L, "Heavy Pulse Laser II", (int?)null), SkillTarget.Resolve(sde, "Heavy Pulse Laser II")!.Value);
        Assert.Equal((112L, "Drones", (int?)4), SkillTarget.Resolve(sde, "Drones IV")!.Value);
    }

    [Theory]
    [InlineData(20, 20, 21, 19, true, "1h 15m")]
    [InlineData(23, 23, 24, 23, true, "1h 5m")]
    [InlineData(17, 17, 28, 21, false, "1h 0m")]
    [InlineData(23, 23, 32, 29, false, "50m")]
    public async Task RemapPlan_ImprovesEffectiveTimeWithLegalBaseAttributesOrKeepsCurrent(
        int charisma, int intelligence, int perception, int willpower, bool improves, string currentTime)
    {
        using var data = new FakeSde();
        var sde = await AddPlanTargetAsync(data);
        sde.Skills[112] = new(1, 167, 168);
        sde.ImplantBonuses[13283] = [0, 0, 0, 1, 0];
        _handler.QueueJsonResponse(new { charisma, intelligence, memory = intelligence, perception, willpower })
            .QueueJsonResponse(new[] { 13283L })
            .QueueJsonResponse(new[] { new { skill_id = 112, level_start_sp = 100, level_end_sp = 2410 } });

        using var response = JsonDocument.Parse(await AdvisorTools.RemapPlan(data.Service, _me));
        var root = response.RootElement;
        Assert.Equal(2310, root.GetProperty("sp").GetInt64());
        Assert.Equal(currentTime, root.GetProperty("current_time").GetString());
        Assert.Equal(perception, root.GetProperty("current_attributes").GetProperty("perception").GetInt32());
        Assert.Equal(1, root.GetProperty("implant_bonus").GetProperty("perception").GetInt32());
        Assert.Equal(improves ? "remap" : "keep_current", root.GetProperty("recommendation").GetString());
        Assert.Equal(improves, root.TryGetProperty("best_remap", out var allocation));
        if (improves)
        {
            Assert.Equal(new[] { 17, 17, 17, 27, 21 }, allocation.EnumerateObject().Select(a => a.Value.GetInt32()));
            Assert.Equal("1h 0m", root.GetProperty("best_time").GetString());
            Assert.NotEqual("0m", root.GetProperty("saves").GetString());
            Assert.True(root.GetProperty("saves_pct").GetDouble() > 0);
        }
        else
        {
            Assert.Equal(currentTime, root.GetProperty("best_time").GetString());
            Assert.Equal("0m", root.GetProperty("saves").GetString());
            Assert.Equal(0, root.GetProperty("saves_pct").GetDouble());
        }
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task RemapPlanCountsOnlyRemainingQueueSp()
    {
        using var data = new FakeSde();
        var sde = await AddPlanTargetAsync(data);
        sde.Skills[112] = new(1, 167, 168);
        var now = DateTime.UtcNow;
        _handler.QueueJsonResponse(new { charisma = 19, intelligence = 19, memory = 19, perception = 20, willpower = 20 })
            .QueueJsonResponse(Array.Empty<long>())
            .QueueJsonResponse(new SkillQueueEntry[]
            {
                new() { SkillId = 112, FinishDate = now.AddHours(-1), LevelEndSp = 500 },
                new() { SkillId = 112, StartDate = now.AddDays(-1), FinishDate = now.AddDays(1), TrainingStartSp = 100, LevelEndSp = 2100 },
                new() { SkillId = 112, StartDate = now.AddDays(1), FinishDate = now.AddDays(2), LevelStartSp = 2100, LevelEndSp = 5100 }
            });

        using var result = JsonDocument.Parse(await AdvisorTools.RemapPlan(data.Service, _me));
        Assert.Equal(4000, result.RootElement.GetProperty("sp").GetInt64());
        Assert.Equal("current skill queue (2 entries)", result.RootElement.GetProperty("plan").GetString());
    }

    [Fact]
    public async Task RemapPlanRejectsMixedResolvedAndUnresolvedTargets()
    {
        using var data = new FakeSde();
        await AddPlanTargetAsync(data);
        _handler.QueueJsonResponse(new { charisma = 19, intelligence = 19, memory = 19, perception = 20, willpower = 20 })
            .QueueJsonResponse(Array.Empty<long>());

        var result = await AdvisorTools.RemapPlan(data.Service, _me, "Drones IV, Invalid Target, Another Invalid Target");

        Assert.Equal("Unresolved training targets: Invalid Target, Another Invalid Target.", result);
        Assert.DoesNotContain(_handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/skills"));
    }

    [SdeFact]
    public async Task SkillPlan_FreshPaladinUsesStartingSkillsWithoutLogin()
    {
        File.Copy(TestData.SdeZip, Path.Combine(_dir, "sde.zip"));
        var data = new SdeService(new SdeOptions { Path = _dir }, NullLogger<SdeService>.Instance);
        const string targets = "Paladin, Mega Pulse Laser II";

        // An explicit fresh request must also bypass an available login.
        using var alpha = JsonDocument.Parse(await SkillPlanTools.SkillPlan(data, _me, targets, baseline: "fresh_alpha"));
        Assert.Equal("alpha", alpha.RootElement.GetProperty("clone").GetString());
        Assert.False(alpha.RootElement.TryGetProperty("character", out _));
        _sso.Logout(90000001);

        using var omega = JsonDocument.Parse(await SkillPlanTools.SkillPlan(data, _me, targets));
        var root = omega.RootElement;
        Assert.Equal("fresh_omega", root.GetProperty("baseline").GetString());
        Assert.Equal("Amarr", root.GetProperty("empire").GetString());
        Assert.Equal(386_739, root.GetProperty("starting_sp").GetInt64());
        Assert.Equal(19, root.GetProperty("attributes").GetProperty("Charisma").GetInt32());
        Assert.False(root.TryGetProperty("character", out _));
        var training = root.GetProperty("training");
        Assert.Equal(6_586_847, training.GetProperty("sp").GetInt64());
        Assert.Equal("152d 11h", training.GetProperty("omega_time").GetString());
        Assert.Equal("omega_required", training.GetProperty("alpha_status").GetString());
        Assert.False(training.TryGetProperty("alpha_time", out _));
        var steps = root.GetProperty("steps").EnumerateArray().Select(row => row.GetProperty("skill").GetString()).ToList();
        var page = root;
        while (page.TryGetProperty("next_cursor", out var cursor))
        {
            var text = await SkillPlanTools.SkillPlan(data, _me, targets, cursor: cursor.GetString());
            Assert.True(ToolOutput.ByteCount(text) <= ToolOutput.ByteBudget);
            using var next = JsonDocument.Parse(text);
            page = next.RootElement.Clone();
            steps.AddRange(page.GetProperty("steps").EnumerateArray().Select(row => row.GetProperty("skill").GetString()));
        }
        Assert.Equal(training.GetProperty("steps").GetInt32(), steps.Distinct().Count());
        Assert.Contains("Marauders I", steps);
        Assert.Contains("Large Pulse Laser Specialization I", steps);
        Assert.DoesNotContain("Gunnery IV", steps);
        Assert.DoesNotContain("Amarr Frigate I", steps);

        using var caldari = JsonDocument.Parse(await SkillPlanTools.SkillPlan(data, _me, "Amarr Frigate I",
            baseline: "fresh_omega", empire: "caldari",
            attributes: JsonSerializer.SerializeToElement("17, 17, 17, 27, 21"),
            implants: JsonSerializer.SerializeToElement(new { willpower = 3, intelligence = 0, Charisma = 0, perception = 3, memory = 0 })));
        var caldariRoot = caldari.RootElement;
        Assert.Equal("Caldari", caldariRoot.GetProperty("empire").GetString());
        Assert.Equal(30, caldariRoot.GetProperty("attributes").GetProperty("Perception").GetInt32());
        Assert.Equal(24, caldariRoot.GetProperty("attributes").GetProperty("Willpower").GetInt32());
        var caldariTraining = caldariRoot.GetProperty("training");
        Assert.Equal(500, caldariTraining.GetProperty("sp").GetInt64());
        Assert.Equal("12m", caldariTraining.GetProperty("omega_time").GetString());
        Assert.Equal("24m", caldariTraining.GetProperty("alpha_time").GetString());
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("42", null, "Enter attributes as five comma-separated integers")]
    [InlineData("[20,20,20,20,19]", null, "Enter attributes as five comma-separated integers")]
    [InlineData("\"20,20,,20,19\"", null, "Enter attributes as five comma-separated integers")]
    [InlineData("{\"charisma\":19,\"intelligence\":20,\"memory\":20,\"perception\":20}", null, "Enter attributes as five comma-separated integers")]
    [InlineData("\"20,20,20,20,20\"", null, "Base attributes must each be 17–27 and total 99.")]
    [InlineData(null, "{\"charisma\":\"0\",\"intelligence\":0,\"memory\":0,\"perception\":0,\"willpower\":0}", "Enter implants as five comma-separated integers")]
    [InlineData(null, "\"0,0,0,6,0\"", "Implant bonuses must each be 0–5.")]
    public async Task SkillPlan_RejectsInvalidAttributesAndImplants(string? attributes, string? implants, string expected)
    {
        using var baseJson = JsonDocument.Parse(attributes ?? "null");
        using var implantJson = JsonDocument.Parse(implants ?? "null");
        var (message, failed) = await ToolRunner.WithErrorTrackingAsync(async () =>
            await SkillPlanTools.SkillPlan(_sde, _me, "Drones IV", baseline: "fresh_omega",
                attributes: baseJson.RootElement, implants: implantJson.RootElement));
        Assert.True(failed);
        Assert.Contains(expected, message);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("skills", "ESI skill data")]
    [InlineData("attributes", "ESI training attributes")]
    public async Task SkillPlan_MissingPilotDataReturnsMcpError(string route, string reason)
    {
        using var data = new FakeSde();
        await AddPlanTargetAsync(data);
        if (route == "attributes")
            _handler.QueueJsonResponse(new { total_sp = 250, skills = new[] { new
            {
                skill_id = 112, active_skill_level = 1, trained_skill_level = 1, skillpoints_in_skill = 250
            } } });
        _handler.Queue404();

        var (message, failed) = await ToolRunner.WithErrorTrackingAsync(async () =>
            await SkillPlanTools.SkillPlan(data.Service, _me, "Drones IV"));
        Assert.True(failed);
        Assert.Contains(reason, message);
        Assert.Contains("Test Pilot", message);
        Assert.EndsWith($"/{route}", _handler.LastRequest.RequestUri!.AbsolutePath.TrimEnd('/'));
    }

    [Fact]
    public async Task SkillPlan_FreeAlphaLimitSuppressesEtaEvenWhenAllLevelsAreAllowed()
    {
        using var data = new FakeSde();
        await AddPlanTargetAsync(data);
        _handler.QueueJsonResponse(new { total_sp = 250, unallocated_sp = 4_999_700, skills = new[] { new
        {
            skill_id = 112, active_skill_level = 1, trained_skill_level = 1, skillpoints_in_skill = 250
        } } });
        _handler.QueueJsonResponse(new { charisma = 19, intelligence = 20, memory = 20, perception = 20, willpower = 20 });

        using var plan = JsonDocument.Parse(await SkillPlanTools.SkillPlan(data.Service, _me, "Drones II"));
        var training = plan.RootElement.GetProperty("training");
        Assert.Equal(50, training.GetProperty("alpha_free_sp_remaining").GetInt64());
        Assert.Equal("free_sp_limit", training.GetProperty("alpha_status").GetString());
        Assert.False(training.TryGetProperty("alpha_time", out _));
        Assert.Equal("39m", training.GetProperty("omega_time").GetString());
    }

    [Fact]
    public async Task SkillPlan_ReportsUnknownTargetAndUnavailableStaticData()
    {
        using var data = new FakeSde();
        var sde = await AddPlanTargetAsync(data);

        var (unknown, failed) = await ToolRunner.WithErrorTrackingAsync(async () =>
            await SkillPlanTools.SkillPlan(data.Service, _me, "Drones IV, Unknown Ship", baseline: "fresh_omega"));
        Assert.True(failed);
        Assert.Contains("Unknown skill plan target 'Unknown Ship'", unknown);

        var (missing, missingFailed) = await ToolRunner.WithErrorTrackingAsync(async () =>
            await SkillPlanTools.SkillPlan(_sde, _me, "Drones IV", baseline: "fresh_omega"));
        Assert.True(missingFailed);
        Assert.Contains("static data not found", missing);

        sde.Requirements[112] = [new(500, 1)];
        var (incomplete, incompleteFailed) = await ToolRunner.WithErrorTrackingAsync(async () =>
            await SkillPlanTools.SkillPlan(data.Service, _me, "Drones IV", baseline: "fresh_omega"));
        Assert.True(incompleteFailed);
        Assert.Contains("missing training details for 500", incomplete);

        sde.Requirements.Remove(587);
        var (missingDogma, missingDogmaFailed) = await ToolRunner.WithErrorTrackingAsync(async () =>
            await SkillPlanTools.SkillPlan(data.Service, _me, "Rifter", baseline: "fresh_omega"));
        Assert.True(missingDogmaFailed);
        Assert.Contains("No skill requirement data for Rifter", missingDogma);
        Assert.Empty(_handler.Requests);
    }

    private static async Task<SdeLite> AddPlanTargetAsync(FakeSde data)
    {
        var sde = await data.Service.GetAsync();
        sde.Types[112] = new("Drones", 2, true, 1);
        sde.Skills[112] = new(1, 166, 167);
        sde.AlphaCaps[112] = 5;
        sde.Index();
        return sde;
    }

    [Fact]
    public async Task SaveFitting_PreservesExportedMidSlotsWithEmptyLowSectionAndGap()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[123] = new("Test Mid Module", 999, true, 1);
        sde.Groups[999] = new("Module", 7);
        sde.Index();
        var dogma = new DogmaData
        {
            Version = DogmaData.CurrentVersion,
            Source = sde.Source,
            TypeEffects = { [123] = [501] },
            Effects = { [501] = new("medPower", 0, []) }
        };
        await using (var file = File.Create(Path.Combine(data.Folder, "sde-dogma.json.gz")))
        await using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
            await JsonSerializer.SerializeAsync(gzip, dogma);
        var dogmaService = new DogmaService(data.Service, NullLogger<DogmaService>.Instance);
        var types = new Dictionary<long, CharacterDataService.TypeMeta> { [123] = new(123, "Test Mid Module", 999, "Module", 7, 1) };
        var eft = Eft.Format("Rifter", "Test", [new(123, "MedSlot0", 1), new(123, "MedSlot2", 1)], types);
        Assert.Contains("[Empty Med slot]", eft);
        _handler.QueueJsonResponse(new { fitting_id = 77 });

        var receipts = new WriteReceipts(new ComputerOptions { DataPath = data.Folder }, NullLogger<WriteReceipts>.Instance);
        using var rejected = JsonDocument.Parse(await ActionTools.SaveFitting(_me, _sso, data.Service, dogmaService,
            eft + "\nImaginary Module", receipts: receipts));
        Assert.Equal("not_saved", rejected.RootElement.GetProperty("status").GetString());
        Assert.Equal("1 not recognised; the fitting was not saved", rejected.RootElement.GetProperty("warning").GetString());
        Assert.Equal("Imaginary Module", rejected.RootElement.GetProperty("unknown")[0].GetString());
        Assert.Empty(_handler.RequestBodies);
        var saved = await ActionTools.SaveFitting(_me, _sso, data.Service, dogmaService, eft, receipts: receipts);
        Assert.Contains("saved", saved);
        var receipt = Assert.Single(receipts.For(_me.ResolveCharacter(null).CharacterId, "fitting", "77"));
        Assert.Equal("Rifter · Saved to fittings by Assistant", receipt.Text);
        using var payload = JsonDocument.Parse(_handler.RequestBodies[^1]!);
        Assert.Equal(new[] { "MedSlot0", "MedSlot2" }, payload.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("flag").GetString()));
    }

    public class PilotView : DispatchProxy
    {
        public RouteFeature? Route { get; set; }
        private static readonly DateTime Now = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        public static PilotSession.Report SessionReport(string system) => new(Now.AddHours(-1), Now,
            system, 1000, 1, 10, 20, "NPC", 1, 0, 10);

        protected override object Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == nameof(IBoardComputerView.BriefingAsync))
                return Task.FromResult(new List<string> { $"Briefing for {args![0]}" });
            if (method?.Name == nameof(IBoardComputerView.RouteAsync) && Route is not null)
                return Route.ApplyAsync((RouteRequest)args![0]!, (long?)args[2], (CancellationToken)args[1]!);
            if (args![^1] is not 90000001L)
                throw new EngineCharacterMismatchException("The board computer follows another pilot.");

            if (method?.Name == nameof(IBoardComputerView.PilotAsync))
                return Task.FromResult(new PilotNow("Test Pilot", "InSpace", "Alice System", null, false,
                    true, Now, SessionReport("Alice System"), 90000001));
            throw new NotSupportedException(method?.Name);
        }
    }

    [Fact]
    public async Task RequestedPilotGetsOwnSessionAndWaypointWithoutChangingFollowedRoute()
    {
        var bob = new StoredCharacter(90000002, "Bob", "bob-refresh", SsoOptions.DefaultReadScopes.Concat(SsoOptions.ActionScopes).ToList(), DateTimeOffset.UtcNow);
        _tokens.Upsert(bob);
        _sso.SeedAccessToken(bob.CharacterId, "bob-access", TimeSpan.FromMinutes(20));
        var view = DispatchProxy.Create<IBoardComputerView, PilotView>();
        using var data = new FakeSde();
        var history = new HistoryStore(new ComputerOptions { DataPath = _dir });
        var logs = new EveLogService(new EveLogOptions { Path = _dir });
        history.AddSession(bob.CharacterId, PilotView.SessionReport("Bob System"));

        _handler.Queue404();
        using var bobSession = JsonDocument.Parse(await ComputerTools.Session(view, history, _me, logs, "Bob"));
        Assert.False(bobSession.RootElement.GetProperty("summary").TryGetProperty("current_session", out _));
        Assert.False(bobSession.RootElement.GetProperty("summary").TryGetProperty("pilot", out _));
        Assert.Equal("Bob System", bobSession.RootElement.GetProperty("data")[0].GetProperty("from_system").GetString());
        using var aliceSession = JsonDocument.Parse(await ComputerTools.Session(view, history, _me, logs, "Test Pilot"));
        Assert.Equal("Alice System", aliceSession.RootElement.GetProperty("summary").GetProperty("pilot").GetProperty("system").GetString());

        _handler.QueueResponse(HttpStatusCode.NoContent).QueueResponse(HttpStatusCode.NoContent);
        var pilotView = (PilotView)(object)view;
        using var replay = new Computer.Replay.ReplayEngine(DateTime.UtcNow, new ComputerConfig(),
            configure: b => b.Services.AddSingleton(_me));
        var followed = _me.RequireCharacter(90000001);
        replay.Pilot.SetRoster([followed, bob], followed);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(30002806, 5);
        pilotView.Route = replay.Get<RouteFeature>();
        var aliceDestination = await ActionTools.SetDestination(_me, _search, data.Service, "30002813",
            character: "Test Pilot", computer: view, allowInsecureRoute: true,
            checkedRoute: new(90000001, 30002813, [30002806, 30002813]));
        Assert.Contains("\"watching\":true", aliceDestination);
        Assert.Equal(30002813, pilotView.Route.Watch.Current!.Destinations[^1]);

        var bobDestination = await ActionTools.SetDestination(_me, _search, data.Service, "30000142",
            character: "Bob", computer: view, waypointOnly: true);
        Assert.Contains("destination set", bobDestination);
        using var acknowledgement = JsonDocument.Parse(bobDestination);
        var routeWatch = acknowledgement.RootElement.GetProperty("route_watch");
        Assert.False(routeWatch.GetProperty("watching").GetBoolean());
        Assert.Equal("unavailable", routeWatch.GetProperty("outcome").GetString());
        Assert.Equal("Route unverified", routeWatch.GetProperty("note").GetString());
        Assert.Equal("bob-access", _handler.LastRequest.Headers.Authorization!.Parameter);
        Assert.Contains("destination_id=30000142", _handler.LastRequest.RequestUri!.Query);
        Assert.Equal(30002813, pilotView.Route.Watch.Current!.Destinations[^1]);
    }

    [Theory]
    [InlineData(60003760L, "station", "Jita IV - Moon 4 - Caldari Navy Assembly Plant")]
    [InlineData(1000000000042L, "accessible", "Trade Post")]
    [InlineData(1000000000042L, "unnamed", "Jita structure")]
    [InlineData(1000000000042L, "docked", "Jita structure")]
    [InlineData(1000000000042L, "denied", "Structure")]
    public async Task NumericDestinationKeepsItsLabelAndUsesTheSystemOnThePhone(long id, string lookup, string name)
    {
        const long pilotId = 90000001, from = 30002813, jita = 30000142;
        using var data = new FakeSde();
        var map = await data.Service.GetAsync();
        map.Gates[from] = [jita];
        var universe = new UniverseService(_me.Client, data.Tables, data.Service);
        var me = new CharacterDataService(_me.Client, _sso, universe, _search, _me.Market);
        using var replay = new Computer.Replay.ReplayEngine(DateTime.UtcNow, new ComputerConfig(), configure: b =>
        {
            b.Services.AddSingleton(me);
            b.Services.AddSingleton(universe);
        });
        replay.Pilot.SetWho(me.RequireCharacter(pilotId));
        replay.Pilot.SetSde(map);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(from, 5);
        var computer = replay.Get<IBoardComputerView>();

        var checkedRoute = new ActionTools.CheckedRoute(pilotId, id, [from, jita]);
        if (lookup == "denied")
        {
            QueueLookup();
            Assert.Contains("Destination system unknown", await Set(checkedRoute));
            Assert.DoesNotContain(_handler.Requests, request => request.RequestUri!.AbsolutePath == "/ui/autopilot/waypoint");
        }
        else if (lookup == "accessible")
        {
            QueueLookup();
            _handler.QueueJsonResponse(new { name, solar_system_id = from });
            Assert.Contains("Waypoint system changed", await Set(checkedRoute));
            Assert.DoesNotContain(_handler.Requests, request => request.RequestUri!.AbsolutePath == "/ui/autopilot/waypoint");
        }

        QueueLookup();
        if (lookup != "denied") QueueLookup(); // The engine verifies the structure's system before pinning.
        _handler.QueueResponse(HttpStatusCode.NoContent);

        using var written = JsonDocument.Parse(await Set(lookup == "denied" ? null : checkedRoute));
        Assert.Equal(name, written.RootElement.GetProperty("destination").GetString());
        Assert.Equal(id, written.RootElement.GetProperty("id").GetInt64());
        Assert.Equal(lookup != "denied", written.RootElement.GetProperty("route_watch").GetProperty("watching").GetBoolean());
        var waypoint = Assert.Single(_handler.Requests, request => request.Method == HttpMethod.Post);
        Assert.Contains($"destination_id={id}", waypoint.RequestUri!.Query);
        if (lookup != "station")
        {
            Assert.Equal($"/universe/structures/{id}/", _handler.Requests[0].RequestUri!.AbsolutePath);
            Assert.Equal("access-token", _handler.Requests[0].Headers.Authorization?.Parameter);
        }

        using var status = JsonDocument.Parse(await ComputerTools.Computer(computer, "route"));
        Assert.Equal(name, status.RootElement.GetProperty("destination").GetString());
        Assert.Equal(id, status.RootElement.GetProperty("destination_id").GetInt64());
        Assert.Equal(name, replay.Get<RouteFeature>().View(replay.Pilot.Now)?.Destination);
        Assert.Equal(lookup == "denied" ? name : "Jita", WebUiEndpoints.StatusForPage(replay.Get<BoardComputer>()).Route?.Destination);
        var receipts = replay.Get<WriteReceipts>().For(pilotId, objectId: id.ToString());
        Assert.Equal(2, receipts.Count);
        Assert.All(receipts, receipt => Assert.Equal(name, receipt.ObjectName));
        if (lookup != "denied")
        {
            Assert.Equal(name, status.RootElement.GetProperty("route").GetProperty("destination").GetString());
            var trip = status.RootElement.GetProperty("trip_id").GetGuid();
            var watch = replay.Get<AssistantWatches>().Propose(new(pilotId, trip, AssistantWatches.FreshCamp, 3, "desktop", null), "Assistant");
            Assert.Equal(name, watch.Destination);
        }

        Task<string> Set(ActionTools.CheckedRoute? route) => ActionTools.SetDestination(me, _search, data.Service,
            id.ToString(), computer: computer, checkedRoute: route, waypointOnly: route is null);

        void QueueLookup()
        {
            if (lookup is "accessible" or "unnamed")
                _handler.QueueJsonResponse(new { name = lookup == "accessible" ? "Trade Post" : "", solar_system_id = jita });
            else if (lookup is "docked" or "denied")
                _handler.QueueResponse(HttpStatusCode.Forbidden)
                    .QueueJsonResponse(new { solar_system_id = jita, structure_id = lookup == "docked" ? id : id + 1 });
        }
    }

    [Fact]
    public async Task LegacyRouteReceiptsDisplayReadableDestinationNames()
    {
        const long pilotId = 90000001;
        using var data = new FakeSde();
        await data.Service.GetAsync();
        var universe = new UniverseService(_me.Client, data.Tables, data.Service);
        var receipts = new WriteReceipts(new ComputerOptions { DataPath = data.Folder }, NullLogger<WriteReceipts>.Instance,
            sde: data.Service, universe: universe);
        receipts.Record("You", pilotId, "destination", "60003760", "60003760", "Set");
        receipts.Record("You", pilotId, "route_watch", "30000142", "1000000000042", "Watch set");

        Assert.Equal("Jita IV - Moon 4 - Caldari Navy Assembly Plant", Assert.Single(receipts.For(pilotId, "destination")).ObjectName);
        Assert.Equal("Jita structure", Assert.Single(receipts.For(pilotId, "route_watch")).ObjectName);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ConfirmedWaypointDoesNotFallBackAfterItsPilotSignsOut()
    {
        _tokens.Upsert(new StoredCharacter(90000002, "Bob", "bob-refresh", SsoOptions.DefaultReadScopes.Concat(SsoOptions.ActionScopes).ToList(), DateTimeOffset.UtcNow));
        _tokens.Remove(90000001);
        var view = DispatchProxy.Create<IBoardComputerView, PilotView>();

        await Assert.ThrowsAsync<NotLoggedInException>(() =>
            RouteService.SetAndWatchAsync(_me, view, 90000001, new(30000142, 30000142, "Jita"), default));

        Assert.Empty(_handler.Requests);
        Assert.Null(((PilotView)(object)view).Route);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Briefing_OnlySuccessfulQueueReadCanReportIdleTraining(bool queueAvailable)
    {
        _handler.Queue404().Queue404().Queue404().QueueResponse(HttpStatusCode.Forbidden);
        if (queueAvailable) _handler.QueueJsonResponse(Array.Empty<object>());
        else _handler.QueueResponse(HttpStatusCode.Forbidden);
        _handler.Queue404().Queue404().Queue404().Queue404().Queue404().Queue404();

        using var result = JsonDocument.Parse(await AdvisorTools.Briefing(_me, new GameplayService(_me.Client), _sde,
            new TradingOrderService(_me, _sso, new HistoryStore(new ComputerOptions { DataPath = _dir })), new CharacterService(_me.Client)));
        var root = result.RootElement;
        Assert.False(root.TryGetProperty("clone", out _));
        Assert.Equal(queueAvailable, root.TryGetProperty("training", out _));
        Assert.Equal(queueAvailable, root.GetProperty("attention").EnumerateArray()
            .Any(a => a.GetProperty("kind").GetString() == "training_idle"));
    }

    [Fact]
    public async Task DailyBriefingCountsExplicitlyReadyIndustryJobs()
    {
        var now = DateTime.UtcNow;
        _handler.Queue404().Queue404().Queue404().Queue404().Queue404().Queue404().Queue404()
            .QueueJsonResponse(new[]
            {
                new { status = "ready", end_date = now.AddHours(-1) },
                new { status = "active", end_date = now.AddHours(-1) },
                new { status = "active", end_date = now.AddHours(1) },
                new { status = "delivered", end_date = now.AddHours(-1) }
            }).Queue404().Queue404().Queue404();

        using var result = JsonDocument.Parse(await AdvisorTools.Briefing(_me, new GameplayService(_me.Client), _sde,
            new TradingOrderService(_me, _sso, new HistoryStore(new ComputerOptions { DataPath = _dir })), new CharacterService(_me.Client)));

        Assert.Equal(2, result.RootElement.GetProperty("industry").GetProperty("ready").GetInt32());
        Assert.Contains(result.RootElement.GetProperty("attention").EnumerateArray(),
            item => item.GetProperty("kind").GetString() == "industry_ready" && item.GetProperty("text").GetString() == "2 industry jobs ready.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Activities_PagesLoyaltyByBalance(bool hasLoyalty)
    {
        _handler.Queue404().Queue404().Queue404().QueueJsonResponse(new[] { new { agent_id = 1000 } });
        if (hasLoyalty)
            _handler.QueueJsonResponse(Enumerable.Range(1, 41).Select(i => new { corporation_id = i, loyalty_points = i }));
        else
            _handler.Queue404();
        _handler.Queue404();
        if (hasLoyalty)
            _handler.QueueJsonResponse(Enumerable.Range(1, 41).Select(i => new { id = i, name = $"Corp {i}", category = "corporation" }));

        using var result = JsonDocument.Parse(await MeTools.Activities(_me));
        Assert.Equal(hasLoyalty ? 7 : 6, _handler.Requests.Count);
        if (hasLoyalty)
        {
            Assert.Equal(41, result.RootElement.GetProperty("total").GetInt32());
            var rows = result.RootElement.GetProperty("loyalty_points");
            Assert.Equal(10, rows.GetArrayLength());
            Assert.Equal("Corp 41", rows[0].GetProperty("corporation").GetString());
            Assert.Equal("Corp 32", rows[9].GetProperty("corporation").GetString());
            Assert.True(result.RootElement.TryGetProperty("next_cursor", out _));
            Assert.DoesNotContain("1000", _handler.RequestBodies[^1]);
        }
    }

    [Theory]
    [InlineData("motd", null)]
    [InlineData("invite", " , ")]
    [InlineData("kick", null)]
    public async Task Fleet_MissingWriteInputMakesNoRequests(string action, string? value)
    {
        var response = await ActionTools.FleetWrite(_me, _sso, _search, action, value);

        Assert.StartsWith("Invalid parameter", response);
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData(SsoOptions.FleetReadScope)]
    [InlineData(SsoOptions.FleetWriteScope)]
    public async Task FleetWrite_NamesMissingPermissionBeforeReadingFleet(string missing)
    {
        using var pilot = new ActionToolsTests(new[] { SsoOptions.FleetReadScope, SsoOptions.FleetWriteScope }
            .Where(scope => scope != missing).ToList());

        var reply = await ActionTools.FleetWrite(pilot._me, pilot._sso, pilot._search, "clear_motd");

        Assert.Contains($"lacks {missing}", reply);
        Assert.Empty(pilot._handler.Requests);
    }

    [Fact]
    public async Task Fleet_ExplicitClearWritesEmptyMotdAndReturnsAcknowledgement()
    {
        _handler.QueueJsonResponse(new { fleet_id = 123, role = "fleet_commander" });
        _handler.QueueResponse(HttpStatusCode.NoContent);

        var result = await ActionTools.FleetWrite(_me, _sso, _search, "clear_motd");

        Assert.Equal(HttpMethod.Put, _handler.LastRequest.Method);
        Assert.Equal("{\"motd\":\"\"}", _handler.RequestBodies[^1]);
        using var acknowledgement = JsonDocument.Parse(result);
        Assert.Equal("clear_motd", acknowledgement.RootElement.GetProperty("action").GetString());
        Assert.True(acknowledgement.RootElement.GetProperty("updated").GetBoolean());
    }

    [Fact]
    public async Task LocalRouteTool_ArmsEnginePlannedWatchOnly()
    {
        using var sde = new FakeSde();
        using var replay = new Computer.Replay.ReplayEngine(DateTime.UtcNow, new ComputerConfig());
        replay.Pilot.SetSde(await sde.Service.GetAsync());
        replay.Pilot.MoveTo(30000142, 5);

        var reply = await ComputerTools.ComputerWrite(replay.Get<IBoardComputerView>(), sde.Service, "route_set", "Tama");

        using var result = JsonDocument.Parse(reply);
        var route = result.RootElement.GetProperty("route");
        Assert.True(route.GetProperty("watch_only").GetBoolean());
        Assert.Equal("planned", route.GetProperty("planned").GetString());
        Assert.Equal(1, route.GetProperty("jumps_left").GetInt32());
        Assert.True(replay.Get<RouteFeature>().View(replay.Pilot.Now)!.WatchOnly);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task DestinationUsesTheExactPilotBoundRouteReturnedByTheCheck()
    {
        const long pilotId = 90000001, origin = 30002813, via = 30002806, end = 30000142, station = 60003760;
        using var data = new FakeSde();
        var map = await data.Service.GetAsync();
        map.Systems[origin] = map.Systems[origin] with { Security = .5 };
        map.Systems[via] = new("Demo System", .5, 10000002, 20000020);
        map.Gates[origin] = [end, via];
        map.Gates[via] = [origin, end];
        map.Gates[end].Add(via);
        var universe = new UniverseService(_me.Client, data.Tables, data.Service);
        var me = new CharacterDataService(_me.Client, _sso, universe, _search, _me.Market);
        using var replay = new Computer.Replay.ReplayEngine(DateTime.UtcNow, new ComputerConfig(),
            configure: b => b.Services.AddSingleton(me));
        replay.Pilot.SetWho(me.RequireCharacter(pilotId));
        replay.Pilot.SetSde(map);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(origin, 5);
        var view = replay.Get<IBoardComputerView>();

        long[] previewPath = [origin, via, end];
        Assert.Equal([origin, end], Galaxy.Route(map, origin, end, secure: true));
        _handler.QueueJsonResponse(new { route = previewPath })
            .QueueResponse(HttpStatusCode.OK, Array.Empty<object>(), cacheControl: "max-age=900");
        using var preview = JsonDocument.Parse(await StrategyTools.RouteDanger(data.Service, new InfrastructureService(me.Client),
            universe, _search, replay.Get<ZkillClient>(), replay.Get<HazardPriorService>(), me,
            "Tama", station.ToString(), character: pilotId.ToString()));
        Assert.Equal("Jita IV - Moon 4 - Caldari Navy Assembly Plant", preview.RootElement.GetProperty("summary").GetProperty("to").GetString());
        Assert.Equal("available", preview.RootElement.GetProperty("summary").GetProperty("kill_feed").GetString());
        var selection = preview.RootElement.GetProperty("summary").GetProperty("checked_route").Deserialize<ActionTools.CheckedRoute>()!;
        Assert.Equal(previewPath, selection.Systems);
        Assert.Equal(pilotId, selection.CharacterId);
        Assert.Equal(station, selection.DestinationId);

        Assert.Contains("required", await Set(null));
        Assert.Contains("does not match", await Set(selection with { CharacterId = pilotId + 1 }));
        Assert.Contains("does not match", await Set(selection with { DestinationId = end }));
        replay.Pilot.MoveTo(via, 5);
        Assert.Contains("Pilot location or route changed", await Set(selection));
        Assert.DoesNotContain(_handler.Requests, r => r.RequestUri!.AbsolutePath == "/ui/autopilot/waypoint");

        replay.Pilot.MoveTo(origin, 5);
        _handler.QueueResponse(HttpStatusCode.NoContent).QueueResponse(HttpStatusCode.NoContent);
        using var result = JsonDocument.Parse(await Set(selection));
        Assert.True(result.RootElement.GetProperty("route_watch").GetProperty("watching").GetBoolean());
        using var routeDetail = JsonDocument.Parse(await ComputerTools.Computer(view, "route", detail: "/route/system_ids"));
        Assert.Equal(previewPath, routeDetail.RootElement.GetProperty("data").Deserialize<long[]>());
        Assert.Equal(previewPath, replay.Get<RouteFeature>().Watch.Current!.Systems);
        var posts = _handler.Requests.Where(r => r.RequestUri!.AbsolutePath == "/ui/autopilot/waypoint").ToArray();
        Assert.Collection(posts,
            r => { Assert.Contains($"destination_id={via}", r.RequestUri!.Query); Assert.Contains("clear_other_waypoints=true", r.RequestUri.Query); },
            r => { Assert.Contains($"destination_id={station}", r.RequestUri!.Query); Assert.Contains("clear_other_waypoints=false", r.RequestUri.Query); });

        Task<string> Set(ActionTools.CheckedRoute? route) => ActionTools.SetDestination(me, _search, data.Service,
            station.ToString(), character: pilotId.ToString(), computer: view, checkedRoute: route);
    }

    [Fact]
    public async Task OversizedCheckedRouteSetsTheFullPathFromItsReference()
    {
        const long pilotId = 90000001, end = 30000142;
        long[] path = [.. Enumerable.Range(31000000, 920).Select(id => (long)id), end];
        using var data = new FakeSde();
        var map = await data.Service.GetAsync();
        for (var i = 0; i < path.Length - 1; i++)
        {
            map.Systems[path[i]] = new($"Test System {i}", .5, 10000002, 20000020);
            map.Gates[path[i]] = i == 0 ? [path[i + 1]] : [path[i - 1], path[i + 1]];
        }
        map.Gates[end] = [path[^2]];

        var universe = new UniverseService(_me.Client, data.Tables, data.Service);
        var me = new CharacterDataService(_me.Client, _sso, universe, _search, _me.Market);
        var who = me.RequireCharacter(pilotId);
        _tokens.Upsert(new StoredCharacter(pilotId + 1, "Other Pilot", "refresh", who.Scopes, DateTimeOffset.UtcNow));
        using var replay = new Computer.Replay.ReplayEngine(DateTime.UtcNow, new ComputerConfig(),
            configure: b => b.Services.AddSingleton(me));
        replay.Pilot.SetWho(who);
        replay.Pilot.SetSde(map);
        replay.Pilot.SetOnline(true);
        replay.Pilot.MoveTo(path[0], 5);
        var view = replay.Get<IBoardComputerView>();

        var inline = new ActionTools.CheckedRoute(pilotId, end, path.ToList());
        Assert.True(ToolOutput.ByteCount(ToolOutput.Serialize(inline)) > ToolOutput.ByteBudget);
        var preview = await Read();
        using var routingRequest = JsonDocument.Parse(_handler.RequestBodies[0]!);
        Assert.Equal(new long[] { 30002813 }, routingRequest.RootElement.GetProperty("avoid_systems").Deserialize<long[]>());
        Assert.True(ToolOutput.ByteCount(preview) <= ToolOutput.ByteBudget);
        using var result = JsonDocument.Parse(preview);
        Assert.True(result.RootElement.TryGetProperty("next_cursor", out _));
        var summary = result.RootElement.GetProperty("summary");
        var reference = summary.GetProperty("checked_route_ref").GetGuid();
        Assert.False(summary.TryGetProperty("checked_route", out _));
        Assert.Equal(path.Length, summary.GetProperty("highsec_systems").GetInt32());
        Assert.Equal(path.Length, summary.GetProperty("coverage_counts").GetProperty("skipped").GetInt32());

        var cursor = result.RootElement.GetProperty("next_cursor").GetString();
        for (var page = 2; page <= 65; page++)
        {
            using var continuation = JsonDocument.Parse(await Read(cursor));
            var root = continuation.RootElement;
            Assert.Equal((page - 1) * 5, root.GetProperty("offset").GetInt32());
            Assert.Equal(reference, root.GetProperty("summary").GetProperty("checked_route_ref").GetGuid());
            cursor = root.GetProperty("next_cursor").GetString();
        }

        Assert.Contains("only one", await Set(pilotId, end, inline));
        Assert.Contains("does not match", await Set(pilotId + 1, end));
        Assert.Contains("does not match", await Set(pilotId, 30002813));
        Assert.Throws<ArgumentException>(() => CheckedRouteReferences.Resolve(reference, pilotId, Guid.NewGuid(), end));
        Assert.DoesNotContain(_handler.Requests, request => request.RequestUri!.AbsolutePath == "/ui/autopilot/waypoint");

        _handler.QueueResponse(HttpStatusCode.NoContent);
        var written = await Set(pilotId, end);
        Assert.True(ToolOutput.ByteCount(written) <= ToolOutput.ByteBudget);
        using var acknowledgement = JsonDocument.Parse(written);
        var watch = acknowledgement.RootElement.GetProperty("route_watch");
        Assert.True(watch.GetProperty("watching").GetBoolean());
        Assert.True(watch.TryGetProperty("trip_id", out _));
        Assert.Equal(path, replay.Get<RouteFeature>().Watch.Current!.Systems);
        var post = Assert.Single(_handler.Requests, request => request.RequestUri!.AbsolutePath == "/ui/autopilot/waypoint");
        Assert.Contains($"destination_id={end}", post.RequestUri!.Query);

        Task<string> Read(string? cursor = null)
        {
            _handler.QueueJsonResponse(new { route = path }).QueueJsonResponse(Array.Empty<object>());
            return StrategyTools.RouteDanger(data.Service, new InfrastructureService(me.Client), universe, _search,
                replay.Get<ZkillClient>(), replay.Get<HazardPriorService>(), me, path[0].ToString(), end.ToString(),
                character: pilotId.ToString(), avoid: "30002813", cursor: cursor);
        }

        Task<string> Set(long pilot, long destination, ActionTools.CheckedRoute? route = null)
            => ActionTools.SetDestination(me, _search, data.Service, destination.ToString(), character: pilot.ToString(),
                computer: view, checkedRoute: route, checkedRouteRef: reference);
    }

    [Fact]
    public async Task RouteClearAndRedListRemovalRemoveExistingState()
    {
        using var data = new FakeSde();
        using var replay = new Computer.Replay.ReplayEngine(DateTime.UtcNow, new ComputerConfig());
        replay.Pilot.MoveTo(Computer.Replay.ReplayEngine.Nourvukaiken, 5);
        var view = replay.Get<IBoardComputerView>();
        var feature = replay.Get<RouteFeature>();
        feature.Apply(new RouteRequest(Computer.Replay.ReplayEngine.Tama, WatchOnly: true));
        Assert.NotNull(feature.Watch.Current);
        await ComputerTools.ComputerWrite(view, data.Service, "route_clear");
        Assert.Null(feature.Watch.Current);

        await IntelTools.RedList(view, "add", "Demo Pilot");
        Assert.Contains("Demo Pilot", await IntelTools.RedList(view));
        await IntelTools.RedList(view, "remove", "Demo Pilot");
        Assert.DoesNotContain("Demo Pilot", await IntelTools.RedList(view));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task SetDestination_PrefersTheSystemOverASameNamedCorporation()
    {
        _handler.QueueJsonResponse(JitaIds());
        _handler.QueueResponse(HttpStatusCode.NoContent);

        using var replay = new Computer.Replay.ReplayEngine(DateTime.UtcNow, new ComputerConfig(),
            configure: b => b.Services.AddSingleton(_me));
        replay.Pilot.SetWho(_me.RequireCharacter(90000001));
        var result = await ActionTools.SetDestination(_me, _search, _sde, "Jita", waypointOnly: true,
            computer: replay.Get<IBoardComputerView>());

        Assert.Contains("destination set", result);
        var post = _handler.Requests[1];
        Assert.Equal(HttpMethod.Post, post.Method);
        var url = post.RequestUri!.ToString();
        Assert.Contains("/ui/autopilot/waypoint", url);
        Assert.Contains("destination_id=30000142", url);
        Assert.Contains("clear_other_waypoints=true", url);
        Assert.Equal("access-token", post.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task OpenWindow_InfoRefusesSystemsBecauseCcpIgnoresThem()
    {
        _handler.QueueJsonResponse(new { systems = new[] { new { id = 30000142, name = "Jita" } } });

        var result = await ActionTools.OpenWindow(_me, _sso, _search, _sde, "info", "Jita", ct: CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Contains("characters, corporations and alliances", result);
        Assert.Single(_handler.Requests); // never sent the window request
    }

    [Fact]
    public async Task OpenWindow_MarketOpensTheItem()
    {
        _handler.QueueJsonResponse(new { inventory_types = new[] { new { id = 44992, name = "PLEX" } } });
        _handler.QueueResponse(HttpStatusCode.NoContent);

        var result = await ActionTools.OpenWindow(_me, _sso, _search, _sde, "market", "PLEX", ct: CancellationToken.None);

        Assert.Contains("44992", result);
        Assert.Contains("/ui/openwindow/marketdetails?type_id=44992", _handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task OpenMarket_UsesTheOrderPilotsToken()
    {
        var alt = new StoredCharacter(90000002, "Trading Alt", "refresh", SsoOptions.DefaultReadScopes.Concat(SsoOptions.ActionScopes).ToList(), DateTimeOffset.UtcNow);
        _tokens.Upsert(alt);
        _sso.SeedAccessToken(alt.CharacterId, "alt-token", TimeSpan.FromMinutes(20));
        _handler.QueueResponse(HttpStatusCode.NoContent);

        await ActionTools.OpenMarketAsync(_me, _sso, alt, 34, default);

        Assert.Equal(HttpMethod.Post, _handler.LastRequest.Method);
        Assert.Equal("alt-token", _handler.LastRequest.Headers.Authorization?.Parameter);
        Assert.Contains("/ui/openwindow/marketdetails?type_id=34", _handler.LastRequest.RequestUri!.ToString());
    }

    [Theory]
    [InlineData("capped", 21, 20)]
    [InlineData("missing", 2, 1)]
    [InlineData("changed", 2, 1)]
    public async Task AssetsWithholdTotalsForIncompletePageSets(string problem, int totalPages, int pagesRead)
    {
        using var data = new FakeSde();
        var me = new CharacterDataService(_me.Client, _sso, new UniverseService(_me.Client, data.Tables, data.Service), _search, _me.Market);
        var generation = DateTimeOffset.UtcNow.AddMinutes(-2);
        void Page(int page, DateTimeOffset observed) => _handler.QueueResponse(HttpStatusCode.OK,
            new[] { new { item_id = page, type_id = 587, location_id = 60003760, quantity = 1 } },
            pages: totalPages, lastModified: observed);
        Page(1, generation);
        if (problem == "missing") _handler.Queue404();
        else if (problem == "changed") Page(2, generation.AddMinutes(1));
        else
            for (var page = 2; page <= 20; page++) Page(page, generation);
        _handler.QueueJsonResponse(new[] { new { type_id = 587, average_price = 100 } });

        using var result = JsonDocument.Parse(await MeTools.Assets(me));
        var root = result.RootElement;
        Assert.False(root.GetProperty("inventory_complete").GetBoolean());
        Assert.Equal(totalPages, root.GetProperty("total_pages").GetInt32());
        Assert.Equal(pagesRead, root.GetProperty("pages_read").GetInt32());
        Assert.False(root.TryGetProperty("total_items", out _));
        Assert.False(root.TryGetProperty("estimated_total_isk", out _));
        Assert.False(root.GetProperty("locations")[0].TryGetProperty("estimated_isk", out _));
    }

    [Fact]
    public async Task AssetLocationsExposeNextCursor()
    {
        using var data = new FakeSde();
        var me = new CharacterDataService(_me.Client, _sso, new UniverseService(_me.Client, data.Tables, data.Service), _search, _me.Market);
        _handler.QueueJsonResponse(new[]
        {
            new { item_id = 1, type_id = 587, location_id = 60003760, quantity = 1 },
            new { item_id = 2, type_id = 587, location_id = 30000142, quantity = 2 }
        }).QueueJsonResponse(new[] { new { type_id = 587, average_price = 100 } });
        using var result = JsonDocument.Parse(await MeTools.Assets(me, limit: 1));
        var root = result.RootElement;
        Assert.True(root.GetProperty("inventory_complete").GetBoolean());
        Assert.Equal(2, root.GetProperty("observed_locations").GetInt32());
        var cursor = root.GetProperty("next_cursor").GetString();
        Assert.False(string.IsNullOrWhiteSpace(cursor));
        Assert.Equal(300, root.GetProperty("estimated_total_isk").GetDouble());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(60003760L)]
    public async Task AssetValuesExcludeBlueprintCopiesWithOriginalPrices(long? location)
    {
        using var data = new FakeSde();
        var me = new CharacterDataService(_me.Client, _sso, new UniverseService(_me.Client, data.Tables, data.Service), _search, _me.Market);
        _handler.QueueJsonResponse(new[]
        {
            new { item_id = 1, type_id = 997, location_id = 60003760, quantity = 1, is_blueprint_copy = false },
            new { item_id = 2, type_id = 997, location_id = 60003760, quantity = 1, is_blueprint_copy = true },
            new { item_id = 3, type_id = 587, location_id = 60003760, quantity = 1, is_blueprint_copy = false }
        }).QueueJsonResponse(new[] { new { type_id = 997, average_price = 100 } }).Queue404();

        using var result = JsonDocument.Parse(await MeTools.Assets(me, locationId: location));
        var root = result.RootElement;
        Assert.Contains("subtotals", root.GetProperty("note").GetString());
        if (location is null)
        {
            Assert.Equal(100, root.GetProperty("estimated_total_isk").GetDouble());
            Assert.Equal(100, root.GetProperty("locations")[0].GetProperty("estimated_isk").GetDouble());
        }
        else
        {
            Assert.Equal(100, root.GetProperty("estimated_isk").GetDouble());
            var copy = Assert.Single(root.GetProperty("list").EnumerateArray(), item => item.TryGetProperty("bpc", out _));
            Assert.Equal(0, copy.GetProperty("estimated_isk").GetDouble());
        }
    }

    [Fact]
    public async Task PackagedShipStacksKeepTheirQuantityValueAndFlyableCounts()
    {
        using var data = new FakeSde();
        var me = new CharacterDataService(_me.Client, _sso, new UniverseService(_me.Client, data.Tables, data.Service), _search, _me.Market);
        var assets = new[] { new { item_id = 1, type_id = 587, location_id = 60003760, quantity = 10, is_singleton = false } };
        _handler.QueueJsonResponse(assets).Queue404().QueueJsonResponse(new[] { new { type_id = 587, average_price = 100 } });
        using var ships = JsonDocument.Parse(await MeTools.Ships(me, data.Service));
        var stack = Assert.Single(ships.RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal(10, stack.GetProperty("quantity").GetInt64());
        Assert.Equal(1_000, stack.GetProperty("estimated_isk").GetDouble());

        _handler.QueueJsonResponse(assets).Queue404().QueueJsonResponse(new CharSkills());
        using var canFly = JsonDocument.Parse(await MeTools.Ships(me, data.Service, view: MeTools.ShipsView.Eligibility));
        Assert.Equal(10, canFly.RootElement.GetProperty("summary").GetProperty("total_ships").GetInt64());
        Assert.Equal(10, canFly.RootElement.GetProperty("summary").GetProperty("flyable").GetInt64());
        Assert.Equal(10, canFly.RootElement.GetProperty("data")[0].GetProperty("quantity").GetInt64());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShipEligibility_SeparatesAlphaHullAndModuleBlockersFromCargo(bool partial)
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Requirements[587] = [new(3393, 5)];
        sde.Requirements[34] = [new(3393, 4)];
        sde.Requirements[13283] = [new(3393, 5)];
        var me = new CharacterDataService(_me.Client, _sso, new UniverseService(_me.Client, data.Tables, data.Service), _search, _me.Market);
        _handler.QueueJsonResponse(new[]
        {
            new { item_id = 1, type_id = 587, location_id = 60003760, quantity = 1, is_singleton = true, location_flag = "Hangar" },
            new { item_id = 2, type_id = 34, location_id = 1, quantity = 1, is_singleton = true, location_flag = "HiSlot0" },
            new { item_id = 3, type_id = 13283, location_id = 1, quantity = 1, is_singleton = true, location_flag = "Cargo" }
        }, pages: partial ? 2 : 1).QueueJsonResponse(new { ship_item_id = 1, ship_type_id = 587, ship_name = "Rifter" })
            .QueueJsonResponse(new { skills = new[] { new { skill_id = 3393, active_skill_level = 3, trained_skill_level = 5 } } });

        using var result = JsonDocument.Parse(await MeTools.Ships(me, data.Service, view: MeTools.ShipsView.Eligibility,
            itemId: 1, detail: "blockers"));
        var root = result.RootElement;
        var summary = root.GetProperty("summary");
        Assert.Equal(!partial, summary.GetProperty("fitted_eligibility_known").GetBoolean());
        Assert.True(summary.GetProperty("alpha_clone").GetBoolean());
        var blockers = root.GetProperty("data").EnumerateArray().ToArray();
        Assert.Equal(partial ? 1 : 2, blockers.Length);
        Assert.Equal("hull", blockers[0].GetProperty("source").GetString());
        Assert.All(blockers, b => Assert.Equal("Omega (already trained)", b.GetProperty("fix").GetString()));
        if (!partial)
            Assert.Equal(34, blockers[1].GetProperty("type_id").GetInt64());
        else
            Assert.False(root.TryGetProperty("total", out _));
    }

    [Fact]
    public async Task ShipEft_PagesAnOversizedFitWithoutSplittingUnicode()
    {
        using var data = new FakeSde();
        var me = new CharacterDataService(_me.Client, _sso, new UniverseService(_me.Client, data.Tables, data.Service), _search, _me.Market);
        var name = string.Concat(Enumerable.Repeat("🚀", 1_000));
        var text = new StringBuilder();
        string? cursor = null;
        int pages = 0;
        do
        {
            _handler.QueueJsonResponse(new[]
            {
                new { item_id = 1, type_id = 587, quantity = 1, is_singleton = true, location_id = 60003760L, location_flag = "Hangar" },
                new { item_id = 2, type_id = 34, quantity = 1, is_singleton = true, location_id = 1L, location_flag = "HiSlot0" }
            }).QueueJsonResponse(new { ship_item_id = 1, ship_type_id = 587, ship_name = name });
            var payload = await MeTools.Ships(me, data.Service, itemId: 1, detail: "eft", cursor: cursor);
            Assert.True(ToolOutput.ByteCount(payload) <= ToolOutput.ByteBudget);
            using var result = JsonDocument.Parse(payload);
            var root = result.RootElement;
            Assert.True(root.GetProperty("untrusted").GetBoolean());
            Assert.Equal(text.Length, root.GetProperty("offset").GetInt32());
            text.Append(root.GetProperty("data").GetString());
            cursor = root.TryGetProperty("next_cursor", out var next) ? next.GetString() : null;
            Assert.InRange(++pages, 1, 3);
        } while (cursor is not null);

        Assert.True(pages > 1);
        Assert.StartsWith($"[Rifter, {name}]\n", text.ToString());
        Assert.Contains("Tritanium", text.ToString());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task ShipEftRequiresAnAssembledHullWithInstalledItems(bool assembled, bool hasFit, bool available)
    {
        using var data = new FakeSde();
        var me = new CharacterDataService(_me.Client, _sso, new UniverseService(_me.Client, data.Tables, data.Service), _search, _me.Market);
        var hull = new { item_id = 1, type_id = 587, quantity = assembled ? 1 : 2, is_singleton = assembled,
            location_id = 60003760L, location_flag = "Hangar" };
        var item = new { item_id = 2, type_id = 34, quantity = 1, is_singleton = true, location_id = 1L, location_flag = "HiSlot0" };
        var inventory = hasFit ? new[] { hull, item } : [hull];

        _handler.QueueJsonResponse(inventory).Queue404().QueueJsonResponse(Array.Empty<object>());
        using var list = JsonDocument.Parse(await MeTools.Ships(me, data.Service));
        var ship = Assert.Single(list.RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal(!assembled, ship.GetProperty("packaged").GetBoolean());
        Assert.Equal(hull.quantity, ship.GetProperty("quantity").GetInt32());
        Assert.Equal(available, ship.GetProperty("eft_available").GetBoolean());

        _handler.QueueJsonResponse(inventory).Queue404();
        using var detail = JsonDocument.Parse(await MeTools.Ships(me, data.Service, itemId: 1, detail: "eft"));
        Assert.Equal(available, detail.RootElement.GetProperty("summary").GetProperty("available").GetBoolean());
        if (available)
            Assert.Contains("Tritanium", detail.RootElement.GetProperty("data").GetString());
        else
            Assert.Empty(detail.RootElement.GetProperty("data").EnumerateArray());
    }

    [Fact]
    public async Task NotificationDetail_UsesThePathAdvertisedOnPageTwo()
    {
        var secondText = new string('b', 250);
        var now = DateTime.UtcNow;
        var feed = new[]
        {
            new { notification_id = 1, type = "test", timestamp = now, sender_type = "character", text = new string('a', 300) },
            new { notification_id = 2, type = "test", timestamp = now.AddMinutes(-1), sender_type = "character", text = secondText }
        };
        using var pageOne = await Read();
        var cursor = pageOne.RootElement.GetProperty("next_cursor").GetString();
        using var pageTwo = await Read(cursor: cursor);
        var row = Assert.Single(pageTwo.RootElement.GetProperty("notifications").EnumerateArray());
        Assert.Equal(2, row.GetProperty("notification_id").GetInt64());
        var path = Assert.Single(row.GetProperty("detail_fields").EnumerateObject()).Name;
        Assert.Equal("/notifications/1/full_text", path);
        using var detail = await Read(detail: path);
        Assert.True(detail.RootElement.GetProperty("untrusted").GetBoolean());
        Assert.Equal(secondText, detail.RootElement.GetProperty("data").GetString());

        async Task<JsonDocument> Read(string? detail = null, string? cursor = null)
        {
            _handler.QueueJsonResponse(feed);
            return JsonDocument.Parse(await AdvisorTools.Notifications(_me, limit: 1, detail: detail, cursor: cursor));
        }
    }

    [Fact]
    public async Task IndustrySummary_LeavesPinAndBlueprintReadsToTheirViews()
    {
        _handler.QueueJsonResponse(new[] { new { job_id = 1, status = "ready" } })
            .Queue404()
            .QueueJsonResponse(new[] { new { planet_id = 42, solar_system_id = 30000142 } });

        using var result = JsonDocument.Parse(await MeTools.Industry(_me, _sde, _me.Market));
        var root = result.RootElement;
        Assert.Equal(1, root.GetProperty("ready_jobs").GetInt32());
        Assert.Equal(1, root.GetProperty("colonies").GetInt32());
        Assert.False(root.GetProperty("mining_available").GetBoolean());
        Assert.False(root.TryGetProperty("mined_units_observed", out _));
        Assert.Equal(new[] { "/characters/90000001/industry/jobs", "/characters/90000001/mining", "/characters/90000001/planets" },
            _handler.Requests.Select(r => r.RequestUri!.AbsolutePath));
        Assert.Contains("include_completed=false", _handler.Requests[0].RequestUri!.Query);
    }

    [Fact]
    public async Task IndustryViews_FetchOnlyTheirFeedAndPreserveBlueprintAndColonyDetails()
    {
        using var data = new FakeSde();
        var sde = await data.Service.GetAsync();
        sde.Types[1000] = new("Rifter Blueprint", 1, true, 1);
        sde.ManufacturedBy[587] = new(1000, [], 2, 10);
        var me = new CharacterDataService(_me.Client, _sso, new UniverseService(_me.Client, data.Tables, data.Service), _search, _me.Market);
        _handler.QueueJsonResponse(new[] { new { item_id = 1, type_id = 1000, location_id = 60003760, quantity = -2, runs = 5 } })
            .QueueJsonResponse(new[] { new { type_id = 587, average_price = 100 } });
        using var blueprints = JsonDocument.Parse(await MeTools.Industry(me, data.Service, me.Market, view: MeTools.IndustryView.Blueprints));
        var blueprint = Assert.Single(blueprints.RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal("copy", blueprint.GetProperty("kind").GetString());
        Assert.Equal(200, blueprint.GetProperty("value_per_run").GetDouble());
        Assert.Equal(2, _handler.Requests.Count);

        _handler.QueueJsonResponse(new[] { new { planet_id = 42, solar_system_id = 30000142 } })
            .QueueJsonResponse(new
            {
                pins = new object[]
                {
                    new { pin_id = 43, expiry_time = DateTime.UtcNow.AddHours(-1), extractor_details = new { product_type_id = 34 } },
                    new { pin_id = 44, schematic_id = 1 }
                }
            });
        using var planets = JsonDocument.Parse(await MeTools.Industry(me, data.Service, me.Market, view: MeTools.IndustryView.Planets));
        var colony = Assert.Single(planets.RootElement.GetProperty("data").EnumerateArray());
        Assert.Equal(1, colony.GetProperty("factories").GetInt32());
        Assert.Equal("STOPPED", colony.GetProperty("extractors")[0].GetProperty("status").GetString());
        Assert.Equal(new[] { "/characters/90000001/blueprints", "/markets/prices/", "/characters/90000001/planets", "/characters/90000001/planets/42" },
            _handler.Requests.Select(r => r.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task AnIncompleteShipInventoryCannotExportACompleteFit()
    {
        using var data = new FakeSde();
        var me = new CharacterDataService(_me.Client, _sso, new UniverseService(_me.Client, data.Tables, data.Service), _search, _me.Market);
        _handler.QueueJsonResponse(new[]
        {
            new { item_id = 1, type_id = 587, location_id = 60003760, quantity = 1, is_singleton = true, location_flag = "Hangar" },
            new { item_id = 2, type_id = 34, location_id = 1, quantity = 1, is_singleton = true, location_flag = "HiSlot0" }
        }, pages: 2).Queue404().Queue404().QueueJsonResponse(Array.Empty<object>());
        using var result = JsonDocument.Parse(await MeTools.Ships(me, data.Service));
        var root = result.RootElement;
        Assert.False(root.GetProperty("summary").GetProperty("coverage").GetProperty("inventory_complete").GetBoolean());
        Assert.False(root.GetProperty("data")[0].GetProperty("eft_available").GetBoolean());
        Assert.False(root.TryGetProperty("total", out _));
    }

    [Fact]
    public async Task ReadOnlyHistoryToolsDoNotCreateEvidenceOrRefreshEsi()
    {
        using var data = new FakeSde();
        var folder = Path.Combine(_dir, "read-only");
        var history = new HistoryStore(new ComputerOptions { DataPath = folder });
        var trading = new TradingOrderService(_me, _sso, history);
        await HistoryTools.History(history, _me, data.Service);
        await EconomyTools.Trading(_me, new(_me, history), data.Service);
        Assert.Empty(_handler.Requests);
        Assert.False(Directory.Exists(folder));

        _handler.QueueJsonResponse(Array.Empty<CharOrder>());
        await MeTools.Orders(_me, trading);
        Assert.EndsWith("/orders", Assert.Single(_handler.Requests).RequestUri!.AbsolutePath);
        Assert.False(Directory.Exists(folder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TradingSummary_BackfillsAndRestartsWithOpeningLotsAndPostedFees(bool unmatched)
    {
        var day = DateTime.UtcNow.Date;
        WalletTransaction Fill(long id, int daysAgo, bool buy, long quantity, decimal price) => new()
        {
            Id = id, JournalRefId = 100 + id, TypeId = 34, Quantity = quantity, UnitPrice = price,
            IsBuy = buy, IsPersonal = true, Date = day.AddDays(-daysAgo)
        };
        var purchase = Fill(1, 9, true, 10, 3);
        var firstSale = Fill(2, 4, false, 4, 8);
        var secondSale = Fill(3, 2, false, unmatched ? 8 : 6, 8);
        var journal = new WalletJournalEntry[]
        {
            new() { Id = 102, Date = firstSale.Date.UtcDateTime, RefType = "market_transaction", Amount = 32 },
            new() { Id = 103, Date = secondSale.Date.UtcDateTime, RefType = "market_transaction", Amount = (double)(secondSale.Quantity * 8) },
            new() { Id = 107, Date = secondSale.Date.UtcDateTime, RefType = "transaction_tax", Amount = -6,
                ContextIdType = "market_transaction_id", ContextId = 3 },
            new() { Id = 108, Date = day.AddDays(-5), RefType = "brokers_fee", Amount = -4, ContextIdType = "type_id", ContextId = 34 },
            new() { Id = 109, Date = day.AddDays(-1), RefType = "contract_brokers_fee", Amount = -100 }
        };
        _handler.QueueJsonResponse(new[] { secondSale, firstSale });
        _handler.QueueJsonResponse(new[] { firstSale, purchase });
        _handler.QueueJsonResponse(new[] { purchase });
        _handler.QueueJsonResponse(journal);
        var who = _me.ResolveCharacter(null);
        var options = new ComputerOptions { DataPath = _dir };
        var history = new HistoryStore(options);
        history.Add(new Snapshot(day.AddDays(-2), who.CharacterId, 100, null, null, 200, null, null, BuyEscrow: 30, SellStock: 10));
        history.Add(new Snapshot(day, who.CharacterId, 125, null, null, null, null, null));
        var ledger = new TradingLedger(_me, history);
        var from = day.AddDays(-7);
        await ledger.CaptureAsync(who, default);
        var first = await ledger.GetPerformanceAsync([who], from, day, default);
        Assert.Contains(_handler.Requests, r => r.RequestUri!.Query.Contains("from_id=2"));
        Assert.Contains(_handler.Requests, r => r.RequestUri!.Query.Contains("from_id=1"));
        Assert.Equal(3, history.Wallet(who.CharacterId).Report(from, day).Archive.Transactions.Count);
        Assert.Empty(history.Wallet(who.CharacterId + 1).Report(from, day).Archive.Transactions);

        // A second process sees persisted fills, carries the opening lot, and stops at the overlap.
        _handler.QueueJsonResponse(Array.Empty<object>()); // open orders
        _handler.QueueJsonResponse(125);
        _handler.Queue404(); // type name
        var reopened = new HistoryStore(options);
        var trading = new TradingOrderService(_me, _sso, reopened);
        var result = await trading.ReviewAsync([who], default, includeSummary: true, days: 7);

        Assert.NotNull(result.Summary);
        Assert.Equal(125m, result.Summary.Wallet);
        Assert.Equal(0m, result.Summary.BuyEscrow);
        var report = result.Summary.Performance;
        Assert.Equal(first.Items, report.Items);
        Assert.Equal(from, report.From);
        Assert.Equal(day, report.Until);
        Assert.Equal(unmatched ? null : 40m, report.Net);
        Assert.Equal(unmatched ? null : 40m / 7, report.PerDay);
        Assert.Equal(unmatched ? 2 : 0, report.MissingBasis);
        Assert.Equal(10m, Assert.Single(report.Items).Fees);
        Assert.Equal(unmatched ? null : 50m, Assert.Single(report.Items).Gross);
        Assert.Null(result.Summary.NetWorth);
        Assert.Equal([340d, null, null], result.Summary.WorthByDay.TakeLast(3));
        Assert.Equal(5, reopened.Journal(who.CharacterId).Count);
    }

    [Fact]
    public async Task TradingLedger_RetriesBackfillAfterAnInterruptedPage()
    {
        var until = DateTime.UtcNow.Date;
        var from = until.AddDays(-7);
        var sale = new WalletTransaction
        {
            Id = 2, JournalRefId = 102, Date = from.AddDays(1), TypeId = 34, UnitPrice = 10,
            Quantity = 1, IsPersonal = true
        };
        var buy = new WalletTransaction
        {
            Id = 1, Date = from.AddDays(-1), TypeId = 34, UnitPrice = 4, Quantity = 1,
            IsBuy = true, IsPersonal = true
        };
        WalletJournalEntry[] journal =
        [
            new() { Id = 102, Date = sale.Date.UtcDateTime, RefType = "market_transaction", Amount = 10 }
        ];
        var who = _me.ResolveCharacter(null);
        var options = new ComputerOptions { DataPath = _dir };
        var store = new HistoryStore(options);
        var ledger = new TradingLedger(_me, store);

        _handler.QueueJsonResponse(new[] { sale }).Queue404().QueueJsonResponse(journal);
        await ledger.CaptureAsync(who, default);
        var interrupted = await ledger.GetPerformanceAsync([who], from, until, default);
        Assert.False(interrupted.FillsCovered);
        Assert.Null(interrupted.Net);
        Assert.Single(store.Wallet(who.CharacterId).Report(from, until).Archive.Transactions);

        _handler.QueueJsonResponse(new[] { sale }).QueueJsonResponse(new[] { sale, buy })
            .QueueJsonResponse(new[] { buy }).QueueJsonResponse(journal);
        var reopened = new TradingLedger(_me, new HistoryStore(options));
        await reopened.CaptureAsync(who, default);
        var recovered = await reopened.GetPerformanceAsync([who], from, until, default);
        Assert.True(recovered.FillsCovered);
        Assert.Equal(6m, recovered.Net);
        Assert.Equal(2, _handler.Requests.Count(r => r.RequestUri!.Query.Contains("from_id=2")));
    }

    [Fact]
    public async Task MarketFees_UsesSuppliedUpwellRateWithSurcharge()
    {
        var skills = new CharSkills
        {
            Skills =
            [
                new() { SkillId = 16622, ActiveLevel = 5 },
                new() { SkillId = 3446, ActiveLevel = 5 },
                new() { SkillId = 16597, ActiveLevel = 4 }
            ]
        };
        var rates = new TradingFeeService(_me);
        _handler.QueueJsonResponse(skills);
        using var known = JsonDocument.Parse(await EconomyTools.MarketFees(_me, rates, 1_000_000_000_001, 1.2m));
        Assert.Equal(1.7m, known.RootElement.GetProperty("broker_pct").GetDecimal());
        Assert.Equal(74m, known.RootElement.GetProperty("relist_discount_pct").GetDecimal());
        Assert.Equal(3.375m, known.RootElement.GetProperty("sales_tax_pct").GetDecimal());

        _handler.QueueJsonResponse(skills);
        using var unknown = JsonDocument.Parse(await EconomyTools.MarketFees(_me, rates, 1_000_000_000_001));
        Assert.False(unknown.RootElement.GetProperty("available").GetBoolean());
        Assert.False(unknown.RootElement.TryGetProperty("broker_pct", out _));
    }

    [Fact]
    public async Task OrderHistory_WeightsVolumeAndKeepsPersonalSidesSeparate()
    {
        _handler.QueueJsonResponse(new[]
        {
            new { type_id = 34, order_id = 1, is_buy_order = true, volume_total = 10, volume_remain = 0, state = "expired", is_corporation = false },
            new { type_id = 34, order_id = 2, is_buy_order = true, volume_total = 90, volume_remain = 60, state = "expired", is_corporation = false },
            new { type_id = 34, order_id = 3, is_buy_order = false, volume_total = 100, volume_remain = 20, state = "cancelled", is_corporation = false },
            new { type_id = 34, order_id = 4, is_buy_order = false, volume_total = 100, volume_remain = 100, state = "cancelled", is_corporation = true }
        });
        _handler.Queue404(); // type name
        var trading = new TradingOrderService(_me, _sso, new HistoryStore(new ComputerOptions { DataPath = _dir }));
        using var json = JsonDocument.Parse(await MeTools.Orders(_me, trading, view: MeTools.OrdersView.Closed));
        Assert.Equal(60, json.RootElement.GetProperty("summary").GetProperty("overall_fill_rate_pct").GetDecimal());
        var rows = json.RootElement.GetProperty("data");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal("buy", rows[0].GetProperty("side").GetString());
        Assert.Equal(40, rows[0].GetProperty("fill_rate_pct").GetDecimal());
        Assert.Equal(1, rows[0].GetProperty("expired").GetInt32());
        Assert.Equal(80, rows[1].GetProperty("fill_rate_pct").GetDecimal());
        Assert.Equal(1, rows[1].GetProperty("cancelled").GetInt32());
    }

    [Fact]
    public async Task Actions_RefuseWithoutTheActionScope()
    {
        using var readOnly = new ReadOnlyFixture();
        var result = await ActionTools.SetDestination(readOnly.Me, readOnly.Search, readOnly.Sde, "Jita", ct: CancellationToken.None);

        Assert.Contains("lacks esi-ui.write_waypoint.v1", result);
        Assert.Empty(readOnly.Handler.Requests);
    }

    [Fact]
    public async Task MailContactsAndCalendarUseGrantedEveScopes()
    {
        const string contact = "Demo Contact";
        var names = new { characters = new[] { new { id = 90000002, name = contact } } };
        _handler.QueueJsonResponse(names).QueueJsonResponse(42)
            .QueueJsonResponse(names).QueueResponse(HttpStatusCode.NoContent)
            .QueueJsonResponse(new[] { new { event_id = 7, title = "Fleet op" } })
            .QueueResponse(HttpStatusCode.NoContent);

        using var mail = JsonDocument.Parse(await ActionTools.SendMail(_me, _sso, _search, contact, "Hello", "Body"));
        using var contacts = JsonDocument.Parse(await ActionTools.SetContact(_me, _sso, _search, contact, remove: true));
        using var events = JsonDocument.Parse(await MeTools.RawEsi(_me, "calendar"));
        var eventId = events.RootElement.GetProperty("data")[0].GetProperty("event_id").GetInt64();
        using var calendar = JsonDocument.Parse(await ActionTools.RespondToCalendar(_me, _sso, eventId, "accepted"));

        Assert.True(mail.RootElement.GetProperty("sent").GetBoolean());
        Assert.Equal(42, mail.RootElement.GetProperty("mail_id").GetInt64());
        Assert.Equal("removed", contacts.RootElement.GetProperty("done").GetString());
        Assert.Equal("accepted", calendar.RootElement.GetProperty("response").GetString());
        var writes = _handler.Requests.Where(request => request.Method != HttpMethod.Get
            && request.Headers.Authorization?.Parameter == "access-token");
        Assert.Collection(writes,
            request => Assert.Equal((HttpMethod.Post, "/characters/90000001/mail"), (request.Method, request.RequestUri!.AbsolutePath)),
            request => Assert.Equal((HttpMethod.Delete, "/characters/90000001/contacts"), (request.Method, request.RequestUri!.AbsolutePath)),
            request => Assert.Equal((HttpMethod.Put, "/characters/90000001/calendar/7"), (request.Method, request.RequestUri!.AbsolutePath)));
    }

    [Fact]
    public async Task SendMail_OnlyToCharactersCorporationsAlliances()
    {
        _handler.QueueJsonResponse(new { systems = new[] { new { id = 30000142, name = "Jita" } } });

        var result = await ActionTools.SendMail(_me, _sso, _search, "Jita", "hi", "body", ct: CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task SendMailEscapesLiteralTextAndNormalizesLineEndings()
    {
        const string contact = "Demo Contact";
        _handler.QueueJsonResponse(new { characters = new[] { new { id = 90000002, name = contact } } }).QueueJsonResponse(42);

        await ActionTools.SendMail(_me, _sso, _search, contact, "Subject", "Stage at <Jita 4-4>\r\nA & B\r\"quote\" 'apostrophe' é\nDone");

        using var body = JsonDocument.Parse(_handler.RequestBodies[^1]!);
        Assert.Equal("Stage at &lt;Jita 4-4&gt;<br>A &amp; B<br>\"quote\" 'apostrophe' é<br>Done", body.RootElement.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData("../../corporations/1/wallets")]
    [InlineData("https://evil.example/steal")]
    [InlineData("contracts#x")]
    [InlineData("%2e%2e/%2e%2e/corporations/1/wallets")]
    [InlineData("corp:../../alliances")]
    [InlineData("corp:")]
    [InlineData(@"..\..\corporations")]
    [InlineData(@"assets\..\..\x")]
    [InlineData("")]
    public async Task RawEsi_RejectsRoutesThatCouldEscape(string route)
    {
        var result = await MeTools.RawEsi(_me, route, ct: CancellationToken.None);

        Assert.StartsWith("Invalid parameter", result);
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task CharacterReadsReportMissingScopesBeforeCallingEsi()
    {
        using var pilot = new ActionToolsTests(SsoOptions.DefaultScopes.ToList());
        const string prefix = "Test Pilot's login lacks ";
        const string suffix = ". Use eve_auth_login with character 'Test Pilot' and scope 'read'.";
        Assert.Equal(prefix + "esi-wallet.read_character_wallet.v1" + suffix, await MeTools.Wallet(pilot._me));
        Assert.Equal(prefix + "esi-skills.read_skills.v1" + suffix, await MeTools.Skills(pilot._me));
        Assert.Equal(prefix + "esi-calendar.read_calendar_events.v1" + suffix,
            await MeTools.RawEsi(pilot._me, "calendar/42/attendees/?page=1"));
        Assert.Equal(prefix + "esi-corporations.read_projects.v1" + suffix,
            await MeTools.RawEsi(pilot._me, "corp:projects/84"));
        Assert.Empty(pilot._handler.Requests);
    }

    [Fact]
    public async Task RawEsi_ScopesRequestsToTheCharacter()
    {
        _handler.QueueJsonResponse(new[] { new { contract_id = 1 } });

        await MeTools.RawEsi(_me, "contracts", ct: CancellationToken.None);

        Assert.Contains("/characters/90000001/contracts", _handler.LastRequest.RequestUri!.ToString());
        Assert.Equal("access-token", _handler.LastRequest.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task RawEsi_CorpRoutesStayUnderTheCorporation()
    {
        _handler.QueueJsonResponse(new { corporation_id = 98000001 });
        _handler.QueueJsonResponse(new[] { new { project_id = 1 } });

        await MeTools.RawEsi(_me, "corp:projects", ct: CancellationToken.None);

        Assert.Contains("/corporations/98000001/projects", _handler.LastRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task RawEsi_ReconstructsCalendarRowsFromByteBoundedPages()
    {
        var events = Enumerable.Range(1, 40).Select(id => new
        {
            event_id = id,
            title = $"Event {id}: " + string.Concat(Enumerable.Repeat("✦🌌\"", 55))
        }).ToArray();
        _handler.QueueJsonResponse(events, expiresIn: TimeSpan.FromMinutes(5), pages: 3);
        const string route = "calendar?page=2";
        var seen = new List<int>();
        string? cursor = null;
        do
        {
            using var result = BoundedRawEsi(await MeTools.RawEsi(_me, route, limit: 25, cursor: cursor));
            var root = result.RootElement;
            Assert.Equal(3, root.GetProperty("total_pages").GetInt32());
            Assert.Equal(events.Length, root.GetProperty("total").GetInt32());
            Assert.Equal(seen.Count, root.GetProperty("offset").GetInt32());
            Assert.True(root.GetProperty("untrusted").GetBoolean());
            var data = root.GetProperty("data");
            Assert.Equal(data.GetArrayLength(), root.GetProperty("returned").GetInt32());
            Assert.InRange(data.GetArrayLength(), 1, 24);
            foreach (var row in data.EnumerateArray())
            {
                int id = row.GetProperty("event_id").GetInt32();
                Assert.Equal(events[id - 1].title, row.GetProperty("title").GetString());
                seen.Add(id);
            }
            cursor = NextCursor(root);
        } while (cursor is not null && seen.Count < events.Length);

        Assert.Null(cursor);
        Assert.Equal(events.Select(row => row.event_id), seen);
        Assert.Single(_handler.Requests);
        Assert.Contains("page=2", _handler.LastRequest.RequestUri!.Query);
    }

    [Fact]
    public async Task RawEsi_PagesObjectsAndOversizedFieldsWithoutLosingTheNextField()
    {
        var text = string.Concat(Enumerable.Repeat("🌌/\n", 2000));
        var fields = new Dictionary<string, object?>
        {
            ["nested/~"] = new { body = text },
            ["value"] = null
        };
        _handler.QueueJsonResponse(fields, expiresIn: TimeSpan.FromMinutes(5));
        const string route = "projects";
        using var last = await ReadFragments(detail: null, expectedOffset: 0, outPage =>
            Assert.Equal(text, outPage.GetProperty("nested/~").GetProperty("body").GetString()));
        var cursor = NextCursor(last.RootElement);
        Assert.NotNull(cursor);
        using var second = BoundedRawEsi(await MeTools.RawEsi(_me, route, cursor: cursor));
        var field = Assert.Single(second.RootElement.GetProperty("data").EnumerateObject());
        Assert.Equal("value", field.Name);
        Assert.Equal(JsonValueKind.Null, field.Value.ValueKind);
        Assert.Null(NextCursor(second.RootElement));

        using var detailPage = await ReadFragments("/nested~1~0/body", expectedOffset: 0,
            value => Assert.Equal(text, value.GetString()));
        Assert.Null(NextCursor(detailPage.RootElement));
        Assert.Single(_handler.Requests);

        async Task<JsonDocument> ReadFragments(string? detail, int expectedOffset, Action<JsonElement> assertValue)
        {
            var fragments = new StringBuilder();
            string? next = null;
            for (int i = 0; i < 20; i++)
            {
                var result = BoundedRawEsi(await MeTools.RawEsi(_me, route, detail: detail, cursor: next));
                var root = result.RootElement;
                Assert.True(root.GetProperty("untrusted").GetBoolean());
                Assert.Equal(expectedOffset, root.GetProperty("offset").GetInt32());
                Assert.Equal(fragments.Length, root.GetProperty("fragment_offset").GetInt32());
                fragments.Append(root.GetProperty("fragment").GetString());
                if (root.GetProperty("returned").GetInt32() == 1)
                {
                    using var assembled = JsonDocument.Parse(fragments.ToString());
                    assertValue(assembled.RootElement);
                    return result;
                }
                next = NextCursor(root);
                Assert.NotNull(next);
                result.Dispose();
            }
            throw new InvalidOperationException("The oversized field never completed.");
        }
    }

    [Fact]
    public async Task RawEsi_SeparatesUnavailableDataFromAnEmptyPage()
    {
        _handler.Queue404().QueueJsonResponse(Array.Empty<object>());
        using var unavailable = BoundedRawEsi(await MeTools.RawEsi(_me, "calendar"));
        Assert.Equal("unavailable", unavailable.RootElement.GetProperty("status").GetString());
        Assert.False(unavailable.RootElement.TryGetProperty("total", out _));
        Assert.False(unavailable.RootElement.TryGetProperty("data", out _));

        using var empty = BoundedRawEsi(await MeTools.RawEsi(_me, "calendar"));
        Assert.Equal(0, empty.RootElement.GetProperty("total").GetInt32());
        Assert.Empty(empty.RootElement.GetProperty("data").EnumerateArray());
        Assert.Null(NextCursor(empty.RootElement));
    }

    [Fact]
    public async Task RawEsi_RejectsInvalidOrMismatchedPagingArguments()
    {
        Assert.Contains("limit", await MeTools.RawEsi(_me, "calendar", limit: 0));
        Assert.Contains("cursor", await MeTools.RawEsi(_me, "calendar", cursor: "garbage"));
        Assert.Empty(_handler.Requests);

        _handler.QueueJsonResponse(new[] { 1, 2, 3 }, expiresIn: TimeSpan.FromMinutes(5));
        using var first = BoundedRawEsi(await MeTools.RawEsi(_me, "calendar", limit: 1));
        var cursor = NextCursor(first.RootElement);
        Assert.NotNull(cursor);
        Assert.Contains("cursor", await MeTools.RawEsi(_me, "calendar?page=2", cursor: cursor));
        Assert.Contains("cursor", await MeTools.RawEsi(_me, "calendar", detail: "/0", cursor: cursor));
        Assert.Contains("detail", await MeTools.RawEsi(_me, "calendar", detail: "/missing"));
        Assert.Single(_handler.Requests);

        using var second = BoundedRawEsi(await MeTools.RawEsi(_me, "calendar", limit: 2, cursor: cursor));
        Assert.Equal(new[] { 2, 3 }, second.RootElement.GetProperty("data").EnumerateArray().Select(row => row.GetInt32()));
        Assert.Null(NextCursor(second.RootElement));
    }

    [Fact]
    public async Task RawEsi_PropagatesCancellationWhileReadingEsi()
    {
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.QueueJsonResponse(Array.Empty<object>());
        _handler.BeforeResponse = (_, token) =>
        {
            requested.SetResult();
            return Task.Delay(Timeout.Infinite, token);
        };
        var pending = MeTools.RawEsi(_me, "calendar", ct: ct.Token);
        await requested.Task.WaitAsync(ct.Token);
        await ct.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    private static JsonDocument BoundedRawEsi(string result)
    {
        Assert.InRange(Encoding.UTF8.GetByteCount(result), 1, ToolOutput.ByteBudget);
        return JsonDocument.Parse(result);
    }

    private static string? NextCursor(JsonElement page)
        => page.TryGetProperty("next_cursor", out var cursor) ? cursor.GetString() : null;

    /// <summary>A second pilot that granted only read scopes.</summary>
    private sealed class ReadOnlyFixture : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "evebc-ro-" + Guid.NewGuid().ToString("N"));
        public MockHttpMessageHandler Handler { get; }
        public CharacterDataService Me { get; }
        public EveSsoService Sso { get; }
        public SearchService Search { get; }
        public SdeService Sde { get; }

        public ReadOnlyFixture()
        {
            DataPathOptions.CreatePrivateDirectory(_dir);
            var (client, handler) = TestEsiClientFactory.Create();
            Handler = handler;
            var options = new SsoOptions { ClientId = "test-client", TokenFile = Path.Combine(_dir, "tokens.bin") };
            var store = new TokenStore(options);
            store.Upsert(new StoredCharacter(1, "Reader", "refresh", SsoOptions.DefaultReadScopes.ToList(), DateTimeOffset.UtcNow));
            Sso = new EveSsoService(options, store, new HttpClient(), NullLogger<EveSsoService>.Instance);
            Sso.SeedAccessToken(1, "t", TimeSpan.FromMinutes(20));
            Search = new SearchService(client);
            Me = new CharacterDataService(client, Sso, new UniverseService(client), Search, new MarketService(client));
            Sde = new SdeService(new SdeOptions { Path = Path.Combine(_dir, "no-sde") }, NullLogger<SdeService>.Instance);
        }

        public void Dispose() => Directory.Delete(_dir, recursive: true);
    }
}
