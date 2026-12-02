using System.Text.Json;
using System.Text.Json.Serialization;
using EveBoardComputer.Models;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>Pilots of one alliance (or corporation without one) in a list.</summary>
public sealed record PilotGroup(string Group, int Pilots, int Kills7d);

/// <summary>A pilot list assessed: counts, groups, and every pilot ranked by threat (most dangerous first).</summary>
public sealed record PilotAssessment(int Pilots, int NotFound, int Friendly, int HostileByStanding, int Dangerous,
    List<PilotGroup> ByAlliance, List<PilotIntel> Ranked, int ZkillChecked)
{
    /// <summary>How many of the ranked pilots are shown in detail.</summary>
    public const int DetailCount = 40;

    public IEnumerable<PilotIntel> Detail => Ranked.Take(DetailCount);
}

/// <summary>
/// Threat assessment of pilots (a pasted Local list): affiliation, the pilot's contacts and red
/// list, zKillboard history, EVE-KILL's behaviour profile and the public character sheet.
/// Shared by eve_intel_pilots and the clipboard intel.
/// </summary>
public sealed class PilotIntelService(SearchService search, CharacterService chars, CharacterDataService me, ZkillClient zkill,
    SdeService sdeService, Esi.EsiClient esi, IHttpClientFactory httpFactory)
{
    /// <param name="pilots">Names, one per line (Local copy-paste) or comma-separated.</param>
    /// <param name="redList">The pilot's own red list: pilot, corporation or alliance names.</param>
    public async Task<PilotAssessment> AssessAsync(string pilots, string? character, IReadOnlyList<string> redList, CancellationToken ct)
    {
        var names = pilots.Replace("\r", "").Split(['\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(500).ToList();
        if (names.Count == 0)
            throw new ArgumentException("No pilot names given.");
        var ids = (await search.ResolveNamesToIdsAsync(names, ct))?.Characters ?? [];
        if (ids.Count == 0)
            throw new ArgumentException("None of those are character names.");
        var aff = await CharacterDataService.TryReadAsync(
            () => chars.GetAffiliationsAsync(ids.Select(i => i.Id).ToList(), ct), ct);
        var groupNames = await search.TryGetNamesAsync((aff ?? []).SelectMany(a => new long?[] { a.CorporationId, a.AllianceId }).OfType<long>(), ct);

        // Your contacts and corp/alliance (blue/red), if logged in
        Dictionary<long, double>? standings = null;
        CharacterAffiliation? mine = null;
        try
        {
            var who = me.ResolveCharacter(character);
            var contacts = await CharacterDataService.TryReadAsync(() => me.GetAsync<List<ContactRow>>(who, "contacts", ct), ct);
            if (contacts is not null)
            {
                standings = new();
                foreach (var c in contacts)
                    standings[c.ContactId] = c.Standing;
            }
            mine = (await CharacterDataService.TryReadAsync(() => chars.GetAffiliationsAsync([who.CharacterId], ct), ct))
                ?.FirstOrDefault(a => a.CharacterId == who.CharacterId);
        }
        catch (NotLoggedInException) { /* not logged in */ }

        var sde = await sdeService.GetAsync(ct);
        var rows = new List<PilotIntel>();
        foreach (var p in ids.Take(500))
        {
            var a = aff?.FirstOrDefault(x => x.CharacterId == p.Id);
            double? standing = null;
            if (standings is not null)
            {
                if (a is null)
                    standing = standings.TryGetValue(p.Id, out var direct) ? direct : null;
                else
                    standing = new long?[] { p.Id, a.CorporationId, a.AllianceId }.OfType<long>()
                        .Select(id => standings.TryGetValue(id, out var s) ? s : (double?)null).OfType<double>().DefaultIfEmpty(0).MinBy(Math.Abs);
            }
            var friendly = a is not null && mine is not null &&
                (a.CorporationId == mine.CorporationId || (mine.AllianceId is > 0 && a.AllianceId == mine.AllianceId));
            var row = new PilotIntel(p.Id, p.Name, a?.CorporationId, a?.AllianceId, standing, friendly)
            {
                Corporation = a?.CorporationId is { } c ? groupNames.GetValueOrDefault(c) : null,
                Alliance = a?.AllianceId is { } al ? groupNames.GetValueOrDefault(al) : null
            };
            if (redList.Count > 0)
            {
                var corpName = a?.CorporationId is { } cid ? groupNames.GetValueOrDefault(cid) : null;
                var allianceName = a?.AllianceId is { } aid ? groupNames.GetValueOrDefault(aid) : null;
                row.RedListed = redList.Any(r => r.Equals(p.Name, StringComparison.OrdinalIgnoreCase)
                                                 || r.Equals(corpName, StringComparison.OrdinalIgnoreCase)
                                                 || r.Equals(allianceName, StringComparison.OrdinalIgnoreCase));
            }
            rows.Add(row);
        }

        // zKillboard detail for the pilots that are not friendly, most suspicious first
        var detailed = 0;
        var eveKillRemaining = 15;
        foreach (var r in rows.Where(r => !r.Friendly && r.Standing is null or <= 0).Take(40))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var stats = await zkill.CharacterStatsAsync(r.Id, ct);
                r.Apply(stats, sde);
                detailed++;
            }
            catch (Exception ex) when (CharacterDataService.IsReadFailure(ex, ct)) { }
            if (eveKillRemaining > 0)
            {
                eveKillRemaining--;
                await EveKillIntelAsync(httpFactory, r, ct);
            }
            // Public sheet and corp history can be available independently.
            var info = await CharacterDataService.TryReadAsync(
                () => esi.GetAsync<Models.CharacterPublicInfo>($"/characters/{r.Id}/", ct), ct);
            if (info is not null)
            {
                r.AgeDays = (int)(DateTime.UtcNow - info.Birthday).TotalDays;
                r.SecStatus ??= info.SecurityStatus is { } ss ? Math.Round(ss, 1) : null;
            }
            var history = await CharacterDataService.TryReadAsync(
                () => esi.GetAsync<List<CorpHistoryRow>>($"/characters/{r.Id}/corporationhistory", ct), ct);
            if (history is not null)
            {
                r.CorpsLast90d = history.Count(h => h.StartDate > DateTime.UtcNow.AddDays(-90));
                r.CorpsTotal = history.Count;
            }
        }

        var ordered = rows.OrderByDescending(r => r.ThreatScore).ThenBy(r => r.Name).ToList();
        return new PilotAssessment(
            Pilots: rows.Count,
            NotFound: names.Count - ids.Count,
            Friendly: rows.Count(r => r.Friendly || r.Standing > 0),
            HostileByStanding: rows.Count(r => r.Standing < 0),
            Dangerous: rows.Count(r => r.Dangerous),
            ByAlliance: rows.GroupBy(r => r.AllianceId ?? r.CorporationId ?? 0)
                .Select(g => new PilotGroup(groupNames.GetValueOrDefault(g.Key, g.Key.ToString()), g.Count(), g.Sum(r => r.Kills7d ?? 0)))
                .OrderByDescending(g => g.Pilots).Take(10).ToList(),
            Ranked: ordered,
            ZkillChecked: detailed);
    }

    /// <summary>
    /// EVE-KILL (open source, eve-kill.com) derives behaviour from killmails that zKill's stats don't
    /// state outright. Best effort: a slow or missing answer just leaves these flags out.
    /// </summary>
    private static async Task EveKillIntelAsync(IHttpClientFactory httpFactory, PilotIntel r, CancellationToken ct)
    {
        try
        {
            using var http = ThirdPartyHttp.Create(httpFactory);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://eve-kill.com/api/characters/{r.Id}/intel", cts.Token));
            var e = doc.RootElement;
            int Int(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
            bool Bool(string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
            if (Int("cyno_deaths") > 0) { r.Behaviour.Add($"cyno deaths ({Int("cyno_deaths")}): likely hot-drop alt"); r.BehaviourScore += 1.5; }
            if (e.TryGetProperty("bait", out var bait) && bait.GetString() is { } b && b != "None") { r.Behaviour.Add($"bait ({b.ToLowerInvariant()})"); r.BehaviourScore += 1; }
            if (Int("awox_kills") > 0) { r.Behaviour.Add($"awoxer ({Int("awox_kills")} kills on own side)"); r.BehaviourScore += 1; }
            if (Bool("capital_pilot")) r.Behaviour.Add("capital pilot");
            if (e.TryGetProperty("fc", out var fc) && fc.TryGetProperty("likelihood", out var fl) && fl.GetString() is "High" or "Medium")
                r.Behaviour.Add($"fleet commander ({fl.GetString()!.ToLowerInvariant()} likelihood)");
            if (e.TryGetProperty("dominant_style", out var style) && style.GetString() is { } st && st != "Solo" && st.Length > 0)
                r.Behaviour.Add($"mostly flies {st.ToLowerInvariant()}");
        }
        catch (Exception ex) when (CharacterDataService.IsReadFailure(ex, ct)) { }
    }

    private sealed class CorpHistoryRow
    {
        [JsonPropertyName("corporation_id")] public long CorporationId { get; set; }
        [JsonPropertyName("start_date")] public DateTime StartDate { get; set; }
    }

    private sealed class ContactRow
    {
        [JsonPropertyName("contact_id")] public long ContactId { get; set; }
        [JsonPropertyName("standing")] public double Standing { get; set; }
    }
}

/// <summary>One pilot: affiliation, standing, zKillboard and EVE-KILL findings, and the threat they add up to.</summary>
public sealed class PilotIntel(long id, string name, long? corp, long? alliance, double? standing, bool friendly)
{
    public long Id { get; } = id;
    public string Name { get; } = name;
    public long? CorporationId { get; } = corp;
    public long? AllianceId { get; } = alliance;
    public string? Corporation { get; init; }
    public string? Alliance { get; init; }
    public double? Standing { get; } = standing;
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
            if (Standing is null) f.Add("standings_unavailable");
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
        _ => Kills7d is null && !RedListed && Standing is null or 0 ? "unknown" : "quiet"
    };

    /// <summary>Rated "dangerous" or "very dangerous".</summary>
    public bool Dangerous => Score >= 6;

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
                return $"{sde.TypeName(t)}{(group is null ? "" : $" ({group})")}";
            }).ToList();
    }
}
