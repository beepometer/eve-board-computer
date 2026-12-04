using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Logs;
using EveBoardComputer.Modules;
using EveBoardComputer.Setup;
using EveBoardComputer.WebUi;
using static EveBoardComputer.Desktop.BoardControls;
using static EveBoardComputer.Desktop.SettingsControls;

namespace EveBoardComputer.Desktop;

internal sealed record StaticDataProjection(string Status, string? Problem, string? Progress, int? Percent, bool? Ready)
{
    internal bool Retry => Progress is null && Problem is not null;
    internal static StaticDataProjection Build(string? progress, int? percent, string? problem, bool starting, bool? ready)
        => new(percent is { } done && progress is not null ? $"Downloading · {done}%"
            : progress ?? (problem is not null ? "Download failed" : starting ? "Starting…" : ready switch
            {
                true => "Ready",
                false => "Waiting for download",
                null => "Checking…"
            }), problem, progress, percent, ready);
}

internal sealed record DiagnosticStatus(string Text, string? State = null)
{
    internal static DiagnosticStatus Feed(KillfeedFeature.SourceHealth? health, DateTime now)
    {
        var status = health?.Through is { } through ? $"{health.State} · {EveTime.Age(through, now)}" : health?.State ?? "Waiting";
        if (health?.Arrivals is { } arrivals && health.State != "Off")
        {
            status += $" · {arrivals.First:N0} first";
            if (arrivals.MedianLeadSeconds is { } lead) status += $" · {lead:0.#}s median lead";
        }
        return new(status, health?.State);
    }

    internal static DiagnosticStatus Logs(EveLogService.GameLogState state, DateTime? lastWrite, DateTime now) => state switch
    {
        EveLogService.GameLogState.Detected when lastWrite is { } value => new($"Detected · {EveTime.Age(value, now)}", "Live"),
        EveLogService.GameLogState.Unreadable => new("Unreadable", "Pending"),
        _ => new("Waiting for EVE")
    };
}

internal sealed record ModuleSetting(string Name, string Hash, bool Approved)
{
    internal static ModuleSetting From(ModuleLoader.Found found, ComputerConfig config) => new(found.Name, found.Sha256,
        config.ApprovedModules.TryGetValue(found.Name, out var hash) && hash.Equals(found.Sha256, StringComparison.OrdinalIgnoreCase));

    internal void Apply(ComputerConfig config)
    {
        if (Approved) config.ApprovedModules.Remove(Name);
        else config.ApprovedModules[Name] = Hash;
    }
}

internal sealed class DiagnosticsPage
{
    private readonly SettingsContext _context;
    private readonly DataSetup _setup;
    private readonly EveLogService _logs;
    private readonly WebUiServer _web;
    private readonly TextBlock _data = Caption("Checking…"), _build = Caption(""), _problem = Caption("", Warn);
    private readonly TextBlock _log = Caption("Waiting for EVE"), _lead = Caption("");
    private readonly TextBlock _phoneProblem = Caption("", Warn);
    private readonly ProgressBar _meter = new() { Width = 245, Height = 3, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
    private readonly Button _retry, _update;
    private readonly Control _logRow;
    private readonly TextBlock[] _feed;
    private readonly StackPanel _addresses = Column();
    private readonly ContentControl _modules = new();
    private readonly bool _firstRun;
    private Task<bool>? _dataProbe;
    private bool? _dataReady;
    private DateTime _nextDataProbe, _nextLogProbe;
    private Task<(EveLogService.GameLogState State, DateTime? LastWrite)>? _logProbe;
    private (EveLogService.GameLogState State, DateTime? LastWrite) _logState;
    private (long? Id, Guid? Grant) _logPilot;
    private readonly Task<List<ModuleLoader.Found>>? _moduleProbe;
    private ModuleSetting[] _shownModules = [];
    private (string Url, string Kind)[] _shownAddresses = [];
    private bool _downloading;

    internal Control View { get; }

    internal DiagnosticsPage(SettingsContext context, Action<string>? openTarget = null)
    {
        _context = context;
        var open = openTarget ?? context.Open;
        _setup = context.Data.Get<DataSetup>();
        _logs = context.Data.Get<EveLogService>();
        _web = context.Data.Get<WebUiServer>();
        _firstRun = context.Data.Demo && BoardSample.SettingsSignedOut(context.Data.Sample);
        if (!context.Data.Demo) _moduleProbe = Task.Run(ModuleLoader.Scan, context.Stop);
        _retry = Button("Retry", () => Download(required: true));
        _update = Button("Update", () => Download(required: false));
        _meter.Margin = new Thickness(122, 2, 0, 10);
        _meter.Foreground = Ink;
        _meter.Background = Surface;
        _logRow = Line(42, Field("Combat logs"), _log);
        _build.Margin = new Thickness(0, 1, 0, 1);
        _problem.Margin = new Thickness(3, 3, 0, 6);
        var readiness = Card(Line(42, Field("Static data"), _data, _retry), _meter, _problem, _logRow, _build,
            Line(46, _update, Button("Data folder", () => open(context.Computer.DataFolder))));
        var feedNames = new[] { "zKillboard R2Z2", "EVE-KILL SSE", "EVE-KILL poll", "killmail.stream", "Backfill" };
        _feed = feedNames.Select(_ => Caption("")).ToArray();
        var killfeed = Card([Section("Killfeed"), .. feedNames.Select((name, i) => Line(42, Field(name, 148), _feed[i]))]);
        var journal = Button("Alerts", () =>
        {
            if (context.Computer.Journal.Path is { } path) open(path);
        });
        AutomationProperties.SetName(journal, "Alerts journal");
        var logs = Card(Section("Logs"), Line(45, Button("EVE logs", () => open(_logs.Root)),
            journal, Button("App log", () => open(Path.Combine(context.Data.Get<DataPathOptions>().Root, "app.log")))));
        var lead = Card(Section("Gate warning lead time"), Line(39, Field("Before logged jump", 132), _lead),
            Line(33, Check("Record locally", context.Data.Demo || context.Computer.Config.WarningLeadTime, value => context.Save(c => c.WarningLeadTime = value))));
        var port = Number("Phone port", context.Computer.Config.WebUiPort, 1024, 65535, width: 85);
        var connection = Card(Section("Phone connection"), _phoneProblem, Line(45, Field("Port"), port, Button("Save", () =>
        {
            if (port.Value is { } value && context.Save(c => c.WebUiPort = (int)value)) context.Feedback("Port saved");
        })), _addresses);
        var version = typeof(DiagnosticsPage).Assembly.GetName().Version?.ToString(3);
        var system = Column();
        if (SystemAutostart.Desktop is { } start)
            system.Children.Add(Line(32, Check(start.Label, !context.Data.Demo && ReadAutostart(start), value => SetAutostart(start, value))));
        system.Children.Add(Line(44, Field($"Version {version}"), Button("Report a problem", () =>
            open(SettingsContext.Repository + "/issues"))));
        View = Column(readiness, killfeed, logs, lead, connection, _modules, Card(system));
    }

    private bool ReadAutostart(IAutostart start)
    {
        try { return start.Enabled; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _context.Feedback("Could not read startup settings");
            return false;
        }
    }

    private bool SetAutostart(IAutostart start, bool enabled)
    {
        if (_context.Data.Demo) return true;
        try
        {
            start.Enabled = enabled;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _context.Feedback(ex is UnauthorizedAccessException && start is MacLoginItem ? "Allow EVE Board Computer in Login Items"
                : "Could not save startup settings");
            return false;
        }
    }

    internal void Refresh()
    {
        var computer = _context.Computer;
        var demo = _context.Data.Demo;
        var now = _context.Data.Now;
        var downloads = Status(now);
        _data.Text = downloads.Status;
        _data.Foreground = downloads.Progress is not null ? Cyan : downloads.Problem is not null ? Bad : downloads.Ready == true ? Good : Dim;
        _retry.IsVisible = downloads.Retry;
        _update.IsEnabled = !_downloading;
        _meter.IsVisible = downloads.Progress is not null;
        _meter.IsIndeterminate = downloads.Percent is null;
        if (downloads.Percent is { } percent) _meter.Value = percent;
        _problem.IsVisible = downloads.Retry;
        _problem.Text = downloads.Problem;
        var build = demo ? downloads.Ready == true ? 3141592 : (int?)null : _setup.SdeBuild;
        _build.IsVisible = build is not null;
        _build.Text = $"Build {build}";

        var pilot = _firstRun ? null : _context.Data.Pilot;
        var missing = _context.Data.Sample == "settings-diagnostics-no-logs" || !demo && !_logs.Exists;
        _logRow.IsVisible = pilot is not null || missing;
        if (missing)
        {
            Bind(_log, new("Logs folder not found · Set EveLogs__Path", "Pending"));
            ToolTip.SetTip(_log, _logs.Root);
        }
        else if (pilot is not null)
        {
            var status = demo ? DiagnosticStatus.Logs(EveLogService.GameLogState.Detected, now.AddSeconds(-14), now) : GameLog(pilot, now);
            Bind(_log, status);
        }

        var feed = demo ? BoardSample.SettingsFeed(now) : computer.Feature<KillfeedFeature>()?.Diagnostics();
        KillfeedFeature.SourceHealth?[] sources = [feed?.R2z2, feed?.EveKillSse, feed?.EveKill, feed?.KillmailStream, new(feed?.Backfill ?? "Waiting", null)];
        for (var i = 0; i < _feed.Length; i++) Bind(_feed[i], DiagnosticStatus.Feed(sources[i], now));

        var summary = demo ? new WarningLeadTime.Summary(9, 12) : computer.Feature<RouteFeature>()?.LeadTimeSummary();
        _lead.Text = summary switch
        {
            { Available: true, Matched: > 0 } => $"{summary.Before / (double)summary.Matched:P0} · {summary.Before}/{summary.Matched} matched",
            { Available: true } => "No matched arrivals",
            _ => "Unavailable"
        };

        _phoneProblem.IsVisible = _web.Problem is not null;
        _phoneProblem.Text = _web.Problem;
        var addresses = _web.CurrentListener?.PhoneAddresses.ToArray() ?? [];
        if (!_shownAddresses.SequenceEqual(addresses))
        {
            _shownAddresses = addresses;
            _addresses.Children.Clear();
            foreach (var (url, kind) in addresses) _addresses.Children.Add(Line(30, Field(kind), Caption(url)));
        }

        RefreshModules();
    }

    private void RefreshModules()
    {
        var demo = _context.Data.Sample == "settings-modules";
        var config = demo ? new ComputerConfig { ApprovedModules = { ["Sample"] = "sample" } } : _context.Computer.Config;
        IReadOnlyList<ModuleLoader.Found> modules = demo ? BoardSample.SettingsModules()
            : _moduleProbe is { IsCompletedSuccessfully: true } ? _moduleProbe.Result : [];
        var rows = modules.Select(m => ModuleSetting.From(m, config)).ToArray();
        if (_shownModules.SequenceEqual(rows)) return;
        _shownModules = rows;
        var content = Column(Section("Modules"), Line(35, Check("Enable on restart", config.OptionalModules, value => _context.Save(c => c.OptionalModules = value))));
        foreach (var row in rows)
            content.Children.Add(Line(44, Caption(row.Name, Ink), Button(row.Approved ? "Revoke" : "Approve", () =>
            {
                if (!_context.Save(row.Apply)) return;
                RefreshModules();
                _context.Feedback("Restart to apply");
            })));
        _modules.Content = rows.Length > 0 ? Card(content) : null;
    }

    private StaticDataProjection Status(DateTime now)
    {
        if (_context.Data.Demo)
        {
            var sample = _context.Data.Sample;
            return sample switch
            {
                "settings-diagnostics-downloading" => StaticDataProjection.Build("Downloading", 42, null, false, false),
                "settings-diagnostics-retry" => StaticDataProjection.Build(null, null, "Connection timed out", false, false),
                _ => StaticDataProjection.Build(null, null, null, false, true)
            };
        }

        var progress = _setup.Progress;
        var problem = _setup.DownloadProblem;
        var starting = !_context.Computer.WhenActive.IsCompleted;
        if (!starting && progress is null && problem is null)
        {
            if (_dataProbe is { IsCompleted: true } finished)
            {
                _dataReady = finished.IsCompletedSuccessfully && finished.Result;
                _dataProbe = null;
            }
            if (_dataProbe is null && now >= _nextDataProbe)
            {
                _nextDataProbe = now.AddSeconds(5);
                _dataProbe = Task.Run(() => _setup.SdeInstalled && _setup.StaticsInstalled, _context.Stop);
            }
        }
        return StaticDataProjection.Build(progress, _setup.DownloadPercent, problem, starting,
            progress is null && problem is null && !starting ? _dataReady : null);
    }

    private DiagnosticStatus GameLog(StoredCharacter pilot, DateTime now)
    {
        if (_logPilot != (pilot.CharacterId, pilot.GrantId))
        {
            _logPilot = (pilot.CharacterId, pilot.GrantId);
            _nextLogProbe = DateTime.MinValue;
            _logProbe = null;
            _logState = default;
        }
        if (_logProbe is { IsCompleted: true } finished)
        {
            _logState = finished.IsCompletedSuccessfully ? finished.Result : (EveLogService.GameLogState.Unreadable, null);
            _logProbe = null;
        }
        if (_logProbe is null && now >= _nextLogProbe)
        {
            _nextLogProbe = now.AddSeconds(12);
            _logProbe = Task.Run(() => _logs.GameLogReadiness(pilot.CharacterId, pilot.Name), _context.Stop);
        }
        return DiagnosticStatus.Logs(_logState.State, _logState.LastWrite, now);
    }

    private void Download(bool required) => _context.Run(async () =>
    {
        if (_context.Data.Demo || _downloading) return;
        if (required && !_context.Computer.Summary.Active)
        {
            _context.Feedback("Open the active instance");
            return;
        }
        _downloading = true;
        Refresh();
        try
        {
            var dialog = new StaticDataDialog();
            await dialog.RunAsync(_context.Owner, required ? _setup.EnsureRequiredAsync : _setup.UpdateAllAsync,
                () => (_setup.Progress, _setup.DownloadPercent), _context.Stop);
        }
        finally
        {
            _downloading = false;
            if (!_context.Stop.IsCancellationRequested)
            {
                _nextDataProbe = DateTime.MinValue;
                _dataProbe = null;
                Refresh();
            }
        }
    });

    private static void Bind(TextBlock target, DiagnosticStatus status)
    {
        target.Text = status.Text;
        target.Foreground = status.State switch { "Live" or "Ready" => Good, "Retrying" or "Pending" => Warn, _ => Dim };
    }
}
