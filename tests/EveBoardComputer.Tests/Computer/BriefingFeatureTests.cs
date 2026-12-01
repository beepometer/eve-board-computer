using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

public sealed class BriefingFeatureTests
{
    [Fact]
    public async Task OpportunitiesAreCachedSeparatelyForEachPilotAndForGuestBriefings()
    {
        var folder = Directory.CreateTempSubdirectory("evebc-briefing-");
        try
        {
            var (esi, handler) = TestEsiClientFactory.Create();
            using var client = esi;
            var ssoOptions = new SsoOptions { ClientId = "test", TokenFile = Path.Combine(folder.FullName, "tokens.bin") };
            var tokens = new TokenStore(ssoOptions);
            var now = DateTimeOffset.UtcNow;
            tokens.Upsert(new StoredCharacter(1, "New pilot", "refresh", ["esi-skills.read_skillqueue.v1"], now));
            tokens.Upsert(new StoredCharacter(2, "Veteran pilot", "refresh", ["esi-skills.read_skillqueue.v1"], now));
            using var http = new HttpClient();
            var sso = new EveSsoService(ssoOptions, tokens, http, NullLogger<EveSsoService>.Instance);
            sso.SeedAccessToken(1, "new-pilot", TimeSpan.FromMinutes(20));
            sso.SeedAccessToken(2, "veteran-pilot", TimeSpan.FromMinutes(20));

            var me = new CharacterDataService(esi, sso, new UniverseService(esi), new SearchService(esi), new MarketService(esi));
            var options = new ComputerOptions { DataPath = folder.FullName };
            using var settings = new SettingsStore(null);
            var speech = new SpeechService(settings, options, NullLogger<SpeechService>.Instance);
            var alerts = new AlertBus(settings, options, speech, new AlertJournal(options.Folder), []);
            var tables = new SdeTables(new SdeService(new SdeOptions { Path = folder.FullName }, NullLogger<SdeService>.Instance));
            var briefing = new BriefingFeature(sso, me, new HistoryStore(options), alerts, new PilotTracker(), NullLogger<BriefingFeature>.Instance, tables);

            void QueueJobs() => handler
                .QueueJsonResponse(new { campaigns = Array.Empty<object>() })
                .QueueJsonResponse(new
                {
                    freelance_jobs = new[]
                    {
                        new { id = "new", name = "Starter job", state = "Active", reward = new { remaining = 5_000_000 } },
                        new { id = "all", name = "Regular job", state = "Active", reward = new { remaining = 2_000_000 } }
                    }
                })
                .QueueJsonResponse(new { configuration = new { method = "KillNPC" }, access_and_visibility = new { restrictions = new { maximum_age = 30 } } })
                .QueueJsonResponse(new { configuration = new { method = "KillNPC" } });

            QueueJobs(); // guest
            Assert.Contains(await briefing.BriefingAsync(3, default), line => line.Contains("Starter job"));
            handler.QueueJsonResponse(Array.Empty<object>(), expiresIn: TimeSpan.FromMinutes(30))
                .QueueJsonResponse(new { birthday = now.UtcDateTime.AddDays(-100), race_id = 1 });
            QueueJobs();
            Assert.Contains(await briefing.BriefingAsync(2, default), line => line.Contains("Regular job"));
            handler.QueueJsonResponse(Array.Empty<object>(), expiresIn: TimeSpan.FromMinutes(30))
                .QueueJsonResponse(new { birthday = now.UtcDateTime.AddDays(-10), race_id = 2 });
            QueueJobs();
            Assert.Contains(await briefing.BriefingAsync(1, default), line => line.Contains("Starter job"));

            var sent = handler.Requests.Count;
            Assert.Contains(await briefing.BriefingAsync(2, default), line => line.Contains("Regular job"));
            Assert.Contains(await briefing.BriefingAsync(1, default), line => line.Contains("Starter job"));
            Assert.Contains(await briefing.BriefingAsync(3, default), line => line.Contains("Starter job"));
            Assert.Equal(sent, handler.Requests.Count);
        }
        finally { folder.Delete(recursive: true); }
    }
}
