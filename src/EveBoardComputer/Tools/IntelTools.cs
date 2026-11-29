using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

/// <summary>
/// Pilot and scan intelligence: threat assessment of a pasted Local member
/// list (affiliation + zKillboard history + your contacts), and d-scan
/// analysis (ship classes, threats, tackle, capitals, probes, bubbles).
/// </summary>
[McpServerToolType]
public static partial class IntelTools
{
    // ---- pilot threat assessment ----

    [McpServerTool(Name = "eve_intel_pilots"), Description("Threat assessment of pilots: paste the Local member list (select all in Local, Ctrl+C) or a list of names. For each pilot: corp/alliance, your standing toward them, zKillboard 7-day kills, danger and gang ratios, solo kills, ships they fly recently, time zone — with a threat rating, plus a summary by alliance. Max 40 pilots get zKill detail; the first 15 also get EVE-KILL's behaviour profile (cyno deaths, bait, awoxing, FC, capital pilot).")]
    public static Task<string> Pilots(
        SearchService search,
        CharacterService chars,
        CharacterDataService me,
        ZkillClient zkill,
        SdeService sdeService,
        Esi.EsiClient esi,
        Computer.IBoardComputerView computer,
        IHttpClientFactory httpFactory,
        [Description("Pilot names, one per line (Local copy-paste) or comma-separated")] string pilots,
        [Description("Optional: your character (for contacts/standings)")] string? character = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var names = pilots.Replace("\r", "").Split(['\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList();
            if (names.Count == 0)
                throw new ArgumentException("No pilot names given.");
            var ids = (await search.ResolveNamesToIdsAsync(names, ct))?.Characters ?? [];
            if (ids.Count == 0)
                throw new ArgumentException("None of those are character names.");
            var aff = await chars.GetAffiliationsAsync(ids.Select(i => i.Id).ToList(), ct) ?? [];
            var groupNames = await search.TryGetNamesAsync(aff.SelectMany(a => new long?[] { a.CorporationId, a.AllianceId }).OfType<long>(), ct);

            // Your contacts and corp/alliance (blue/red), if logged in
            var standings = new Dictionary<long, double>();
            long myCorp = 0, myAlliance = 0;
            try
            {
                var who = me.ResolveCharacter(character);
                foreach (var c in await me.GetAsync<List<ContactRow>>(who, "contacts", ct) ?? [])
                    standings[c.ContactId] = c.Standing;
                var mine = (await chars.GetAffiliationsAsync([who.CharacterId], ct))?.FirstOrDefault();
                myCorp = mine?.CorporationId ?? 0;
                myAlliance = mine?.AllianceId ?? 0;
            }
            catch (ArgumentException) { /* not logged in */ }

            var sde = await sdeService.GetAsync(ct);
            // The red list lives in the board computer's settings; without a running engine, check without it
            List<string> red;
            try { red = (await computer.ConfigAsync(ct)).RedList; }
            catch (InvalidOperationException) { red = []; }
            var rows = new List<PilotRow>();
            foreach (var p in ids.Take(500))
            {
                var a = aff.FirstOrDefault(x => x.CharacterId == p.Id);
                var standing = new long?[] { p.Id, a?.CorporationId, a?.AllianceId }.OfType<long>()
                    .Select(id => standings.TryGetValue(id, out var s) ? s : (double?)null).OfType<double>().DefaultIfEmpty(0).MinBy(Math.Abs);
                var friendly = a is not null && (a.CorporationId == myCorp || (myAlliance != 0 && a.AllianceId == myAlliance));
                var row = new PilotRow(p.Id, p.Name, a?.CorporationId, a?.AllianceId, standing, friendly);
                if (red.Count > 0)
                {
                    var corpName = a?.CorporationId is { } cid ? groupNames.GetValueOrDefault(cid) : null;
                    var allianceName = a?.AllianceId is { } aid ? groupNames.GetValueOrDefault(aid) : null;
                    row.RedListed = red.Any(r => r.Equals(p.Name, StringComparison.OrdinalIgnoreCase)
                                                 || r.Equals(corpName, StringComparison.OrdinalIgnoreCase)
                                                 || r.Equals(allianceName, StringComparison.OrdinalIgnoreCase));
                }
                rows.Add(row);
            }

            // zKillboard detail for the pilots that are not friendly, most suspicious first
            var detailed = 0;
            foreach (var r in rows.Where(r => !r.Friendly && r.Standing <= 0).Take(40))
            {
                try
                {
                    var stats = await zkill.CharacterStatsAsync(r.Id, ct);
                    r.Apply(stats, sde);
                    detailed++;
                }
                catch (HttpRequestException) { /* zKill unavailable for this pilot */ }
                if (detailed <= 15)
                    await EveKillIntelAsync(httpFactory, r, ct);
                try
                {
                    // Public character sheet and corp history: age (cyno alts), sec status (flashy), corp hopping
                    var info = await esi.GetAsync<Models.CharacterPublicInfo>($"/characters/{r.Id}/", ct);
                    if (info is not null)
                    {
                        r.AgeDays = (int)(DateTime.UtcNow - info.Birthday).TotalDays;
                        r.SecStatus ??= info.SecurityStatus is { } ss ? Math.Round(ss, 1) : null;
                    }
                    var history = await esi.GetAsync<List<CorpHistoryRow>>($"/characters/{r.Id}/corporationhistory", ct) ?? [];
                    r.CorpsLast90d = history.Count(h => h.StartDate > DateTime.UtcNow.AddDays(-90));
                    r.CorpsTotal = history.Count;
                }
                catch (Esi.EsiApiException) { /* public data unavailable */ }
            }

            var ordered = rows.OrderByDescending(r => r.ThreatScore).ThenBy(r => r.Name).ToList();
            return new
            {
                pilots = rows.Count,
                not_found = names.Count - ids.Count,
                friendly = rows.Count(r => r.Friendly || r.Standing > 0),
                hostile_by_standing = rows.Count(r => r.Standing < 0),
                dangerous = rows.Count(r => r.Threat is "dangerous" or "very dangerous"),
                by_alliance = rows.GroupBy(r => r.AllianceId ?? r.CorporationId ?? 0)
                    .Select(g => new { group = groupNames.GetValueOrDefault(g.Key, g.Key.ToString()), pilots = g.Count(), kills_7d = g.Sum(r => r.Kills7d ?? 0) })
                    .OrderByDescending(g => g.pilots).Take(10).ToList(),
                pilots_detail = ordered.Take(40).Select(r => new
                {
                    name = r.Name,
                    threat = r.Threat,
                    score = r.Score,
                    flags = r.Flags.Count > 0 ? r.Flags : null,
                    age_days = r.AgeDays,
                    corps_last_90d = r.CorpsLast90d,
                    corp = r.CorporationId is { } c ? groupNames.GetValueOrDefault(c) : null,
                    alliance = r.AllianceId is { } al ? groupNames.GetValueOrDefault(al) : null,
                    your_standing = r.Standing != 0 ? r.Standing : (double?)null,
                    friendly = r.Friendly ? true : (bool?)null,
                    kills_7d = r.Kills7d,
                    danger_ratio = r.Danger,
                    gang_ratio = r.Gang,
                    solo_kills = r.SoloKills,
                    ships_lost = r.Lost,
                    recent_ships = r.RecentShips,
                    timezone = r.Timezone,
                    security = r.SecStatus,
                    zkillboard = $"https://zkillboard.com/character/{r.Id}/"
                }).ToList(),
                zkill_checked = detailed,
                note = "score 1-10 combines zKill activity (7-day kills, danger ratio), your red list and standings, flashy security, cyno/cloaky/tackle ships, character age and corp hopping. Friendly = your corp/alliance or positive standing."
            };
        });

    /// <summary>
    /// EVE-KILL (open source, eve-kill.com) derives behaviour from killmails that zKill's stats don't
    /// state outright. Best effort: a slow or missing answer just leaves these flags out.
    /// </summary>
    private static async Task EveKillIntelAsync(IHttpClientFactory httpFactory, PilotRow r, CancellationToken ct)
    {
        try
        {
            using var http = httpFactory.CreateClient(nameof(ZkillClient));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            using var doc = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync($"https://eve-kill.com/api/characters/{r.Id}/intel", cts.Token));
            var e = doc.RootElement;
            int Int(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : 0;
            bool Bool(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True;
            if (Int("cyno_deaths") > 0) { r.Behaviour.Add($"cyno deaths ({Int("cyno_deaths")}): likely hot-drop alt"); r.BehaviourScore += 1.5; }
            if (e.TryGetProperty("bait", out var bait) && bait.GetString() is { } b && b != "None") { r.Behaviour.Add($"bait ({b.ToLowerInvariant()})"); r.BehaviourScore += 1; }
            if (Int("awox_kills") > 0) { r.Behaviour.Add($"awoxer ({Int("awox_kills")} kills on own side)"); r.BehaviourScore += 1; }
            if (Bool("capital_pilot")) r.Behaviour.Add("capital pilot");
            if (e.TryGetProperty("fc", out var fc) && fc.TryGetProperty("likelihood", out var fl) && fl.GetString() is "High" or "Medium")
                r.Behaviour.Add($"fleet commander ({fl.GetString()!.ToLowerInvariant()} likelihood)");
            if (e.TryGetProperty("dominant_style", out var style) && style.GetString() is { } st && st != "Solo" && st.Length > 0)
                r.Behaviour.Add($"mostly flies {st.ToLowerInvariant()}");
            await Task.Delay(120, ct); // gentle with a community service
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException) { }
    }

    private sealed class PilotRow(long id, string name, long? corp, long? alliance, double standing, bool friendly)
    {
        public long Id { get; } = id;
        public string Name { get; } = name;
        public long? CorporationId { get; } = corp;
        public long? AllianceId { get; } = alliance;
        public double Standing { get; } = standing;
        public bool Friendly { get; } = friendly;
        public int? Kills7d { get; private set; }
        public int? Danger { get; private set; }
        public int? Gang { get; private set; }
        public int? SoloKills { get; private set; }
        public int? Lost { get; private set; }
        public double? SecStatus { get; set; }
        public string? Timezone { get; private set; }
        public List<string>? RecentShips { get; private set; }
        public List<string> Tags { get; } = [];

        public bool RedListed { get; set; }
        public int? AgeDays { get; set; }
        public int? CorpsLast90d { get; set; }
        public int? CorpsTotal { get; set; }
        public List<string> RecentGroups { get; } = [];
        /// <summary>EVE-KILL's behaviour profile (second source): cyno deaths, bait, awox, FC, capitals.</summary>
        public List<string> Behaviour { get; } = [];
        public double BehaviourScore { get; set; }

        /// <summary>Flags that explain the score.</summary>
        public List<string> Flags
        {
            get
            {
                var f = new List<string>();
                if (RedListed) f.Add("RED LIST");
                if (Standing < 0) f.Add($"negative standing {Standing:0.#}");
                if (SecStatus <= -5) f.Add("flashy (sec ≤ -5)");
                if (AgeDays < 30) f.Add($"new character ({AgeDays} d): possible cyno/scout alt");
                if (CorpsLast90d >= 4) f.Add($"corp hopping ({CorpsLast90d} corps in 90 d)");
                if (RecentGroups.Any(g => g is "Force Recon Ship" or "Black Ops" or "Covert Ops" or "Stealth Bomber")) f.Add("flies cloaky/cyno-capable ships");
                if (RecentGroups.Any(g => g is "Interdictor" or "Heavy Interdiction Cruiser" or "Interceptor")) f.Add("flies tackle/bubbles");
                if (RecentGroups.Any(g => g is "Dreadnought" or "Carrier" or "Force Auxiliary" or "Supercarrier" or "Titan")) f.Add("capital pilot");
                f.AddRange(Behaviour.Where(b => !f.Contains(b)));
                return f;
            }
        }

        /// <summary>Composite threat 1-10 (0 = friendly).</summary>
        public int Score
        {
            get
            {
                if (Friendly || Standing > 0) return 0;
                double s = 1;
                if (Kills7d is { } k) s += Math.Min(4, Math.Log2(1 + k));          // activity: 1 kill → 1, 15 kills → 4
                if (Danger is { } d) s += d / 100.0 * 1.5;                           // fights rather than feeds
                if (RedListed) s += 3;
                if (Standing < 0) s += 2;
                if (SecStatus <= -5) s += 1;
                if (RecentGroups.Any(g => g is "Force Recon Ship" or "Black Ops" or "Covert Ops" or "Stealth Bomber")) s += 1;
                if (RecentGroups.Any(g => g is "Interdictor" or "Heavy Interdiction Cruiser" or "Interceptor")) s += 0.5;
                if (AgeDays < 30) s += 1;
                if (CorpsLast90d >= 4) s += 0.5;
                s += BehaviourScore;
                return (int)Math.Clamp(Math.Round(s), 1, 10);
            }
        }

        public double ThreatScore => Score;

        public string Threat => Score switch
        {
            0 => "friendly",
            >= 8 => "very dangerous",
            >= 6 => "dangerous",
            >= 4 => "active",
            _ => Kills7d is null && !RedListed && Standing == 0 ? "unknown" : "quiet"
        };

        public void Apply(JsonElement s, SdeLite sde)
        {
            static int? I(JsonElement e, string p) => e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble() : null;
            Danger = I(s, "dangerRatio");
            Gang = I(s, "gangRatio");
            SoloKills = I(s, "soloKills");
            Lost = I(s, "shipsLost");
            Kills7d = s.TryGetProperty("activepvp", out var ap) && ap.TryGetProperty("kills", out var k) && k.TryGetProperty("count", out var kc) ? kc.GetInt32() : 0;
            if (s.TryGetProperty("info", out var info) && info.TryGetProperty("security_status", out var sec) && sec.ValueKind == JsonValueKind.Number)
                SecStatus = Math.Round(sec.GetDouble(), 1);
            if (s.TryGetProperty("recentLabels", out var labels) && labels.ValueKind == JsonValueKind.Object)
                Timezone = labels.EnumerateObject().Where(l => l.Name.StartsWith("tz:"))
                    .OrderByDescending(l => l.Value.TryGetProperty("shipsDestroyed", out var d) ? d.GetInt32() : 0)
                    .Select(l => l.Name[3..].ToUpperInvariant()).FirstOrDefault();
            if (s.TryGetProperty("recentShips", out var ships) && ships.ValueKind == JsonValueKind.Array)
                RecentShips = ships.EnumerateArray().Take(4).Select(x =>
                {
                    var t = x.GetProperty("shipTypeID").GetInt64();
                    var group = sde.Types.TryGetValue(t, out var ty) ? sde.Groups.GetValueOrDefault(ty.GroupId)?.Name : null;
                    if (group is not null) RecentGroups.Add(group);
                    return $"{sde.Types.GetValueOrDefault(t)?.Name ?? t.ToString()}{(group is null ? "" : $" ({group})")}";
                }).ToList();
        }
    }

    private sealed class CorpHistoryRow
    {
        [System.Text.Json.Serialization.JsonPropertyName("corporation_id")] public long CorporationId { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("start_date")] public DateTime StartDate { get; set; }
    }

    [McpServerTool(Name = "eve_redlist"), Description("Your own KOS/red list used by eve_intel_pilots (and shown as RED LIST): add or remove pilot, corporation or alliance names, or list them.")]
    public static Task<string> RedList(
        Computer.IBoardComputerView computer,
        [Description("'list' (default), 'add' or 'remove'")] string action = "list",
        [Description("add/remove: comma-separated names")] string? names = null,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var list = new System.Text.Json.Nodes.JsonArray((names ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(n => (System.Text.Json.Nodes.JsonNode)n).ToArray());
            var settings = action.Trim().ToLowerInvariant() switch
            {
                // Applied inside the engine in one step, so a change made meanwhile in the tray is kept
                "add" => await computer.ConfigureAsync(new System.Text.Json.Nodes.JsonObject { ["_redlistAdd"] = list }, ct),
                "remove" => await computer.ConfigureAsync(new System.Text.Json.Nodes.JsonObject { ["_redlistRemove"] = list }, ct),
                "list" => await computer.ConfigAsync(ct),
                _ => throw new ArgumentException("action must be list, add or remove.", nameof(action))
            };
            return new { red_list = settings.RedList };
        });

    private sealed class ContactRow
    {
        [System.Text.Json.Serialization.JsonPropertyName("contact_id")] public long ContactId { get; set; }
        [System.Text.Json.Serialization.JsonPropertyName("standing")] public double Standing { get; set; }
    }

    // ---- d-scan ----

    private static readonly Dictionary<string, string> ThreatGroups = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Interdictor"] = "bubbles (interdictor)",
        ["Heavy Interdiction Cruiser"] = "bubbles/point (HIC)",
        ["Mobile Warp Disruptor"] = "warp bubble deployed",
        ["Force Recon Ship"] = "cloaky recon (cyno/neuts/jams)",
        ["Combat Recon Ship"] = "recon (neuts/jams/webs)",
        ["Stealth Bomber"] = "bombers",
        ["Covert Ops"] = "covert scanner (probes)",
        ["Black Ops"] = "black ops (cloaky hot-drop)",
        ["Scanner Probe"] = "probes out: someone is scanning",
        ["Interceptor"] = "fast tackle",
        ["Electronic Attack Ship"] = "EWAR frigates",
        ["Dreadnought"] = "CAPITALS", ["Carrier"] = "CAPITALS", ["Force Auxiliary"] = "CAPITALS",
        ["Supercarrier"] = "SUPERCAPITALS", ["Titan"] = "SUPERCAPITALS", ["Lancer Dreadnought"] = "CAPITALS",
        ["Strategic Cruiser"] = "T3 cruisers",
        ["Command Ship"] = "command ships (fleet boosts)",
        ["Logistics"] = "logistics (organized fleet)",
    };

    [McpServerTool(Name = "eve_dscan"), Description("Analyze a d-scan result (select all in the Directional Scanner window, Ctrl+C, paste): counts by ship class, threats (bubbles, tackle, cloaky recons, bombers, capitals, probes, logistics), ships on grid (< 1 AU) vs far, structures and deployables, and an overall read.")]
    public static Task<string> DScan(
        SdeService sdeService,
        [Description("D-scan copy-paste")] string scan,
        CancellationToken ct = default)
        => ToolRunner.RunAsync<object>(async () =>
        {
            var sde = await sdeService.GetAsync(ct);
            var entries = new List<(string Name, string Type, long? TypeId, string Group, long Category, double? DistanceKm)>();
            foreach (var line in scan.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var cols = line.Split('\t');
                // Formats: "ID<TAB>Name<TAB>Type<TAB>Distance" or "Name<TAB>Type<TAB>Distance"
                var off = cols.Length >= 4 && long.TryParse(cols[0], out _) ? 1 : 0;
                if (cols.Length < off + 2) continue;
                var name = cols[off].Trim();
                var type = cols[off + 1].Trim();
                var dist = cols.Length > off + 2 ? ParseDistance(cols[off + 2]) : null;
                long? typeId = sde.TypeByName.TryGetValue(type, out var tid) ? tid : null;
                var group = typeId is { } t && sde.Types.TryGetValue(t, out var ty) ? sde.Groups.GetValueOrDefault(ty.GroupId)?.Name ?? "" : "";
                var cat = typeId is { } t2 && sde.Types.TryGetValue(t2, out var ty2) ? sde.Groups.GetValueOrDefault(ty2.GroupId)?.CategoryId ?? 0 : 0;
                entries.Add((name, type, typeId, group, cat, dist));
            }
            if (entries.Count == 0)
                throw new ArgumentException("Could not read any d-scan lines (expected tab-separated columns).");

            var ships = entries.Where(e => e.Category == 6).ToList();
            const double au = 149_597_870.7;
            var onGrid = ships.Where(e => e.DistanceKm is < 1_000_000).ToList(); // ~ within 0.007 AU
            var threats = entries.Where(e => ThreatGroups.ContainsKey(e.Group))
                .GroupBy(e => ThreatGroups[e.Group]).Select(g => new { threat = g.Key, count = g.Count(), types = g.Select(x => x.Type).Distinct().Take(5).ToList() })
                .OrderByDescending(t => t.count).ToList();

            var read = ships.Count == 0 ? "No ships on scan."
                : threats.Any(t => t.threat.Contains("CAPITAL")) ? "Capitals on scan: leave or dock unless you are part of it."
                : threats.Any(t => t.threat.Contains("bubble")) ? "Bubbles/interdictors on scan: likely a camp; do not warp to gates in line."
                : ships.Count >= 15 ? $"Fleet-sized presence ({ships.Count} ships)."
                : threats.Any(t => t.threat.Contains("cloaky") || t.threat.Contains("black ops")) ? "Cloaky/hot-drop capable ships present."
                : $"{ships.Count} ships, no obvious tackle or capitals.";

            return new
            {
                read,
                ships = ships.Count,
                ships_on_grid = onGrid.Count,
                threats,
                by_class = ships.GroupBy(e => e.Group).Select(g => new { @class = g.Key, count = g.Count(), types = g.GroupBy(x => x.Type).OrderByDescending(x => x.Count()).Take(4).Select(x => $"{x.Key} x{x.Count()}").ToList() })
                    .OrderByDescending(g => g.count).ToList(),
                pilot_named_ships = ships.Count(s => !s.Name.Equals(s.Type, StringComparison.OrdinalIgnoreCase)),
                structures = entries.Where(e => e.Category is 65 or 23 or 40).GroupBy(e => e.Type).Select(g => $"{g.Key} x{g.Count()}").ToList(),
                nearest_ship_au = ships.Where(s => s.DistanceKm is not null).Select(s => (double?)Math.Round(s.DistanceKm!.Value / au, 2)).DefaultIfEmpty(null).Min(),
                unknown_types = entries.Where(e => e.TypeId is null).Select(e => e.Type).Distinct().Take(10).ToList() is { Count: > 0 } u ? u : null
            };
        });

    internal static double? ParseDistance(string text)
    {
        var t = text.Trim().Replace(" ", " ");
        if (t is "" or "-") return null;
        var m = Distance().Match(t);
        if (!m.Success) return null;
        var number = double.Parse(m.Groups[1].Value.Replace(",", "").Replace(" ", ""), CultureInfo.InvariantCulture);
        return m.Groups[2].Value.ToUpperInvariant() switch
        {
            "AU" => number * 149_597_870.7,
            "KM" => number,
            "M" => number / 1000,
            _ => null
        };
    }

    [GeneratedRegex(@"^([\d,\. ]+)\s*(AU|km|m)$", RegexOptions.IgnoreCase)]
    private static partial Regex Distance();
}
