using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;

namespace EveBoardComputer.Desktop;

internal sealed partial class ScanAnalyzer(BoardData data)
{
    internal enum Kind { None, Local, DScan, Probe }

    private BoardComputer computer => data.Computer;

    internal async Task<string?> AnalyzeAsync(Func<Task<string?>> read, Action refresh, CancellationToken stop)
    {
        var fix = computer.FollowedPilot;
        if (!computer.Summary.Active || !fix.Online || fix.SystemName is not { } system
            || ScanMemory.Scope.For(fix) is not { } scope)
            return "Pilot or system unavailable";

        var at = data.Now;
        string? text;
        try { text = await read().WaitAsync(stop); }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or InvalidOperationException or IOException)
        {
            return "Clipboard busy";
        }
        stop.ThrowIfCancellationRequested();
        if (!StillFollowing()) return "Copy from the followed pilot in this system";
        var kind = text is { Length: > 0 and <= 200_000 } ? Classify(text) : Kind.None;
        if (kind == Kind.None) return "Copy Local, d-scan or probe results";

        var (result, arrivals) = Observe(kind, text!, scope, at, system);
        result = result with
        {
            Pilot = fix.Who!.Name,
            Ship = computer.ForCharacter(null, current => ScanMemory.Scope.For(current) == scope
                ? computer.FightNow().Ship?.Ship : null)
        };
        var pending = kind == Kind.DScan || arrivals.Count > 0;
        computer.Scans.RecordResult(scope, pending ? result with { Findings = [.. result.Findings, "Checking intel…"] } : result);
        refresh();
        if (!pending) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var completed = result;
        try
        {
            var redList = computer.Config.RedList;
            var enriched = await Task.Run(() => EnrichAsync(kind, text!, scope, result, arrivals, redList, timeout.Token), timeout.Token);
            if (!stop.IsCancellationRequested && StillFollowing()) completed = enriched;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"Clipboard intel failed: {ex.Message}");
            completed = result with { Findings = [.. result.Findings, "Intel unavailable"] };
        }
        finally
        {
            computer.Scans.CompleteResult(scope, completed);
        }
        return null;

        bool StillFollowing()
        {
            var current = computer.FollowedPilot;
            return computer.Summary.Active && current.Online && ScanMemory.Scope.For(current) == scope
                && current.Who?.GrantId == fix.Who?.GrantId
                && string.Equals(data.Pilot?.Name ?? fix.Who!.Name, fix.Who!.Name, StringComparison.OrdinalIgnoreCase);
        }
    }

    private (ScanMemory.ScanResult Result, List<string> Arrivals) Observe(
        Kind kind, string text, ScanMemory.Scope scope, DateTime at, string system)
    {
        var findings = new List<string>();
        switch (kind)
        {
            case Kind.Local:
            {
                var names = Lines(text).Select(line => line.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var diff = computer.Scans.Local(scope, names, at);
                var summary = $"{names.Count:N0} copied" + (diff is null ? "" : $" · +{diff.Arrived.Count:N0} / −{diff.Left.Count:N0}");
                if (diff?.Arrived is { Count: > 0 } arrivals)
                    findings.Add($"Added · {string.Join(", ", arrivals.Take(3))}{(arrivals.Count > 3 ? "…" : "")}");
                return (new ScanMemory.ScanResult("Local", at, system, summary, false, findings)
                {
                    ShareLines = [$"{names.Count:N0} pilots copied", .. (diff is null ? Array.Empty<string>()
                        : new[] { $"Local changes · +{diff.Arrived.Count:N0} / -{diff.Left.Count:N0}" })]
                }, diff?.Arrived ?? names);
            }
            case Kind.DScan:
            {
                var entries = DScanParser.Parse(text);
                var probes = entries.Any(e => e.Type.Contains("Combat Scanner Probe", StringComparison.OrdinalIgnoreCase));
                if (probes) findings.Add("Combat scanner probes");
                var added = computer.Scans.Scan(scope, entries, at);
                if (added.Count > 0) findings.Add($"Added · {string.Join(", ", added.Take(4))}{(added.Count > 4 ? "…" : "")}");
                return (new ScanMemory.ScanResult("D-scan", at, system, null, probes, findings)
                {
                    ShareLines = probes ? [$"{entries.Count:N0} contacts copied", "Combat scanner probes"] : [$"{entries.Count:N0} contacts copied"]
                }, []);
            }
            default:
            {
                var rows = Lines(text).Select(line => line.Split('\t')).DistinctBy(c => c[0], StringComparer.OrdinalIgnoreCase).ToList();
                findings.AddRange(rows.GroupBy(c => string.IsNullOrWhiteSpace(c[2]) ? "Unclassified" : c[2].Trim(), StringComparer.OrdinalIgnoreCase)
                    .Take(8).Select(g => $"{g.Key} · {g.Count():N0}"));
                var signatures = rows.Count(r => r[1].Trim().Equals("Cosmic Signature", StringComparison.OrdinalIgnoreCase));
                string[] groups = ["Wormhole", "Combat Site", "Data Site", "Relic Site", "Gas Site", "Ore Site", "Ice Site"];
                var classified = groups.Select(g => (Name: g, Count: rows.Count(r => r[2].Trim().Equals(g, StringComparison.OrdinalIgnoreCase))))
                    .Where(g => g.Count > 0).ToList();
                var unknown = rows.Count - classified.Sum(g => g.Count);
                return (new ScanMemory.ScanResult("Probe", at, system, $"{rows.Count:N0} copied", false, findings)
                {
                    ShareLines = [$"{signatures:N0} signatures / {rows.Count - signatures:N0} anomalies copied",
                        .. classified.Select(g => $"{g.Count:N0} × {g.Name}"), .. (unknown > 0 ? new[] { $"{unknown:N0} unclassified" } : [])]
                }, []);
            }
        }
    }

    private async Task<ScanMemory.ScanResult> EnrichAsync(Kind kind, string text, ScanMemory.Scope scope, ScanMemory.ScanResult result,
        List<string> arrivals, IReadOnlyList<string> redList, CancellationToken stop)
    {
        if (kind == Kind.Local)
        {
            var intel = new PilotIntelService(data.Get<SearchService>(), data.Get<CharacterService>(),
                data.Get<CharacterDataService>(), data.Get<ZkillClient>(), data.Get<SdeService>(),
                data.Get<EsiClient>(), data.Get<IHttpClientFactory>());
            var assessment = await intel.AssessAsync(string.Join("\n", arrivals), scope.PilotId.ToString(CultureInfo.InvariantCulture), redList, stop);
            var flagged = assessment.Ranked.Where(p => p.Dangerous || p.RedListed).Take(2)
                .Select(p => $"{p.Name} · {(p.RedListed ? "Red list" : p.Threat)}{(p.RecentShips?.FirstOrDefault() is { } ship ? $" · {ship}" : "")}").ToList();
            var findings = flagged.Concat(result.Findings).ToList();
            if (assessment.Pilots < arrivals.Count || assessment.Ranked.Any(p => p.Standing is null)
                || assessment.ZkillChecked < assessment.Ranked.Count(p => !p.Friendly && p.Standing is null or <= 0))
                findings.Add("Partial intel");
            result = result with { Warning = flagged.Count > 0, Findings = findings };
        }
        else
        {
            var sde = await data.Get<SdeService>().GetAsync(stop);
            var report = DScanAnalyzer.Analyze(text, sde);
            var hullCounts = DScanShipLines(text, sde).ToArray();
            var threats = report.Threats.Select(t => t.Threat.StartsWith("probes out", StringComparison.OrdinalIgnoreCase)
                ? result.Warning ? null : "Scanner probes" : t.Threat).OfType<string>();
            result = result with
            {
                Summary = $"{report.Ships:N0} {(report.Ships == 1 ? "ship" : "ships")}",
                HullCounts = hullCounts,
                Warning = result.Warning || report.Urgent,
                Findings = [.. result.Findings, .. threats.Take(4),
                    .. (report.UnknownTypes is null ? Array.Empty<string>() : new[] { "Unclassified contacts" })],
                ShareLines = [.. result.ShareLines, .. hullCounts,
                    .. (report.UnknownTypes is null ? Array.Empty<string>() : new[] { "Unclassified contacts" })]
            };
        }
        return result;
    }

    internal static IEnumerable<string> DScanShipLines(string text, SdeLite sde)
    {
        var hulls = DScanParser.Parse(text).Select(e => DScanAnalyzer.ResolveType(e, sde)).OfType<SdeType>()
            .Where(type => sde.Groups.GetValueOrDefault(type.GroupId)?.CategoryId == 6)
            .GroupBy(type => type.Name).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).ToList();
        foreach (var hull in hulls.Take(5)) yield return $"{hull.Count()} × {hull.Key}";
        var other = hulls.Skip(5).Sum(g => g.Count());
        if (other > 0) yield return $"{other} other identified ships";
    }

    private static string[] Lines(string text)
        => text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();

    internal static Kind Classify(string text)
    {
        var lines = Lines(text);
        if (lines.Length == 0) return Kind.None;
        var cols = lines.Select(line => line.Split('\t')).ToList();
        if (cols.All(IsProbeRow)) return Kind.Probe;
        if (cols.All(IsDScanRow)) return Kind.DScan;
        // A single line of ordinary text is indistinguishable from a character name.
        return lines.Length is >= 2 and <= 1000 && lines.All(line => !line.Contains('\t') && PilotName().IsMatch(line.Trim())) ? Kind.Local : Kind.None;
    }

    private static bool IsDScanRow(string[] cols)
        => (cols.Length == 3 || (cols.Length == 4 && long.TryParse(cols[0], out _)))
            && !string.IsNullOrWhiteSpace(cols[^2]) && !string.IsNullOrWhiteSpace(cols[^3])
            && (cols[^1].Trim() == "-" || DScanParser.ParseDistance(cols[^1]) is not null);

    private static bool IsProbeRow(string[] cols)
        => cols.Length is 5 or 6 && SignatureId().IsMatch(cols[0].Trim())
            && (cols[1].Trim().Equals("Cosmic Signature", StringComparison.OrdinalIgnoreCase)
                || cols[1].Trim().Equals("Cosmic Anomaly", StringComparison.OrdinalIgnoreCase))
            && cols[2].Trim().Length <= 60 && ProbeStrength().IsMatch(cols[4].Trim());

    [GeneratedRegex(@"^[0-9]{1,3}(?:[.,][0-9]+)?\s*%$")]
    private static partial Regex ProbeStrength();

    [GeneratedRegex(@"^[a-zA-Z]{3}-[0-9]{3}$")]
    private static partial Regex SignatureId();

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} '\.\-]{1,35}[\p{L}\p{N}\.]$")]
    private static partial Regex PilotName();

}
