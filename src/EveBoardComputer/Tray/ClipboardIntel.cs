using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

/// <summary>Analyze EVE copies on request, or listen for copies from the followed pilot's client.</summary>
internal sealed partial class ClipboardIntel : NativeWindow, IDisposable
{
    public enum Kind { None, Local, DScan, Probe }

    private const int WmClipboardUpdate = 0x031D;
    private readonly IServiceProvider _services;
    private readonly BoardComputer _computer;
    private readonly Func<uint> _currentSequence;
    private readonly Func<string> _readClipboard;
    private (uint Sequence, ScanMemory.Scope? Scope, DateTime At)? _identifiedCopy;
    private (uint Sequence, ScanMemory.Scope Scope)? _analyzed;
    private readonly CancellationTokenSource _stop = new();

    public ClipboardIntel(IServiceProvider services) : this(services, GetClipboardSequenceNumber, Clipboard.GetText) { }

    internal ClipboardIntel(IServiceProvider services, Func<uint> currentSequence, Func<string> readClipboard)
    {
        _services = services;
        _computer = services.GetRequiredService<BoardComputer>();
        _currentSequence = currentSequence;
        _readClipboard = readClipboard;
        CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // message-only window
        AddClipboardFormatListener(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmClipboardUpdate)
            OnClipboard();
        base.WndProc(ref m);
    }

    private void OnClipboard()
    {
        var sequence = _currentSequence();
        var window = GetForegroundWindow();
        var ownerWindow = GetClipboardOwner();
        var owner = WindowProcessId(ownerWindow);
        if (sequence == 0 || owner == 0 || !IsEveProcess(owner)) return;
        var foregroundOwnsCopy = WindowProcessId(window) == owner;
        var title = WindowTitle(foregroundOwnsCopy ? window : ownerWindow);
        OnClipboard(sequence, title, foregroundOwnsCopy);
    }

    internal void OnClipboard(uint sequence, string title, bool foregroundOwnsCopy)
    {
        if (!title.StartsWith("EVE - ", StringComparison.OrdinalIgnoreCase)) return;
        var fix = _computer.FollowedPilot;
        var scope = IsPilotWindow(title, fix.Who?.Name) && fix.Online ? ScanMemory.Scope.For(fix) : null;
        // Record known provenance in manual mode without reading the clipboard contents.
        var copiedAt = _computer.UtcNow;
        _identifiedCopy = (sequence, scope, copiedAt);
        if (_computer.Config.ClipboardIntel && foregroundOwnsCopy && scope is { } validatedScope)
            AnalyzeClipboard((sequence, validatedScope, copiedAt));
    }

    internal string? AnalyzeClipboard() => AnalyzeClipboard(null);

    private string? AnalyzeClipboard((uint Sequence, ScanMemory.Scope Scope, DateTime At)? automaticCopy)
    {
        var fix = _computer.FollowedPilot;
        if (!_computer.Summary.Active || !fix.Online || fix.SystemName is not { } system || ScanMemory.Scope.For(fix) is not { } scope)
            return "Pilot or system unavailable";

        var sequence = automaticCopy?.Sequence ?? _currentSequence();
        var copiedAt = _computer.UtcNow;
        if (automaticCopy is { } validated)
        {
            if (validated.Scope != scope) return "Copy from the followed pilot in this system";
            copiedAt = validated.At;
        }
        else if (_identifiedCopy is { } copy && copy.Sequence == sequence)
        {
            if (copy.Scope != scope) return "Copy from the followed pilot in this system";
            copiedAt = copy.At;
        }
        if (sequence != 0 && _analyzed == (sequence, scope)) return null;

        var (text, error) = ReadClipboard(sequence, _currentSequence, _readClipboard);
        if (text is null) return error;
        var kind = text.Length is > 0 and <= 200_000 ? Classify(text) : Kind.None;
        if (kind == Kind.None) return "Copy Local, d-scan or probe results";

        // Take the comparison at capture time. Network responses can complete out of order.
        var (result, arrivals) = Observe(kind, text, scope, copiedAt, system);
        result = result with
        {
            Pilot = fix.Who!.Name,
            Ship = _computer.ForCharacter(null, current => current.Who?.CharacterId == scope.PilotId
                && current.SystemId == scope.SystemId ? _computer.FightNow().Ship?.Ship : null)
        };
        var pending = kind == Kind.DScan || arrivals.Count > 0;
        _computer.Scans.RecordResult(scope, pending ? result with { Findings = [.. result.Findings, "Checking intel…"] } : result);
        _analyzed = (sequence, scope);
        if (pending)
        {
            var redList = _computer.Config.RedList;
            var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            _ = Task.Run(async () =>
            {
                using (timeout)
                    await EnrichAsync(kind, text, scope, result, arrivals, redList, timeout.Token);
            });
        }
        return null;
    }

    internal static (string? Text, string? Error) ReadClipboard(uint sequence, Func<uint> currentSequence, Func<string> read)
    {
        if (sequence != currentSequence()) return (null, "Clipboard changed");
        try
        {
            var text = read();
            return sequence == currentSequence() ? (text, null) : (null, "Clipboard changed");
        }
        catch (ExternalException) { return (null, "Clipboard busy"); }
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
                var diff = _computer.Scans.Local(scope, names, at);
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
                var added = _computer.Scans.Scan(scope, entries, at);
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

    private async Task EnrichAsync(Kind kind, string text, ScanMemory.Scope scope, ScanMemory.ScanResult result,
        List<string> arrivals, IReadOnlyList<string> redList, CancellationToken stop)
    {
        var s = _services;
        try
        {
            if (kind == Kind.Local)
            {
                var intel = new PilotIntelService(s.GetRequiredService<SearchService>(), s.GetRequiredService<CharacterService>(),
                    s.GetRequiredService<CharacterDataService>(), s.GetRequiredService<ZkillClient>(), s.GetRequiredService<SdeService>(),
                    s.GetRequiredService<EsiClient>(), s.GetRequiredService<IHttpClientFactory>());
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
                var sde = await s.GetRequiredService<SdeService>().GetAsync(stop);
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
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"Clipboard intel failed: {ex.Message}");
            result = result with { Findings = [.. result.Findings, "Intel unavailable"] };
        }
        _computer.Scans.RecordResult(scope, result);
    }

    internal static IEnumerable<string> DScanShipLines(string text, SdeLite sde)
    {
        var hulls = DScanParser.Parse(text).Select(e => sde.TypeByName.TryGetValue(e.Type, out var id)
                && sde.Types.TryGetValue(id, out var type) && sde.Groups.GetValueOrDefault(type.GroupId)?.CategoryId == 6
            ? type.Name : null).OfType<string>().GroupBy(name => name).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).ToList();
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

    internal static bool IsPilotWindow(string title, string? pilot)
        => pilot is not null && title.Equals($"EVE - {pilot}", StringComparison.OrdinalIgnoreCase);

    private static string WindowTitle(IntPtr hwnd)
    {
        var title = new StringBuilder(128);
        GetWindowText(hwnd, title, title.Capacity);
        return title.ToString();
    }

    private static uint WindowProcessId(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out var pid) == 0) return 0;
        return pid;
    }

    private static bool IsEveProcess(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName.Equals("exefile", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
        {
            RemoveClipboardFormatListener(Handle);
            DestroyHandle();
            _stop.Cancel();
            _stop.Dispose();
        }
    }

    [GeneratedRegex(@"^[0-9]{1,3}(?:[.,][0-9]+)?\s*%$")]
    private static partial Regex ProbeStrength();

    [GeneratedRegex(@"^[a-zA-Z]{3}-[0-9]{3}$")]
    private static partial Regex SignatureId();

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} '\.\-]{1,35}[\p{L}\p{N}\.]$")]
    private static partial Regex PilotName();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
}
