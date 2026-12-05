using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Desktop;

internal static partial class BoardSample
{
    // The rule's expiry and match are absolute UTC labels in the sample fixture.
    private static readonly DateTime AssistantWatchAt = new(2026, 12, 4, 8, 19, 0, DateTimeKind.Utc);

    internal sealed record RouteExample(string Origin, string Destination, Galaxy.RoutePreference Preference,
        RouteService.Preview? Preview = null, bool Detour = false, bool Confirm = false,
        RouteFeature.WatchedRoute? Watch = null, string? Reroute = null, WatchRuleView? AssistantWatch = null);

    internal static RouteExample? SeedRoute(string? sample, DateTime now, RouteDraft route, MissionDraft mission)
    {
        if (sample is null) return null;
        if (sample.StartsWith("ship") && sample != "ship-docked-confessor")
        {
            var state = sample.StartsWith("ship-reroute-") ? sample["ship-reroute-".Length..] : null;
            var watch = state is null ? ShipRoute(sample is "ship" or "ship-maximized", now) : RerouteWatch(state);
            return new("Amamake", watch.Destination, Galaxy.RoutePreference.Safer, Watch: watch, Reroute: state);
        }
        if (sample != "route" && !sample.StartsWith("route-")) return null;
        var example = Route(sample, now);
        route.Open(example.Origin, example.Destination, new(ShowPlanner: false));
        route.UseDetour = example.Detour;
        if (example.Preview?.Checking == true) route.SampleProgress = example.Preview;
        else route.Result = example.Preview;
        if (example.Confirm && example.Preview is { } preview)
            route.Confirmation = new(preview, example.Preference, example.Detour);

        if (sample.StartsWith("route-mission-"))
        {
            var plan = Mission();
            mission.Bind(1);
            mission.Name = "The Blockade";
            mission.Level = 3;
            mission.Faction = "Guristas";
            mission.Filters = sample == "route-mission-level-open";
            mission.Titles = [plan.Title];
            mission.Variant = plan.Title;
            mission.Preview = sample == "route-mission-preview" ? plan : null;
        }
        return example;
    }

    internal static RouteExample Route(string sample, DateTime now)
    {
        var state = sample == "route" ? "preview" : sample["route-".Length..];
        var watchState = state.StartsWith("assistant-watch-") ? state["assistant-watch-".Length..] : null;
        var preference = state is "shortest" or "detour" or "confirm-detour" or "confirm-low-sec"
            ? Galaxy.RoutePreference.Shortest : Galaxy.RoutePreference.Safer;
        var camp = new GateReport("Auga", "the Amamake gate", 1, "arrival", "likely_camp",
            now.AddMinutes(-12), now.AddMinutes(-10), "Killmails",
            "7 kills · 22 min span · same attackers · interdictor", "Vard", now.AddMinutes(-5));
        if (state.StartsWith("reroute-"))
        {
            var failedStop = state == "reroute-stop-retry";
            var reroute = failedStop ? "auto" : state["reroute-".Length..];
            var watch = RerouteWatch(reroute);
            if (failedStop) watch = watch with { AutoRerouteStopped = true };
            return new("Vard", watch.Destination, preference, Watch: watch, Reroute: reroute);
        }
        if (state == "multibox") return new("Vard", "Rens", preference, Watch: ShipRoute(false, now));
        if (state is "waypoint-stop" or "approaching")
        {
            var stopped = state == "waypoint-stop";
            var watch = new RouteFeature.WatchedRoute("Dodixie", stopped ? "watching" : "approaching", stopped ? 4 : null,
                stopped ? ["Chantrousse", "Ourapheh", "Botane"] : [], [], null, WatchOnly: false, DestinationId: 60011866)
            {
                Checked = stopped ? [true, true, true] : [],
                WaypointStop = stopped ? RouteFeature.WaypointStopText("Tierijev") : null
            };
            return new(stopped ? "Tierijev" : "Dodixie", "Dodixie", Galaxy.RoutePreference.Shortest, Watch: watch);
        }
        if (state == "station")
        {
            const string station = "Dodixie IX - Moon 20 - Federation Navy Assembly Plant";
            var watch = new RouteFeature.WatchedRoute(station, "watching", 7, ["Onatoh", "Tannolen", "Tierijev"],
                [], null, WatchOnly: false, DestinationId: 60011866) { DestinationSystem = "Dodixie", Checked = [true, true, true] };
            return new("Sujarento", station, Galaxy.RoutePreference.Shortest, Watch: watch);
        }
        if (state == "blind")
        {
            var watch = new RouteFeature.WatchedRoute("Sujarento", "watching", 7, ["Botane", "Ourapheh", "Chantrousse"],
                [], null, WatchOnly: false) { Checked = [false, false, false] };
            return new("Dodixie", watch.Destination, Galaxy.RoutePreference.Shortest, Watch: watch);
        }
        if (state is "unavailable" or "off-route" or "watching" or "assistant" || watchState is not null)
        {
            var watching = state is "watching" or "assistant" || watchState is not null;
            var watch = new RouteFeature.WatchedRoute("Rens", watching ? "watching" : state.Replace('-', '_'),
                watching ? 2 : null, watching ? ["Auga", "Rens"] : [],
                watching ? [camp,
                    new("Auga", "Rens gate", 1, "departure", "intel_report", now.AddMinutes(-3), now.AddMinutes(-2),
                        "Ink Intel", "Rens gate in Auga +3 hostiles"),
                    new("Amamake", "Vard gate", 0, "arrival", "crossing", now.AddMinutes(-1), now.AddSeconds(-58),
                        "Own log", "")] : [],
                state switch { "unavailable" => "No stargate route", "off-route" => "Docked in Amarr, off route.", _ => null },
                state is not ("unavailable" or "assistant"))
            { SetBy = state == "assistant" ? "Codex" : null };
            var rule = watchState is null ? null : WebUiDemo.Detail<WatchRuleView>("assistant-watch", AssistantWatchAt);
            return new("Amamake", "Rens", preference, Watch: watch,
                AssistantWatch: rule is null ? null : rule with { State = watchState!, LastMatch = watchState == "proposed" ? null : rule.LastMatch });
        }

        if (state.StartsWith("mission-")) return new("Amamake", "", preference);
        var complete = state != "checking";
        var coverage = now.AddSeconds(-20);
        var detour = state is "detour" or "confirm-detour";
        var shortest = Option(
            [(30002537, "Amamake", .44), (30002517, "Gulmorogod", .38), (30002514, "Bosboger", .32), (30002513, "Dammalin", .48)],
            camp with { System = "Gulmorogod" });
        var safer = Option(
            [(30002537, "Amamake", .44), (30002506, "Osoggur", .53), (30002507, "Abudban", .73),
                (30002512, "Alakgur", .56), (30002513, "Dammalin", .48)]);
        if (detour)
        {
            shortest = Option(
                [(30002537, "Amamake", .44), (30002538, "Vard", .38), (30002962, "Ezzara", .18), (30002960, "Starkman", .22),
                    (30002959, "Sifilar", .26), (30002958, "Raa", .31), (30002974, "Mehatoor", .66), (30002969, "Eredan", .70)],
                camp with { System = "Vard" }) with
            {
                Detour = Option(
                    [(30002537, "Amamake", .44), (30002542, "Auga", .39), (30003068, "Kourmonen", .36), (30003063, "Lamaa", .36),
                        (30002957, "Tzvi", .28), (30002958, "Raa", .31), (30002974, "Mehatoor", .66), (30002969, "Eredan", .70)])
            };
            safer = Option(
                [(30002537, "Amamake", .44), (30002506, "Osoggur", .53), (30002507, "Abudban", .73), (30002509, "Odatrik", .82),
                    (30000004, "Jark", .82), (30000005, "Sasta", .81), (30000002, "Lashesih", .75),
                    (30002973, "Lisudeh", .76), (30002969, "Eredan", .70)]);
        }
        var destination = safer.Stops[^1].Name;
        var id = safer.Path[^1];
        var preview = new RouteService.Preview(state == "public" ? null : 1, new(id, id, destination), shortest, safer, !complete);
        return new("Amamake", destination, preference, preview, detour, state.StartsWith("confirm"));

        RouteService.Option Option((long Id, string Name, double Security)[] path, GateReport? report = null)
            => new(path.Select(stop => stop.Id).ToList(), path.Select((stop, index) =>
            {
                var pending = !complete && index == path.Length - 1;
                return new RouteService.Stop(stop.Name, stop.Security, !pending, pending ? null : coverage, pending);
            }).ToList(), report is null ? [] : [report], complete);
    }

    internal static RouteFeature.WatchedRoute ScoutRoute() =>
        new RouteFeature.WatchedRoute("Hek", "watching", 4, ["Votice", "Arifsdald", "Hek"], [], null, WatchOnly: false)
        { Checked = [true, true, false] };
}
