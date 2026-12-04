using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using EveBoardComputer.Computer;
using EveBoardComputer.Tools;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed record ScanCard(string Kind, ScanMemory.ScanResult? Capture, string? Stamp, bool CanAsk)
{
    internal static ScanCard[] Build(IEnumerable<ScanMemory.ScanResult> results, bool assistant) =>
        new[] { "Local", "D-scan", "Probe" }.Select(kind =>
        {
            var scan = results.FirstOrDefault(s => s.Kind == kind);
            var stamp = scan is null ? null : string.Join(" · ", new[] { EveTime.Stamp(scan.At), scan.Summary }.OfType<string>());
            return new ScanCard(kind, scan, stamp, assistant && scan?.Previous is not null);
        }).ToArray();
}

internal sealed class ScansPage
{
    private readonly BoardData _data;
    private readonly Window _window;
    private readonly Action<Func<Task>> _run;
    private readonly Action<string?> _feedback;
    private readonly CancellationToken _stop;
    private readonly TextBlock _context = Caption("");
    private readonly StackPanel _cards = Column();
    private readonly Button _analyze;
    private readonly Dictionary<string, bool> _shared = [];
    private (ScanMemory.Scope? Scope, Guid? Grant, long Revision, bool Assistant)? _previous;
    private CancellationTokenSource? _capture;
    internal StackPanel View { get; }

    internal ScansPage(BoardData data, Window window, Action<Func<Task>> run, Action<string?> feedback, CancellationToken stop)
    {
        _data = data;
        _window = window;
        _run = run;
        _feedback = feedback;
        _stop = stop;
        _analyze = BoardControls.Action("Analyze clipboard", AnalyzeClipboard, primary: true);
        var actions = Row(_analyze);
        actions.Margin = new Thickness(0, 8, 0, 6);
        if (data.ClipboardWatch is { } watch)
            actions.Children.Add(SettingsControls.Check("Watch EVE clipboard", watch.Enabled, value =>
            {
                try { watch.Enabled = value; return true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EngineInactiveException)
                { feedback("Settings could not be saved"); return false; }
            }));
        View = Page(FlightControls.UtcHeading("Scans"), _context, actions, _cards);
        if (data.Sample == "scans-share") _shared["D-scan"] = true;
    }

    internal void AnalyzeClipboard() => _run(async () =>
    {
        if (_capture is not null || _stop.IsCancellationRequested || _window.Clipboard is not { } clipboard) return;
        using var capture = CancellationTokenSource.CreateLinkedTokenSource(_stop);
        _capture = capture;
        _analyze.IsEnabled = false;
        _feedback(null);
        try
        {
            var error = _data.ClipboardWatch is { } watch ? await watch.AnalyzeAsync(Refresh, capture.Token)
                : await new ScanAnalyzer(_data).AnalyzeAsync(clipboard.TryGetTextAsync, Refresh, capture.Token);
            if (!capture.IsCancellationRequested) _feedback(error);
        }
        catch (OperationCanceledException) when (capture.IsCancellationRequested) { }
        finally
        {
            _capture = null;
            if (!_stop.IsCancellationRequested)
            {
                _analyze.IsEnabled = true;
                Refresh();
            }
        }
    });

    internal void Refresh()
    {
        var fix = _data.Computer.FollowedPilot;
        var scope = ScanMemory.Scope.For(fix);
        _context.Text = _data.Demo ? "Demo Pilot · Amamake" : fix.Who is null ? "No pilot"
            : $"{fix.Who.Name} · {fix.SystemName ?? "Unknown system"}";
        var key = (Scope: scope, Grant: fix.Who?.GrantId, Revision: _data.Computer.Scans.Revision(scope), Assistant: _data.AssistantConnected);
        if (_previous == key) return;
        if (_previous is { } previous && (previous.Scope != key.Scope || previous.Grant != key.Grant))
        {
            _capture?.Cancel();
            _shared.Clear();
            _feedback(null);
        }
        _previous = key;
        var results = _data.Demo ? BoardSample.Scans(_data.Now) : _data.Computer.Scans.Results(scope);
        _cards.Children.Clear();
        foreach (var item in ScanCard.Build(results, key.Assistant))
        {
            var title = Section(item.Kind);
            var card = Card(title);
            card.Name = $"scan-{item.Kind}";
            _cards.Children.Add(card);
            var body = (StackPanel)card.Child!;
            if (item.Capture is not { } scan)
            {
                body.Children.Add(Caption("No capture"));
                continue;
            }

            if (scan.Warning) title.Foreground = Warn;
            var stamp = Caption(item.Stamp!);
            stamp.Margin = new Thickness(3, 0, 0, 3);
            body.Children.Add(stamp);
            foreach (var finding in scan.Findings)
            {
                var line = Caption(finding, Ink);
                line.Margin = new Thickness(3, 2, 0, 2);
                body.Children.Add(line);
            }
            if (scan.HullCounts.Count > 0)
            {
                var hulls = Caption(string.Join(" · ", scan.HullCounts), Ink);
                hulls.Margin = new Thickness(3, 2, 0, 3);
                body.Children.Add(hulls);
            }
            var report = scan.Share();
            var share = new ShareActions(_window, _run, _feedback, _stop, report, _shared.GetValueOrDefault(item.Kind),
                ask: item.CanAsk ? () => QuestionActions.Create(_window, _run, () => Question(scan),
                    "Copy question about these scans", _feedback, _stop) : null,
                expansionChanged: open => _shared[item.Kind] = open);
            body.Children.Add(share.View);
        }
    }

    internal static string Question(ScanMemory.ScanResult scan) => AssistantQuestions.Scan(scan).Text(scan.Share());
}
