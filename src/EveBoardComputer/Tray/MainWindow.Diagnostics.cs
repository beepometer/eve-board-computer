using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Logs;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private bool _demoDataFailed;
    private bool _demoDataReady;
    private Task<bool>? _dataProbe;
    private bool? _dataReady;
    private DateTime _nextLogProbe;
    private long? _logPilot;
    private Task<(EveLogService.GameLogState State, DateTime? LastWrite)>? _logProbe;
    private (EveLogService.GameLogState State, DateTime? LastWrite) _logState;
    private Task? _dataRetry;

    private Control Readiness()
    {
        var readiness = Column(card: true);
        var pilot = Followed(Characters());

        var dataStatus = Caption("Checking…").Also(l => l.Margin = new Padding(0, 12, 14, 0));
        var retry = Action("Retry", RetryDataAsync);
        var meter = new ProgressBar { Width = 245, Height = 7, Margin = new Padding(122, 0, 0, 8), MarqueeAnimationSpeed = 30 };
        readiness.Controls.Add(Row(Field("Static data"), dataStatus, retry));
        readiness.Controls.Add(meter);
        var problem = Caption("", color: Theme.Warn);
        readiness.Controls.Add(problem);
        var logStatus = Caption("Waiting for EVE").Also(l => l.Margin = new Padding(0, 12, 14, 0));
        if (pilot is not null) readiness.Controls.Add(Row(Field("Combat logs"), logStatus));

        _refreshPage += () =>
        {
            problem.Text = RefreshDataDownload(dataStatus, retry, meter) ?? "";
            problem.Visible = problem.Text.Length > 0;

            if (pilot is null) return;
            RefreshLogState(pilot);
            var (state, lastWrite) = _logState;
            logStatus.Text = state switch
            {
                EveLogService.GameLogState.Detected => $"Detected · {EveTime.Age(lastWrite!.Value, DateTime.UtcNow)}",
                EveLogService.GameLogState.Unreadable => "Unreadable",
                _ => "Waiting for EVE"
            };
            logStatus.ForeColor = state switch
            {
                EveLogService.GameLogState.Detected => Theme.Good,
                EveLogService.GameLogState.Unreadable => Theme.Warn,
                _ => Theme.Dim
            };
        };
        return readiness;
    }

    private string? RefreshDataDownload(Label status, Button retry, ProgressBar meter)
    {
        var demo = _computer.IsDemo;
        var demoDownload = demo && _demoFirstRun && !_demoDataFailed && !_demoDataReady;
        var progress = demo ? demoDownload ? "Downloading" : null : _setup.Progress;
        var percent = demo ? demoDownload ? 42 : (int?)null : _setup.DownloadPercent;
        var problem = demo ? _demoFirstRun && _demoDataFailed ? "Connection timed out" : null : _setup.DownloadProblem;
        var starting = !demo && !_computer.WhenActive.IsCompleted;
        var ready = demo ? !_demoFirstRun || _demoDataReady
            : progress is null && problem is null && !starting ? RefreshDataState() : null;
        status.Text = percent is { } done && progress is not null ? $"Downloading · {done}%"
            : progress ?? (problem is not null ? "Download failed" : starting ? "Starting…" : ready switch
            {
                true => "Ready",
                false => "Waiting for download",
                null => "Checking…"
            });
        status.ForeColor = progress is not null ? Theme.Cyan : problem is not null ? Theme.Bad : ready == true ? Theme.Good : Theme.Dim;
        var canRetry = progress is null && problem is not null;
        retry.Visible = canRetry;
        meter.Visible = progress is not null;
        if (progress is not null)
        {
            meter.Style = percent is null ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
            if (percent is { } value) meter.Value = value;
        }
        return canRetry ? problem : null;
    }

    private Control KillfeedDiagnostics()
    {
        var card = Column(card: true);
        card.Controls.Add(Section("Killfeed"));
        var r2z2 = Add("zKillboard R2Z2");
        var sse = Add("EVE-KILL SSE");
        var eveKill = Add("EVE-KILL poll");
        var fast = Add("killmail.stream");
        var history = Add("Backfill");
        _refreshPage += () =>
        {
            var now = _computer.UtcNow;
            var feed = _computer.IsDemo
                ? new KillfeedFeature.FeedHealth(new("Retrying", now.AddMinutes(-2)), new("Live", now.AddSeconds(-8)), "Ready")
                : _computer.Feature<KillfeedFeature>()?.Diagnostics();
            Update(r2z2, feed?.R2z2);
            Update(sse, feed?.EveKillSse);
            Update(eveKill, feed?.EveKill);
            Update(fast, feed?.KillmailStream);
            Update(history, new(feed?.Backfill ?? "Waiting", null));

            void Update(Label label, KillfeedFeature.SourceHealth? health)
            {
                label.Text = health?.Through is { } through
                    ? $"{health.State} · {EveTime.Age(through, now)}"
                    : health?.State ?? "Waiting";
                if (health?.Arrivals is { } arrivals && health.State != "Off")
                {
                    label.Text += $" · {arrivals.First:N0} first";
                    if (arrivals.MedianLeadSeconds is { } lead) label.Text += $" · {lead:0.#}s median lead";
                }
                label.ForeColor = health?.State switch
                {
                    "Live" or "Ready" => Theme.Good,
                    "Retrying" or "Pending" => Theme.Warn,
                    _ => Theme.Dim
                };
            }
        };
        return card;

        Label Add(string name)
        {
            var status = Caption("");
            status.Margin = new Padding(0, 12, 0, 0);
            card.Controls.Add(Row(Field(name, 148), status));
            return status;
        }
    }

    private bool? RefreshDataState()
    {
        if (_dataProbe is { IsCompleted: true } completed)
        {
            _dataReady = completed.IsCompletedSuccessfully && completed.Result;
            _dataProbe = null;
        }
        _dataProbe ??= Task.Run(() => _setup.SdeInstalled && _setup.StaticsInstalled, _lifetime.Token);
        return _dataReady;
    }

    private void RefreshLogState(StoredCharacter pilot)
    {
        if (_computer.IsDemo)
        {
            _logState = (EveLogService.GameLogState.Detected, DateTime.UtcNow.AddSeconds(-14));
            return;
        }

        if (_logPilot != pilot.CharacterId)
        {
            _logPilot = pilot.CharacterId;
            _logProbe = null;
            _logState = default;
            _nextLogProbe = DateTime.MinValue;
        }
        if (_logProbe is { IsCompleted: true } completed)
        {
            _logState = completed.IsCompletedSuccessfully ? completed.Result : (EveLogService.GameLogState.Unreadable, null);
            _logProbe = null;
        }
        if (_logProbe is not null || DateTime.UtcNow < _nextLogProbe) return;
        _nextLogProbe = DateTime.UtcNow.AddSeconds(12);
        _logProbe = Task.Run(() => _logs.GameLogReadiness(pilot.CharacterId, pilot.Name));
    }

    private Task RetryDataAsync()
    {
        if (_computer.IsDemo) return Task.CompletedTask;
        return _dataRetry is { IsCompleted: false } ? _dataRetry : (_dataRetry = RetryAsync());

        async Task RetryAsync()
        {
            if (!_computer.Summary.Active)
            {
                Feedback("Open the active instance", Theme.Warn);
                return;
            }
            try { await Task.Run(() => _setup.EnsureRequiredAsync(_lifetime.Token), _lifetime.Token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or TimeoutException or OperationCanceledException)
            {
                // DataSetup retains the failure for the inline Retry state and diagnostics.
            }
            if (!IsDisposed) _refreshPage?.Invoke();
        }
    }
}
