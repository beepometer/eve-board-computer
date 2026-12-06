using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed partial class RoutePage : IDisposable
{
    private static readonly JsonSerializerOptions ProjectionJson = new() { IncludeFields = true };
    private readonly BoardData _data;
    private readonly RouteDraft _draft;
    private readonly RouteActions _actions;
    private readonly Action<Func<Task>> _run;
    private readonly Action<string?> _feedback;
    private readonly CancellationToken _page;
    private readonly BoardSample.RouteExample? _sample;
    private readonly TextBox _origin, _destination;
    private readonly Button _check, _connect;
    private readonly CheckBox _auto, _brake;
    private readonly NumericUpDown _maxDetour;
    private readonly StackPanel _detourLimit;
    private readonly Border _launch;
    private readonly StackPanel _watch = Column(), _notices = Column(), _rules = Column(), _alts = Column(), _result = Column();
    private readonly Dictionary<StackPanel, string> _drawn = new();
    private RouteService.Preview? _drawnPreview;
    private CancellationTokenSource? _pilotScope;
    private StoredCharacter? _pilot;
    private bool _busy, _updating, _demoAutoChanged;
    private Galaxy.RoutePreference _samplePreference;

    internal StackPanel View { get; }

    internal RoutePage(BoardData data, RouteDraft draft, Action showMission, Action<Func<Task>> run,
        Action<string?> feedback, CancellationToken stop, BoardSample.RouteExample? sample, Action backToHaul)
    {
        (_data, _draft, _run, _feedback, _page, _sample) = (data, draft, run, feedback, stop, sample);
        _actions = new(data, () => TopLevel.GetTopLevel(View));
        _samplePreference = sample?.Preference ?? Galaxy.RoutePreference.Safer;

        _auto = Toggle("Auto reroute", true, value =>
        {
            if (!_updating) _demoAutoChanged = true;
            Change(c => c.AutoReroute = value);
        });
        _maxDetour = SettingsControls.Number("Max detour extra jumps", _data.Computer.Config.MaxDetourExtraJumps, 0, int.MaxValue, width: 58);
        _maxDetour.FormatString = "+0";
        _maxDetour.ValueChanged += (_, _) =>
        {
            if (_maxDetour.Value is { } value) Change(c => c.MaxDetourExtraJumps = (int)value);
        };
        _detourLimit = Row(Label("Max detour"), _maxDetour, Label("jumps"));
        _detourLimit.Height = 32;
        _detourLimit.Spacing = 5;
        _brake = Toggle("Camp brake", true, value => Change(c => c.CampBrake = value));
        StyleToggle(_auto);
        StyleToggle(_brake);
        var mission = Command("Mission", showMission);
        mission.Width = 81;
        var header = draft.Options.Haul is null ? RouteHeading("Route", mission, _auto, _detourLimit, _brake)
            : HaulHeading(mission, backToHaul);

        _origin = RouteInput("Origin", 340, Back);
        _destination = RouteInput("Destination", 340, Back);
        _check = Async("Check", Check, true);
        _check.Width = 96;
        _connect = Async(BoardSignIn.ConnectLabel, Connect);
        _connect.Margin = new Thickness(0, 4, 0, 4);
        _launch = draft.Options.Haul is null
            ? Card(InputRow(Field("Origin", 114), _origin), InputRow(Field("Destination", 114), _destination, _check), _connect)
            : Card(InputRow(_haulPilot, _check, _connect));
        _launch.Padding = new Thickness(16, 12);
        if (draft.Options.Haul is not null)
            View = Page(header, _watch, _notices, _launch, _haul, _rules, _alts, _result);
        else View = Page(header, _watch, _notices, _launch, _rules, _alts, _result);

        foreach (var input in new[] { _origin, _destination })
        {
            input.TextChanged += (_, _) => Edited();
            input.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter || !_check.IsEnabled) return;
                e.Handled = true;
                _run(Check);
            };
        }

        Refresh();
        if (data.Sample == "route-reroute-stop-retry") Say("Stop not saved. Retry.");
        if (_draft.TakeCheckOnOpen() && CanCheck())
            _run(Check);
    }

    private bool SampleHaul => _data.Demo && _draft.Options.Haul is not null;

    private Galaxy.RoutePreference Preference => _sample is not null || SampleHaul ? _samplePreference
        : _pilot is null ? _draft.PublicPreference : RouteService.Preference(_data.Computer.Config, _pilot.CharacterId);

    private PilotFix Fix => _pilot is not null && _data.Computer.FollowedPilot is { } fix && fix.Who?.CharacterId == _pilot.CharacterId
        ? fix : PilotFix.Unknown;

    private bool IsCurrent(long? pilotId, CancellationToken stop)
        => !stop.IsCancellationRequested && _data.Pilot?.CharacterId == pilotId;

    internal void Refresh()
    {
        if (_page.IsCancellationRequested) return;
        var pilot = _data.Pilot;
        _draft.Bind(pilot?.CharacterId, _data.Demo ? null : pilot?.GrantId);
        if (_pilotScope is null || pilot?.CharacterId != _pilot?.CharacterId)
        {
            _pilotScope?.Cancel();
            _pilotScope?.Dispose();
            _pilotScope = CancellationTokenSource.CreateLinkedTokenSource(_page);
            _busy = false;
            if (SampleHaul && _draft.PlannerOpen && !_draft.Options.CheckOnOpen && _draft.Result is null)
                SeedHaulPreview(pilot?.CharacterId);
            Say(null);
        }
        _pilot = pilot;
        var now = _data.Now;
        var busy = _busy || _draft.Checking;
        var hasPilot = pilot is not null;
        var computer = _data.Computer;
        _updating = true;
        _auto.IsChecked = computer.Config.AutoReroute && (_data.Sample != "route-confirm-auto-reroute-off" || _demoAutoChanged);
        _brake.IsChecked = computer.Config.CampBrake;
        _maxDetour.Value = computer.Config.MaxDetourExtraJumps;
        _auto.IsVisible = _detourLimit.IsVisible = _brake.IsVisible = hasPilot;
        _auto.IsEnabled = _detourLimit.IsEnabled = _brake.IsEnabled = !_busy;
        _origin.Text = _draft.Origin ?? (_data.Demo ? _sample?.Origin : Fix.SystemName) ?? "";
        _destination.Text = _draft.Destination;
        _updating = false;
        _origin.IsReadOnly = _destination.IsReadOnly = busy || _draft.Options.Haul is not null;
        _check.Content = _draft.Checking ? "Checking…" : "Check";
        _check.IsEnabled = CanCheck();
        _connect.IsVisible = !hasPilot;
        _connect.IsEnabled = !busy;
        _haulPilot.Text = pilot?.Name ?? "Public route";

        var activeWatch = pilot is null ? null : Watch(pilot.CharacterId);
        var watch = pilot is null ? null : RouteWatchCard.Build(pilot.Name, activeWatch, _draft.Warning, true, now);
        _launch.IsVisible = watch?.CanPlan != true || _draft.PlannerOpen || _draft.Checking;
        Draw(_watch, (pilot?.CharacterId, watch, _launch.IsVisible, busy),
            () => watch is null ? [] : [WatchCard(pilot!.CharacterId, watch)]);
        var notices = pilot is null ? [] : RerouteCard.Build(Reroute(pilot.CharacterId)).ToArray();
        Draw(_notices, (notices, _busy), () => notices.Select(NoticeCard));

        var rules = pilot is null ? [] : _sample is { } sample
            ? sample.AssistantWatch is { } rule ? [rule] : []
            : computer.Summary.Active ? computer.Feature<AssistantWatches>()?.Views(pilot.CharacterId) ?? [] : [];
        Draw(_rules, rules, () => rules.Select(AssistantCard));

        var alts = _data.Pilots.Where(p => p.CharacterId != pilot?.CharacterId).Select(p => (
            Id: p.CharacterId, Notices: RerouteCard.Build(Reroute(p.CharacterId)).ToArray(),
            Watch: RouteWatchCard.Build(p.Name, Watch(p.CharacterId), null, false, now))).ToArray();
        Draw(_alts, (alts, _busy), () => AltCards());

        var preview = _draft.Displayed;
        var selection = preview is null ? null : new RouteSelection(preview, Preference, _draft.UseDetour);
        DrawHaul(selection, activeWatch, now);
        var projection = selection is null ? null : RouteProjection.Build(selection.Preview, selection.Preference, selection.Detour, now);
        var blocked = selection?.Option.Path.Count > 1 && hasPilot
            ? Blocked(selection.Option) ?? (preview?.CharacterId is null && !_draft.Checking ? "Check route again" : null)
            : null;
        var confirm = selection is not null && _draft.IsConfirmed(selection);
        if (!ReferenceEquals(_drawnPreview, preview))
        {
            _drawn.Remove(_result);
            _drawnPreview = preview;
        }
        Draw(_result, (projection, pilot?.Name, blocked, busy, confirm, _launch.IsVisible), () =>
            projection is null || !_launch.IsVisible ? [] : [PreviewCard(pilot, selection!, projection, blocked, busy, confirm)]);

        IEnumerable<Control> AltCards()
        {
            foreach (var alt in alts)
            {
                foreach (var notice in alt.Notices) yield return NoticeCard(notice);
                if (alt.Watch is not null) yield return WatchCard(alt.Id, alt.Watch);
            }
        }
    }

    private void Draw<T>(StackPanel panel, T state, Func<IEnumerable<Control>> content)
    {
        var key = JsonSerializer.Serialize(state, ProjectionJson);
        if (_drawn.GetValueOrDefault(panel) == key) return;
        _drawn[panel] = key;
        panel.Children.Clear();
        panel.Children.AddRange(content());
    }

    private RouteFeature.WatchedRoute? Watch(long pilotId)
        => _data.Demo && _draft.SampleHaulWatch is { } demo ? pilotId == demo.PilotId ? demo.Route : null
            : _sample is not null ? pilotId == 1 ? _sample.Watch
            : pilotId == 3 && _data.Multibox ? BoardSample.ScoutRoute() : null
            : _data.Computer.PilotFixFor(pilotId) is { Who: not null } fix
                ? _data.Computer.Feature<RouteFeature>()?.View(fix, wholeRoute: true) : null;

    private RouteFeature.RerouteState? Reroute(long pilotId)
        => _sample is not null ? pilotId == 1 && _sample.Reroute is { } state
            ? state == "auto" ? new(null, BoardSample.Reroute(state)) : new(BoardSample.Reroute(state), null)
            : pilotId == 3 && _data.Multibox ? new(null, BoardSample.Reroute("auto") with { PilotId = 3, Pilot = "Demo Scout" }) : null
            : _data.Computer.Feature<RouteFeature>()?.RerouteView(_data.Computer.PilotFixFor(pilotId));

    private void Change(Action<ComputerConfig> change)
    {
        if (_updating || _busy || _page.IsCancellationRequested) return;
        Save(change);
        Refresh();
    }

    private bool Save(Action<ComputerConfig> change)
    {
        try
        {
            _data.Computer.Configure(change);
            Say(null);
            return true;
        }
        catch (Exception ex) when (ex is EngineInactiveException or IOException or UnauthorizedAccessException)
        {
            Say(ex switch
            {
                EngineInactiveException => "Open the active instance",
                SettingsLoadException => ex.Message,
                _ => "Settings could not be saved"
            });
            return false;
        }
    }

    private void Edited()
    {
        if (_updating || _page.IsCancellationRequested || _busy || _draft.Checking) return;
        var origin = _origin.Text ?? "";
        var destination = _destination.Text ?? "";
        if (origin == (_draft.Origin ?? (_data.Demo ? _sample?.Origin : Fix.SystemName) ?? "") && destination == _draft.Destination) return;
        _draft.Origin = origin;
        _draft.Destination = destination;
        _draft.Invalidate();
        Say(null);
        Refresh();
    }

    private bool CanCheck() => !_busy && !_draft.Checking && (_draft.Options.Haul is not null ||
        !string.IsNullOrWhiteSpace(_destination.Text) && (!string.IsNullOrWhiteSpace(_origin.Text) || Fix.SystemId > 0));

    private Task Check()
    {
        if (_page.IsCancellationRequested || !CanCheck()) return Task.CompletedTask;
        if (_data.Demo)
        {
            if (SampleHaul)
            {
                _draft.PlannerOpen = true;
                SeedHaulPreview(_pilot?.CharacterId);
                Refresh();
            }
            return Task.CompletedTask;
        }
        var from = (_origin.Text ?? "").Trim();
        var to = (_destination.Text ?? "").Trim();
        var haul = _draft.Options.Haul;
        var fix = Fix;
        var map = fix.Sde ?? _data.Computer.FollowedPilot.Sde;
        if (haul is not null && haul.PilotId != fix.Who?.CharacterId) fix = PilotFix.Unknown;
        var preference = Preference;
        var pilotId = _pilot?.CharacterId;
        var stop = _pilotScope!.Token;
        _draft.PlannerOpen = true;
        Say(null);
        return _draft.CheckAsync(async (progress, ct) =>
        {
            var sde = map ?? await _data.Get<SdeService>().GetAsync(ct);
            return await RouteService.CheckAsync(fix, from, to, sde, _data.Get<SearchService>(), _data.Get<ZkillClient>(),
                _data.Get<GameplayService>(), ct, haul is null ? null : (haul.Origin, haul.Destination),
                progress, preference, _data.Get<CharacterDataService>(),
                KillfeedFeature.RouteField(_data.Get<HazardPriorStore>(), _data.Now));
        }, () => IsCurrent(pilotId, stop), stop, Refresh, Say);
    }

    private string? Blocked(RouteService.Option option)
    {
        if (_draft.Options.Haul is { } haul && haul.PilotId != _pilot?.CharacterId) return $"Follow {haul.PilotName}";
        if (_data.Demo) return null;
        if (!_data.Computer.Summary.Active) return "Engine inactive";
        var fix = Fix;
        if (fix.Who is null) return "Locating pilot…";
        if (!fix.Online) return "Pilot offline";
        if (fix.SystemId != option.Path[0]) return "Pilot outside origin";
        if (fix.ZarzakhLock is { } gate && option.Path.Count > 1 && option.Path[1] != gate.ExitSystem)
            return "Zarzakh exit changed";
        return null;
    }

    private void Choose(RouteSelection selection, Galaxy.RoutePreference choice, bool detour)
    {
        if (_busy || _draft.Checking || _page.IsCancellationRequested || !ReferenceEquals(_draft.Result, selection.Preview)
            || _data.Pilot?.CharacterId != _pilot?.CharacterId) return;
        if (_sample is not null || SampleHaul) _samplePreference = choice;
        else if (_pilot is null) _draft.PublicPreference = choice;
        else if (choice != Preference)
        {
            var id = _pilot.CharacterId;
            if (!Save(c =>
            {
                if (choice == Galaxy.RoutePreference.Shortest) c.ShortestRoutePilots.Add(id);
                else c.ShortestRoutePilots.Remove(id);
            })) return;
        }
        _draft.UseDetour = detour;
        _draft.Confirmation = null;
        Refresh();
    }

    private void Confirm(RouteSelection selection, long pilotId)
    {
        if (_page.IsCancellationRequested || _busy || !IsCurrent(pilotId, _pilotScope!.Token) || !_draft.CanUse(selection, pilotId, Preference, false)
            || Blocked(selection.Option) is not null) return;
        _draft.Confirmation = selection;
        Refresh();
    }

    private async Task Arm(RouteSelection selection, long pilotId, bool write)
    {
        if (_page.IsCancellationRequested || _busy) return;
        var stop = _pilotScope!.Token;
        if (!CanArm(write)) return;
        if (_data.Demo)
        {
            if (SampleHaul) ArmHaulSample(selection, pilotId, write);
            return;
        }
        _busy = true;
        _draft.Warning = null;
        Refresh();
        try
        {
            var grant = write && _pilot is { } pilot ? await _actions.Grant(pilot, CurrentFeedback, stop) : null;
            if (write && grant is null) return;
            if (!CanArm(requireConfirmation: false) || write && _draft.Confirmation != selection)
            {
                CurrentFeedback(Blocked(selection.Option) ?? "Route changed");
                return;
            }
            Say(write ? "Setting destination…" : "Starting watch…");
            var engine = _data.Get<IBoardComputerView>();
            var preview = selection.Preview;
            var option = selection.Option;
            var outcome = write
                ? await RouteService.SetAndWatchAsync(_data.Get<CharacterDataService>(), engine, pilotId, preview.Target,
                    stop, path: option.Path, allowInsecureRoute: option.Security != default, expectedGrant: grant!.GrantId)
                : await RouteService.WatchAsync(engine, pilotId, preview.Target, option.Path, stop);
            if (!IsCurrent(pilotId, stop)) return;
            if (outcome is RouteService.WatchFailure error) _draft.Warning = new(pilotId, option.Stops[^1].Name, error.Note);
            else if (_draft.Options.Haul is not null) _draft.WatchedHaul = selection;
            _draft.PlannerOpen = false;
            _draft.Invalidate();
            _draft.Origin = null;
            Say(null);
        }
        catch (Exception ex) when (ToolRunner.Describe(ex) is not null)
        {
            if (write && ex is (RouteFeature.WaypointRecoveryException or NotLoggedInException) && _draft.Confirmation == selection)
                _draft.Confirmation = null;
            CurrentFeedback(RouteActions.ArmError(ex, write));
        }
        finally { Finish(stop); }

        bool CanArm(bool requireConfirmation) => selection.Option.Path.Count > 1 && IsCurrent(pilotId, stop)
            && (!requireConfirmation || _data.Pilot?.GrantId == _pilot?.GrantId)
            && _draft.CanUse(selection, pilotId, Preference, requireConfirmation) && Blocked(selection.Option) is null;
        void CurrentFeedback(string? message) { if (IsCurrent(pilotId, stop)) Say(message); }
    }

    private async Task Stop(long pilotId, Guid? routeId = null, Guid? watchId = null)
    {
        if (_page.IsCancellationRequested || _busy) return;
        if (_data.Demo)
        {
            if (_draft.SampleHaulWatch?.PilotId == pilotId)
            {
                _draft.SampleHaulWatch = null;
                _draft.WatchedHaul = null;
                Refresh();
            }
            return;
        }
        var stop = _pilotScope!.Token;
        var followed = _pilot?.CharacterId;
        if (!IsCurrent(followed, stop)) return;
        _busy = true;
        Refresh();
        try
        {
            var problem = await RouteActions.Stop(Apply, reroute: routeId is not null);
            if (!IsCurrent(followed, stop)) return;
            if (problem is null && routeId is null && _draft.Warning?.PilotId == pilotId) _draft.Warning = null;
            if (problem is null && routeId is null && pilotId == _draft.WatchedHaul?.Preview.CharacterId) _draft.WatchedHaul = null;
            Say(problem);
        }
        finally { Finish(stop); }

        Task Apply()
        {
            if (routeId is not { } id)
                return _data.Get<IBoardComputerView>().RouteAsync(new RouteRequest(0, Clear: true, ExpectedWatch: watchId), stop, pilotId);
            stop.ThrowIfCancellationRequested();
            if (!_data.Computer.Summary.Active || _data.Computer.Feature<RouteFeature>() is not { } feature)
                throw new InvalidOperationException("Stop unavailable");
            feature.StopReroute(pilotId, id);
            return Task.CompletedTask;
        }
    }

    private async Task Connect()
    {
        if (_page.IsCancellationRequested || _busy || _data.Demo) return;
        var stop = _pilotScope!.Token;
        if (stop.IsCancellationRequested) return;
        _busy = true;
        Refresh();
        try { await _actions.Connect(Say, stop); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { Finish(stop); }
    }

    private void SetWatchRule(WatchRuleView rule, string next)
    {
        if (_data.Demo || _page.IsCancellationRequested || rule.PilotId != _pilot?.CharacterId || rule.PilotId != _data.Pilot?.CharacterId) return;
        using var owner = _data.Computer.Settings.Ownership.TryEnter();
        if (owner is null || _data.Computer.Feature<AssistantWatches>() is not { } watches)
        {
            Say("Watch unavailable");
            return;
        }
        try
        {
            watches.SetState(rule.PilotId, rule.Id, rule.State == "waiting" ? "armed" : rule.State, next);
            Say(null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            Say("Watch unavailable");
        }
        Refresh();
    }

    private void Finish(CancellationToken stop)
    {
        if (stop.IsCancellationRequested) return;
        _busy = false;
        Refresh();
    }

    private void Say(string? message) { if (!_page.IsCancellationRequested) _feedback(message); }

    public void Dispose()
    {
        _draft.CancelCheck();
        _pilotScope?.Cancel();
        _pilotScope?.Dispose();
    }
}
