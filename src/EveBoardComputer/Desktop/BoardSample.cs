using EveBoardComputer.Services;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Desktop;

internal static partial class BoardSample
{
    internal const string PairPin = "0427", PhoneHost = "board.demo.ts.net";
    internal static readonly string PairSecret = new('a', 43);
    internal static readonly (string Url, string Kind)[] Networks =
        [("http://192.168.1.4:8790", "local network"), ("http://100.64.0.10:8790", "Tailscale")];

    internal static bool LimitedAccess(string? sample) => sample is "settings-characters-limited-access" or "timers-limited-access";

    internal static StoredCharacter[] Pilots(DateTimeOffset now, bool multibox = false, bool limitedAccess = false)
    {
        string[] names = multibox ? ["Demo Pilot", "Demo Trader", "Demo Scout", "Demo Hauler"] : ["Demo Pilot", "Demo Trader"];
        return names.Select((name, i) => new StoredCharacter(i + 1, name, "",
            limitedAccess && i == 1
                ? SsoOptions.DefaultReadScopes.Where(scope => scope != "esi-planets.manage_planets.v1").ToList()
                : BoardSignIn.Scopes.ToList(), now)).ToArray();
    }

    internal static WatchersFeature.TradingInboxPilot[] TradingChecks(DateTimeOffset now, bool singleOrder = false)
    {
        WatchersFeature.TradingInboxPilot[] checks =
        [
            new(1, "Demo Pilot", now.UtcDateTime.AddMinutes(-2), "ready",
                [new(1, "Demo Pilot", 1, "Large Skill Injector", "Jita IV - Moon 4", "Undercut", 921_500_000, 919_900_000,
                    now.AddMinutes(-4), now.AddDays(1), now.AddMinutes(-2), now.AddMinutes(-2), now.AddMinutes(3), "ready")]),
            new(2, "Demo Trader", now.UtcDateTime.AddMinutes(-7), "ready",
                [new(2, "Demo Trader", 6, "Nanite Repair Paste", "Jita IV - Moon 4", "Outbid", 38_500, 38_510,
                    now.AddMinutes(-12), now.AddDays(2), now.AddMinutes(-7), now.AddMinutes(-7), now.AddMinutes(3), "ready")])
        ];
        return singleOrder ? [checks[1]] : checks;
    }

    internal static WatchersFeature.PilotDeadlines[] Deadlines(DateTime now, bool fullInbox = false, bool limitedAccess = false)
    {
        WatchersFeature.Deadline[] idle = fullInbox
            ? [new("extractor_idle", now.AddMinutes(-8), Count: 2, Subject: "Siseide III")] : [];
        WatchersFeature.DeadlineCheck[] industry = fullInbox
            ? [new("Industry", now, now, "ready", [new("jobs_ready", Count: 2)])] : [];
        WatchersFeature.DeadlineCheck pi = limitedAccess
            ? new("PI", default, null, "permission_required", [])
            : new("PI", now, now, "ready", []);
        return
        [
            new(1, "Demo Pilot", [new("Skills", now, now, "ready", [new("training", now.AddHours(6))]),
                new("PI", now, now, "ready", [new("extractor", now.AddMinutes(32), Subject: "Siseide IV"), .. idle])]),
            new(2, "Demo Trader", [.. industry,
                new("Contracts", now, now, "ready", [new("contract_due", now.AddMinutes(48), Subject: "Jita delivery")]),
                new("War notices", now, now, "ready", [new("war_starts", now.AddMinutes(17), Subject: "#1472")]),
                new("Skills", now, now.AddMinutes(-42), "stale", []), pi])
        ];
    }

    internal static RouteFeature.WatchedRoute ShipRoute(bool camp, DateTime now)
    {
        var at = now.AddMinutes(-2);
        return camp
            ? new("Huola", "watching", 3, ["Auga", "Kourmonen", "Huola"],
                [new("Auga", "the Amamake gate", 1, "arrival", "likely_camp",
                    at.AddMinutes(-5), at, "Killmails", "3 observed losses") { Kills = 3 }],
                null, WatchOnly: false) { Checked = [true, true, false] }
            : new("Rens", "watching", 3, ["Osoggur", "Abudban", "Rens"], [], null, WatchOnly: false)
                { Checked = [true, true, false] };
    }

    internal static Alert Tackle(DateTime now)
    {
        var at = now.AddSeconds(-4);
        return new(at, 2, "combat", "Tackled", RuleId: "fight.tackle",
            Delivery: new("demo-alt-tackle", 4, "Tackled", 3, "Demo Hauler", "Dal",
                at, at.AddSeconds(20), at.AddMinutes(5), Source: "Hostile Pilot · Demo Ship"));
    }

    internal static Alert UndockCharge(DateTime now)
    {
        var at = now.AddSeconds(-5);
        var delivery = GameLogFeature.UndockChargeDelivery(1, "Demo Pilot", at, ["Small Capacitor Booster II"]);
        return new(at, 2, "briefing", delivery.Title, RuleId: GameLogFeature.UndockChargeWarning, Delivery: delivery);
    }

    internal static Alert Camp(DateTime now)
    {
        var at = now.AddMinutes(-2);
        return new(at, 2, "intel", "Three ship losses at the Amamake gate in Auga.", RuleId: "route.camp_ahead",
            SystemId: 30002537, Subject: "Amamake gate",
            Delivery: new("demo-camp", 1, RouteFeature.CampAhead, 1, "Demo Pilot", "Amamake gate · Auga",
                at, at.AddMinutes(3), at.AddMinutes(5), Source: "zKill · 3 observed losses"));
    }
    internal static RouteFeature.RouteNotice Reroute(string state) => state switch
    {
        "auto" => new(1, "Demo Pilot", "Rerouted", "Avoided Auga / Amamake gate", "+2 jumps · -1 low-sec",
            StopRouteId: Guid.Parse("16700000-0000-0000-0000-000000000011")),
        "evidence" => new(1, "Demo Pilot", RouteFeature.NotRerouted, "Osoggur / Amamake gate",
            "2 jumps ahead", Reason: RouteFeature.NoSaferRoute, Crossing: 2, CampSystem: "Osoggur", CampSide: "arrival"),
        "security" => new(1, "Demo Pilot", RouteFeature.NotRerouted, "Osoggur / Amamake gate",
            "2 jumps ahead · Detour +3 · 2 low-sec", Reason: RouteFeature.AddsLowSec,
            Crossing: 2, CampSystem: "Osoggur", CampSide: "arrival"),
        _ => new(1, "Demo Pilot", "Likely camp", "Auga / Amamake gate", Reason: RouteFeature.Stopped,
            Crossing: 2, CampSystem: "Auga", CampSide: "arrival")
    };

    internal static RouteFeature.WatchedRoute RerouteWatch(string state) => new RouteFeature.WatchedRoute(state == "stopped" ? "Huola" : "Rens", "watching",
            state == "stopped" ? 4 : 3, state switch
            {
                "security" or "evidence" => ["Amamake", "Osoggur", "Rens"],
                "stopped" => ["Amamake", "Auga", "Kourmonen"],
                _ => ["Amamake", "Dal", "Rens"]
            },
            [], null, WatchOnly: false)
        {
            AutoRerouteStopped = state == "stopped",
            SetBy = "Codex",
            Checked = state == "auto" ? [true, true, true] : []
        };

    internal static MissionPlan.Plan Mission()
    {
        const string title = "The Blockade (Guristas Pirates) (Level 3)";
        return MissionPlan.Parse(title, """
            === Single Pocket ===
            {{NPCTableHead|Initial Group}}
            {{NPCTableRow|Destroyer|1|Pithior Renegade|trigger=Spawns reinforcement 1}}
            {{NPCTableHead|Reinforcement 1}}
            {{NPCTableRow|Battlecruiser|8-9|Pithatis Assassin/Assaulter/Enforcer/Executor|trigger=Highest bounty spawns reinforcement 2}}
            """);
    }
}
