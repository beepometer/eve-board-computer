using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Esi;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

/// <summary>
/// Analyze clipboard text on request, or automatically when the foreground EVE client owns the copy.
/// </summary>
internal sealed partial class ClipboardIntel : NativeWindow, IDisposable
{
    public enum Kind { None, Local, DScan, Probe, Fit }

    private const int WmClipboardUpdate = 0x031D;
    private readonly IServiceProvider _services;
    private readonly BoardComputer _computer;
    private string? _last;
    private DateTime _lastAt;

    public ClipboardIntel(IServiceProvider services)
    {
        _services = services;
        _computer = services.GetRequiredService<BoardComputer>();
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
        if (!_computer.Config.ClipboardIntel) return;
        var sequence = GetClipboardSequenceNumber();
        var foreground = WindowProcessId(GetForegroundWindow());
        var owner = WindowProcessId(GetClipboardOwner());
        if (sequence == 0 || !CanReadAutomatically(foreground, owner, IsEveProcess)) return;

        string? text;
        try { text = ReadClipboard(); }
        catch (ExternalException) { return; }
        // Another application may replace the text between checking the owner and reading it.
        if (text is null || sequence != GetClipboardSequenceNumber()) return;
        // The same copy twice in a row (re-copying Local) within a minute: once is enough
        if (text == _last && DateTime.UtcNow - _lastAt < TimeSpan.FromMinutes(1)) return;
        _last = text;
        _lastAt = DateTime.UtcNow;

        var kind = Classify(text);
        if (kind is Kind.None or Kind.Fit) return;
        _ = Task.Run(async () =>
        {
            try { await AnalyzeAsync(kind, text); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine($"Clipboard intel failed: {ex.Message}");
            }
        });
    }

    internal async Task<string> AnalyzeClipboardAsync()
    {
        string? text;
        try { text = ReadClipboard(); }
        catch (ExternalException) { return "Clipboard busy. Try again."; }
        var kind = text is null ? Kind.None : Classify(text);
        if (text is null || kind is Kind.None or Kind.Fit)
            return "Copy Local, d-scan or probe results.";
        try
        {
            await Task.Run(() => AnalyzeAsync(kind, text));
            return "Results in Recent alerts.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine($"Clipboard intel failed: {ex.Message}");
            return "Analysis failed. Try again.";
        }
    }

    private static string? ReadClipboard()
        => Clipboard.GetText() is { Length: > 0 and <= 200_000 } text ? text : null;

    private async Task AnalyzeAsync(Kind kind, string text)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var s = _services;
        var fix = _computer.FollowedPilot;
        var copiedAt = DateTime.UtcNow;
        switch (kind)
        {
            case Kind.Local:
            {
                // A repeat paste in the same system: only who arrived matters
                var names = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(n => n.Trim()).ToList();
                var diff = _computer.Scans.Local(names, fix.SystemId, copiedAt);
                if (diff is { Arrived.Count: 0 })
                {
                    RecordLocal(false, []);
                    _computer.Announce(0, "intel", $"Local: no new pilots{(diff.Left.Count > 0 ? $", {diff.Left.Count} left" : "")} ({names.Count} now).");
                    break;
                }
                if (diff is not null)
                    text = string.Join("\n", diff.Arrived);
                var intel = new PilotIntelService(s.GetRequiredService<SearchService>(), s.GetRequiredService<CharacterService>(),
                    s.GetRequiredService<CharacterDataService>(), s.GetRequiredService<ZkillClient>(), s.GetRequiredService<SdeService>(),
                    s.GetRequiredService<EsiClient>(), s.GetRequiredService<IHttpClientFactory>());
                var a = await intel.AssessAsync(text, null, _computer.Config.RedList, cts.Token);
                var count = a.Pilots;
                var detail = a.Detail.ToList();
                var dangerous = detail.Where(p => p.Dangerous).Select(p => p.Name).ToList();
                var red = detail.Count(p => p.RedListed);
                // "Kador Zealot (dangerous, Hecate)": the name, the rating and what they fly
                static string Who(PilotIntel p) => $"{p.Name} ({p.Threat}{(p.RecentShips?.FirstOrDefault() is { } ship ? $", {ship}" : "")})";
                var worst = detail.Where(p => p.Dangerous).Take(2).Select(Who).ToList();
                var summary = diff is not null
                    ? $"Local: plus {diff.Arrived.Count}{(diff.Left.Count > 0 ? $", minus {diff.Left.Count}" : "")}. " +
                      (worst.Count > 0 ? $"Dangerous: {string.Join("; ", worst)}." : $"New: {string.Join(", ", diff.Arrived.Take(3))}{(diff.Arrived.Count > 3 ? " and more" : "")}, nobody dangerous.")
                    : dangerous.Count == 0
                        ? $"Local: {count} pilots, nobody dangerous."
                        : $"Local: {count} pilots, {dangerous.Count} dangerous: {string.Join("; ", worst)}{(dangerous.Count > 2 ? " and more" : "")}.";
                if (red > 0) summary += $" {red} on your red list.";
                RecordLocal(dangerous.Count > 0 || red > 0, worst.Count > 0 ? worst : diff?.Arrived.Take(3).ToList() ?? []);
                _computer.Announce(dangerous.Count > 0 || red > 0 ? 2 : 1, "intel", summary);
                break;

                void RecordLocal(bool warning, IReadOnlyList<string> findings)
                    => _computer.Scans.RecordResult(fix.Who?.CharacterId,
                        new("Local", copiedAt, fix.SystemName, names.Count, diff?.Arrived.Count, diff?.Left.Count, warning, findings));
            }
            case Kind.DScan:
            {
                var report = DScanAnalyzer.Analyze(text, await s.GetRequiredService<SdeService>().GetAsync(cts.Token));
                var read = report.Read;
                var urgent = report.Urgent;
                // Compared with the last scan: probes, ships closing in warp, new contacts
                var change = _computer.Scans.Scan(text, copiedAt);
                var findings = new List<string>();
                if (change.CombatProbes) findings.Add("Combat scanner probes");
                findings.AddRange(report.Threats.Select(t => t.Threat));
                findings.AddRange(change.Closing.Take(2).Select(c => $"{c.Type} closing · {c.ToAu:0.#} AU"));
                if (change.NewTypes.Count > 0) findings.Add($"New · {string.Join(", ", change.NewTypes.Take(4))}");
                _computer.Scans.RecordResult(fix.Who?.CharacterId,
                    new("D-scan", copiedAt, fix.SystemName, report.Ships, null, null,
                        urgent || change.CombatProbes || change.Closing.Count > 0, findings.Distinct(StringComparer.OrdinalIgnoreCase).ToList()));
                if (change.CombatProbes)
                    _computer.Announce(2, "intel", "Combat probes on d-scan.");
                foreach (var c in change.Closing.Take(2))
                    _computer.Announce(2, "intel", $"{c.Type} ({c.Name}) closing: {c.FromAu} AU to {c.ToAu} AU in {change.Since.TotalSeconds:0} s{(c.AuPerSecond >= 0.5 ? ", in warp" : "")}.",
                        $"{c.Type} closing{(c.AuPerSecond >= 0.5 ? ", in warp" : "")}. {c.ToAu} AU.");
                var added = change.NewTypes.Count > 0 ? $" New: {string.Join(", ", change.NewTypes.Take(4))}." : "";
                _computer.Announce(urgent ? 2 : 1, "intel", $"D-scan. {read}{added}");
                break;
            }
            case Kind.Probe:
            {
                var sigs = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Split('\t')).Where(c => c.Length >= 3).ToList();
                var groups = sigs.GroupBy(c => string.IsNullOrWhiteSpace(c[2]) ? "unscanned" : c[2].Replace(" Site", "").Trim().ToLowerInvariant())
                    .Select(g => $"{g.Count()} {g.Key}").ToList();
                _computer.Announce(1, "intel", $"Probe scan: {sigs.Count} signatures, {string.Join(", ", groups)}.");
                break;
            }
        }
    }

    /// <summary>What a copied text is (pure; tested).</summary>
    internal static Kind Classify(string text)
    {
        var lines = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return Kind.None;
        if (FitHeader().IsMatch(lines[0])) return Kind.Fit;
        var tabbed = lines.Count(l => l.Contains('\t'));
        if (tabbed >= Math.Max(1, lines.Length * 0.7))
        {
            if (lines.Any(l => l.Contains("Cosmic Signature", StringComparison.OrdinalIgnoreCase) || l.Contains("Cosmic Anomaly", StringComparison.OrdinalIgnoreCase)))
                return Kind.Probe;
            if (lines.Count(l => DistanceCell().IsMatch(l.Split('\t')[^1].Trim())) >= Math.Max(1, lines.Length * 0.6))
                return Kind.DScan;
            return Kind.None;
        }
        // Local: one character name per line (3-37 chars: letters, digits, spaces, ' . -)
        if (lines.Length >= 2 && lines.Length <= 1000 && tabbed == 0 && lines.All(l => PilotName().IsMatch(l)))
            return Kind.Local;
        return Kind.None;
    }

    internal static bool CanReadAutomatically(uint foreground, uint owner, Func<uint, bool> isEve)
        => owner != 0 && foreground == owner && isEve(owner);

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
        }
    }

    [GeneratedRegex(@"^\[[^,\]]+,[^\]]*\]$")]
    private static partial Regex FitHeader();

    [GeneratedRegex(@"^(-|[\d.,\s ]+\s*(m|km|AU))$", RegexOptions.IgnoreCase)]
    private static partial Regex DistanceCell();

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} '\.\-]{1,35}[\p{L}\p{N}\.]$")]
    private static partial Regex PilotName();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
}
