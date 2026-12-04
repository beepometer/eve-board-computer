using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using static EveBoardComputer.Desktop.BoardControls;
using static EveBoardComputer.Desktop.RoutePage;

namespace EveBoardComputer.Desktop;

internal sealed record MissionProjection(string Title, string? Wave, string? Trigger, string? Effect, string Empty)
{
    internal static MissionProjection Build(string title, FightState.MissionTrigger? trigger, bool tracked)
        => new(title, trigger is null ? null : RouteGate.Join(trigger.Pocket, trigger.Wave),
            trigger?.Trigger, trigger?.Effect, tracked ? "Triggers complete" : "No documented trigger");
}

internal sealed class MissionDraft
{
    internal long? PilotId { get; private set; }
    internal string Name { get; set; } = "";
    internal string Faction { get; set; } = "";
    internal bool Filters { get; set; }
    internal int Level { get; set; }
    internal List<string> Titles { get; set; } = [];
    internal string? Variant { get; set; }
    internal MissionPlan.Plan? Preview { get; set; }

    internal void Bind(long? id)
    {
        if (id == PilotId) return;
        PilotId = id;
        Name = Faction = "";
        Filters = false;
        Level = 0;
        Titles = [];
        Variant = null;
        Preview = null;
    }
}

internal sealed class MissionPage : IDisposable
{
    private static readonly string[] Levels = ["Any level", "Level 1", "Level 2", "Level 3", "Level 4", "Level 5"];
    private readonly BoardData _data;
    private readonly MissionDraft _draft;
    private readonly BoardWindow _window;
    private readonly Action<string?> _feedback;
    private readonly CancellationToken _page;
    private readonly StackPanel _content = Column();
    private CancellationTokenSource? _pilotScope;
    private FightState.MissionProgress? _tracked;
    private bool _busy;
    internal StackPanel View { get; }

    internal MissionPage(BoardData data, MissionDraft draft, BoardWindow window, Action<string?> feedback, CancellationToken stop)
    {
        (_data, _draft, _window, _feedback, _page) = (data, draft, window, feedback, stop);
        var back = Command("‹ Route", () => window.Navigate("Route"));
        back.Width = 78;
        View = Page(RouteHeading("Mission", back), _content);
        Refresh();
    }

    internal void Refresh()
    {
        if (_page.IsCancellationRequested) return;
        var pilotId = _data.Pilot?.CharacterId;
        var changed = _pilotScope is null || pilotId != _draft.PilotId;
        if (changed)
        {
            _pilotScope?.Cancel();
            _pilotScope?.Dispose();
            _pilotScope = CancellationTokenSource.CreateLinkedTokenSource(_page);
            _draft.Bind(pilotId);
            _busy = false;
            _content.IsEnabled = true;
            _feedback(null);
        }
        var tracked = pilotId is { } id ? Tracked(id) : null;
        if (!changed && tracked == _tracked) return;
        _tracked = tracked;
        Draw();
    }

    private FightState.MissionProgress? Tracked(long id)
    {
        if (_data.Demo)
        {
            if (_data.Sample is not ("route-mission-tracked" or "ship-trigger")) return null;
            var plan = BoardSample.Mission();
            return new(plan.Title, 0, FightState.NextTrigger(MissionService.Waves(plan)));
        }
        var computer = _data.Computer;
        return computer.ForCharacter(null, fix => fix.Who?.CharacterId == id ? computer.Fight.TrackedMission() : null);
    }

    private void Draw()
    {
        _content.Children.Clear();
        if (_draft.PilotId is not { } pilotId)
        {
            _content.Children.Add(Async(BoardSignIn.ConnectLabel, () => Load(async ct =>
            {
                await BoardSignIn.ConnectAsync(_data, _window, _feedback, ct);
                Refresh();
            }, timeout: false), true));
        }
        else if (_tracked is { } tracked)
        {
            var mission = MissionProjection.Build(tracked.Title, tracked.Next, true);
            var stop = Command("Stop tracking", () => UpdateTracking(pilotId, tracked, false));
            var actions = mission.Trigger is null ? Row(stop)
                : Row(Command("Mark triggered", () => UpdateTracking(pilotId, tracked, true), true), stop);
            _content.Children.Add(MissionCard(mission, actions));
        }
        else if (_draft.Preview is { } plan)
        {
            var waves = MissionService.Waves(plan);
            var mission = MissionProjection.Build(plan.Title, FightState.NextTrigger(waves), false);
            var actions = Row();
            if (mission.Trigger is not null)
                actions.Children.Add(Async("Track mission", () => Track(plan, waves, pilotId), true));
            actions.Children.Add(Command("Variants", () =>
            {
                _draft.Preview = null;
                _feedback(null);
                Draw();
            }));
            actions.Children.Add(Async("EVE University ↗", () => _window.Launcher.LaunchUriAsync(new Uri(plan.Url))));
            _content.Children.Add(MissionCard(mission, actions));
        }
        else DrawLookup();
    }

    private void DrawLookup()
    {
        var name = RouteInput("Mission name", 302);
        name.Text = _draft.Name;
        var faction = RouteInput("Faction (optional)", 182);
        faction.Text = _draft.Faction;
        var level = Picker("Mission level", Levels, Levels[_draft.Level], 112, _ => { });
        level.Name = "mission-level";
        var filters = InputRow(level, faction);
        filters.Height = 41;
        filters.IsVisible = _draft.Filters;
        var toggle = Toggle("Filters", _draft.Filters, visible => filters.IsVisible = _draft.Filters = visible);
        StyleToggle(toggle);
        toggle.Margin = new Thickness(8, 0, 0, 0);
        var find = Async("Find", () => Load(async ct =>
        {
            var text = (name.Text ?? "").Trim();
            var selectedLevel = level.SelectedIndex;
            var selectedFaction = (faction.Text ?? "").Trim();
            var variants = _data.Demo ? new List<string> { BoardSample.Mission().Title }
                : await _data.Get<MissionService>().FindAsync(text, selectedLevel, selectedFaction, ct);
            if (!Current(ct)) return;
            _draft.Name = text;
            _draft.Level = selectedLevel;
            _draft.Faction = selectedFaction;
            _draft.Titles = variants;
            _draft.Variant = _data.Demo ? variants.FirstOrDefault() : null;
            _feedback(variants.Count == 0 ? "No variants found" : null);
            Draw();
        }), true);
        find.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        name.TextChanged += (_, _) => find.IsEnabled = !string.IsNullOrWhiteSpace(name.Text);
        var lookup = Card(InputRow(name, find, toggle), filters);
        lookup.Padding = new Thickness(16, 12, 16, 12);
        _content.Children.Add(lookup);

        if (_draft.Titles.Count == 0) return;
        var preview = Async("Preview", () => Load(async ct =>
        {
            if (_draft.Variant is not { } title) return;
            var plan = _data.Demo ? BoardSample.Mission()
                : await _data.Get<MissionService>().PreviewAsync(title, _draft.Level, _draft.Faction, ct);
            if (!Current(ct)) return;
            _draft.Preview = plan;
            _feedback(null);
            Draw();
        }));
        preview.IsEnabled = _draft.Variant is not null;
        var picker = Picker("Mission variant", _draft.Titles.ToArray(), _draft.Variant, 560, title =>
        {
            _draft.Variant = title;
            preview.IsEnabled = true;
        });
        picker.Name = "mission-variant";
        picker.HorizontalAlignment = HorizontalAlignment.Left;
        _content.Children.Add(Card(Section("Variants"), WithTop(picker, 2), WithTop(preview, 14)));
    }

    private static Control MissionCard(MissionProjection mission, Control actions)
    {
        var card = Card(Section(mission.Title));
        var content = (StackPanel)card.Child!;
        if (mission.Wave is not null) content.Children.Add(Line(mission.Wave));
        content.Children.Add(mission.Trigger is { } trigger ? Line(trigger, Warn) : Line(mission.Empty));
        if (mission.Effect is { } effect) content.Children.Add(Line(effect));
        content.Children.Add(WithTop(actions, 5));
        return card;
    }

    private async Task Track(MissionPlan.Plan plan, List<FightState.MissionWave> waves, long pilotId)
    {
        if (_data.Demo || _busy || _data.Pilot?.CharacterId != pilotId || !ReferenceEquals(_draft.Preview, plan)) return;
        if (!_data.Computer.Summary.Active)
        {
            _feedback("Inactive instance");
            return;
        }
        await Load(async ct =>
        {
            var result = await _data.Get<MissionService>().TryArmAsync(plan.Title, waves, ct, pilotId);
            if (!Current(ct)) return;
            if (result.Armed == true)
            {
                _draft.Preview = null;
                _draft.Titles = [];
                _draft.Variant = null;
                _feedback(null);
                Refresh();
                Draw();
            }
            else _feedback(result.Armed is null ? "Check tracking status" : "Tracking unavailable");
        }, timeout: false);
    }

    private void UpdateTracking(long pilotId, FightState.MissionProgress tracked, bool advance)
    {
        if (_data.Demo || _page.IsCancellationRequested || _draft.PilotId != pilotId || _data.Pilot?.CharacterId != pilotId) return;
        var computer = _data.Computer;
        try
        {
            var changed = computer.ForCharacter(pilotId, _ => computer.Summary.Active &&
                (advance ? computer.Fight.AdvanceMission(tracked.Revision) : computer.Fight.StopMission(tracked.Revision)));
            _feedback(changed ? null : "Tracking changed");
        }
        catch (EngineCharacterMismatchException) { _feedback("Followed pilot changed"); }
        Refresh();
    }

    private bool Current(CancellationToken token)
        => !token.IsCancellationRequested && _draft.PilotId == _data.Pilot?.CharacterId;

    private async Task Load(Func<CancellationToken, Task> work, bool timeout = true)
    {
        if (_busy || _pilotScope is null || !Current(_pilotScope.Token)) return;
        var stop = _pilotScope.Token;
        _busy = true;
        _content.IsEnabled = false;
        if (timeout) _feedback("Loading…");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (timeout) request.CancelAfter(TimeSpan.FromSeconds(20));
        try { await work(request.Token); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (ArgumentException ex) { if (Current(stop)) _feedback(ex.Message); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            if (Current(stop)) _feedback("Mission lookup unavailable");
        }
        finally
        {
            if (!stop.IsCancellationRequested)
            {
                _busy = false;
                _content.IsEnabled = true;
            }
        }
    }

    private Button Async(string text, Func<Task> action, bool primary = false) => Command(text, () => _window.Run(action), primary);

    public void Dispose()
    {
        _pilotScope?.Cancel();
        _pilotScope?.Dispose();
    }
}
