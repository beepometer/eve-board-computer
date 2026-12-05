using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed partial class RoutePage
{
    private Control PreviewCard(StoredCharacter? pilot, RouteSelection selection, RouteProjection route, string? blocked,
        bool busy, bool confirm)
    {
        var title = Section(route.Title);
        title.Margin = new Thickness(3, 4, 0, 9);
        title.IsVisible = _draft.Options.Haul is null;
        var choices = Row(Compare(route.Shortest, Galaxy.RoutePreference.Shortest), Compare(route.Safer, Galaxy.RoutePreference.Safer));
        if (_draft.Options.Haul is not null) choices.Margin = new Thickness(0, 5, 0, 0);
        var card = Card(title, choices);
        var contents = (StackPanel)card.Child!;
        if (route.Detour is { } detour)
        {
            var choose = Choice(detour.Name, selection.Detour, () => Choose(selection, selection.Preference, true), 108);
            contents.Children.Add(WithTop(Row(choose, Field(detour.Jumps, 74), Security(detour)), 10));
            if (detour.Coverage is { } coverage) contents.Children.Add(WithTop(Line(coverage), 8));
            if (selection.Detour && detour.Evidence?.Tone is null && detour.Evidence is { } quiet)
                contents.Children.Add(Line(quiet.Text));
        }

        if (_draft.Options.Haul is null)
            foreach (var evidence in route.Evidence) contents.Children.Add(Gate(evidence));
        if (pilot is not null && selection.Option.Path.Count > 1)
        {
            Button commit;
            if (confirm)
            {
                contents.Children.Add(WithTop(Section("Replace waypoints"), 4));
                contents.Children.Add(Line($"{pilot.Name} · {selection.Preview.Target.Name}", Ink));
                contents.Children.Add(Row(Line($"{route.Selected.Name} · {route.Selected.Jumps}", Ink), Security(route.Selected)));
                commit = Async(route.Replace, () => Arm(selection, pilot.CharacterId, true), true);
                contents.Children.Add(WithTop(Row(commit, Command("Cancel", () =>
                {
                    _draft.Confirmation = null;
                    Refresh();
                })), 10));
            }
            else
            {
                var arm = Async("Watch only", () => Arm(selection, pilot.CharacterId, false), true);
                if (_draft.Options.Haul is not null) arm.Name = "haul-watch";
                arm.IsEnabled = !busy && blocked is null;
                commit = Command("Set destination & watch", () => Confirm(selection, pilot.CharacterId));
                contents.Children.Add(WithTop(Row(arm, commit), 10));
            }
            commit.IsEnabled = !busy && blocked is null;
        }
        if (blocked is not null) contents.Children.Add(Line(blocked, Warn));

        if (route.Stops.Length > 0)
        {
            var rows = Column(StopRow("System", "Security", "Coverage"));
            rows.Margin = new Thickness(0, 6, 0, 0);
            foreach (var stop in route.Stops)
            {
                var row = StopRow(stop.System, stop.Security, stop.Mark, Ink);
                AutomationProperties.SetName(row.Children[2], $"{stop.System} coverage: {stop.Coverage}");
                ToolTip.SetTip(row.Children[2], stop.Coverage);
                rows.Children.Add(row);
            }
            contents.Children.Add(rows);
        }
        return card;

        Control Compare(RouteChoice choice, Galaxy.RoutePreference preference)
        {
            var selected = preference == selection.Preference && !selection.Detour;
            var button = Choice(choice.Name, selected, () => Choose(selection, preference, false), 268);
            button.Name = preference == Galaxy.RoutePreference.Shortest ? "route-shortest" : "route-safer";
            var jumps = Label(choice.Jumps, Subtitle, selected && _draft.Checking ? Gold : Ink);
            jumps.Margin = new Thickness(3, 6, 0, 4);
            var column = Column(button, jumps, Security(choice));
            column.Width = 280;
            if (choice.Coverage is { } coverage) column.Children.Add(WithTop(Line(coverage), 4));
            if (choice.Evidence is { } proof) column.Children.Add(WithTop(Line(proof.Text, proof.Tone == "warn" ? Warn : Dim), 4));
            return column;
        }

        Button Choice(string name, bool active, Action choose, double width)
        {
            var button = Command(name, choose, active);
            button.Width = width;
            button.IsEnabled = !busy;
            AutomationProperties.SetName(button, active ? $"{name}, selected" : name);
            return button;
        }
    }

    private Control WatchCard(long pilotId, RouteWatchCard watch)
    {
        var card = Card(Section(watch.Title), Line(watch.State, watch.Healthy ? Good : Warn));
        if (_draft.Options.Haul is not null)
            card.Padding = new Thickness(card.Padding.Left, card.Padding.Top, card.Padding.Right, card.Padding.Bottom + 4);
        var contents = (StackPanel)card.Child!;
        if (watch.WaypointStop is { } stopNote) contents.Children.Add(Line(stopNote, Warn));
        if (watch.Attribution is not null) contents.Children.Add(Line(watch.Attribution));
        foreach (var gate in watch.Crossings)
        {
            var number = Line(gate.Number);
            number.MinWidth = 14;
            number.TextWrapping = TextWrapping.NoWrap;
            var row = Row(number, Line(gate.System, Ink));
            row.Spacing = 5;
            row.MinHeight = 26;
            if (gate.NoKills) row.Children.Add(Line("NO KILLS"));
            contents.Children.Add(row);
        }

        var buttons = Row();
        if (watch.WatchId is { } watchId)
        {
            var stop = Async(watch.Ended ? "Clear" : "Stop watch", () => Stop(pilotId, watchId: watchId));
            stop.IsEnabled = !_busy;
            buttons.Children.Add(stop);
        }
        if (watch.CanPlan)
        {
            var plan = Command(_launch.IsVisible ? "Hide planner" : "Plan route", () =>
            {
                _draft.PlannerOpen = !_draft.PlannerOpen;
                if (!_draft.PlannerOpen) _draft.Confirmation = null;
                Refresh();
            });
            plan.IsEnabled = !_busy && !_draft.Checking;
            buttons.Children.Add(plan);
        }
        if (buttons.Children.Count > 0) contents.Children.Add(WithTop(buttons, 5));
        foreach (var evidence in watch.Evidence) contents.Children.Add(Gate(evidence));
        return card;
    }

    private Control NoticeCard(RerouteCard notice)
    {
        var title = Section(notice.Title);
        title.Foreground = notice.Warning ? Warn : notice.StopId is not null ? Cyan : Ink;
        var header = Row(title, Line(notice.Pilot));
        header.Spacing = 14;
        var card = Card(header);
        var contents = (StackPanel)card.Child!;
        if (notice.Place is not null)
        {
            var place = Line(notice.Place, Ink);
            if (notice.Credit is not null) ToolTip.SetTip(place, notice.Credit);
            contents.Children.Add(place);
        }
        if (notice.Reason is not null) contents.Children.Add(Line(notice.Reason));
        if (notice.Detail is not null) contents.Children.Add(Line(notice.Detail));
        if (notice.StopId is { } id)
        {
            var stop = Async("Stop", () => Stop(notice.PilotId, routeId: id));
            AutomationProperties.SetName(stop, "Stop auto reroute");
            stop.IsEnabled = !_busy;
            contents.Children.Add(WithTop(stop, 5));
        }
        return card;
    }

    private Control AssistantCard(WatchRuleView rule)
    {
        var view = RouteWatchRule.Build(rule);
        var tone = rule.State switch { "armed" => Good, "proposed" => Cyan, _ => Warn };
        var header = Row(Section(view.Title), Line(view.Status, tone));
        header.Spacing = 18;
        var card = Card(header, Line(view.Context), Line(view.Delivery));
        var contents = (StackPanel)card.Child!;
        if (view.Match is not null) contents.Children.Add(Line(view.Match, Ink));
        var actions = Row();
        foreach (var (label, state) in view.Actions)
        {
            var button = Command(label, () => SetWatchRule(rule, state), label == "Arm");
            AutomationProperties.SetName(button, $"{label} fresh camp watch within {AssistantWatches.JumpLabel(rule.MaxJumps)} for {rule.Pilot}");
            actions.Children.Add(button);
        }
        contents.Children.Add(WithTop(actions, 5));
        return card;
    }

    private static Control Gate(RouteGate gate)
    {
        var tone = gate.Tone switch { "bad" => Bad, "warn" => Warn, _ => Dim };
        var background = gate.Tone switch { "bad" => Brush.Parse("#392329"), "warn" => Selected, _ => Edge };
        var badge = new Border { Background = background, Padding = new Thickness(10, 0),
            VerticalAlignment = VerticalAlignment.Center, Child = Label(gate.Badge, Small, tone) };
        var heading = Label(gate.Title, Subtitle);
        heading.MaxWidth = 380;
        var title = Cells("Auto,Auto", heading, badge);
        badge.Margin = new Thickness(12, 0, 0, 0);
        var meta = Caption(gate.Meta);
        ToolTip.SetTip(meta, gate.Times);
        var group = Column(title, WithTop(meta, 2));
        group.Margin = new Thickness(3, 13, 0, 1);
        if (gate.Evidence is { } detail)
        {
            var evidence = Label(detail, Small);
            if (gate.Credit is not null) ToolTip.SetTip(evidence, gate.Credit);
            group.Children.Add(evidence);
        }
        return group;
    }

    private static Control Security(RouteChoice choice)
    {
        var row = Row(Band(choice.High, "high-sec", Good), Band(choice.Low, "low-sec", Warn), Band(choice.Null, "null-sec", Bad));
        row.Spacing = 18;
        return row;

        static Control Band(int count, string name, IBrush tone) => Line($"{count:N0} {name}", count == 0 ? Dim : tone);
    }

    private static Grid StopRow(string system, string security, string coverage, IBrush? tone = null)
    {
        var row = Cells("218,78,*", Caption(system, tone), Caption(security), Caption(coverage));
        row.MinHeight = 34;
        row.Margin = new Thickness(3, 0, 0, 0);
        return row;
    }

    internal static TextBlock Line(string text, IBrush? tone = null)
    {
        var label = Caption(text, tone);
        label.Margin = new Thickness(3, 2, 0, 3);
        return label;
    }

    internal static Control WithTop(Control control, double top)
    {
        control.Margin = new Thickness(control.Margin.Left, top, control.Margin.Right, control.Margin.Bottom);
        return control;
    }

    internal static Control RouteHeading(string text, params Control[] actions)
    {
        var heading = Row([Heading(text), .. actions]);
        heading.Height = 55;
        heading.Spacing = 12;
        foreach (var action in actions)
        {
            action.VerticalAlignment = VerticalAlignment.Top;
            action.Margin = new Thickness(action == actions[0] ? 16 : 0, 2, 0, 0);
        }
        return heading;
    }

    internal static TextBox RouteInput(string label, int width, IBrush? background = null)
    {
        var box = Input(label);
        box.Width = width;
        box.Height = 25;
        box.MinHeight = 0;
        box.Padding = new Thickness(2, 0);
        box.VerticalContentAlignment = VerticalAlignment.Center;
        box.FontFamily = Font;
        box.FontSize = Body;
        box.CornerRadius = new(0);
        box.BorderThickness = new Thickness(1);
        box.BorderBrush = Brush.Parse("#646464");
        box.Background = background ?? Surface;
        return box;
    }

    internal static StackPanel InputRow(params Control[] items)
    {
        var row = Row(items);
        row.Height = 42;
        foreach (var item in items) item.VerticalAlignment = VerticalAlignment.Center;
        return row;
    }

    internal static void StyleToggle(CheckBox check)
    {
        check.FontFamily = Font;
        check.FontSize = Body;
        check.Foreground = Ink;
        check.MinHeight = 34;
        check.Padding = new Thickness(4, 0, 0, 0);
        check.Resources["CheckBoxCheckBackgroundFillChecked"] = Cyan;
        check.Resources["CheckBoxCheckBackgroundStrokeChecked"] = Cyan;
        check.Resources["CheckBoxCheckGlyphForegroundChecked"] = Back;
    }

    internal static Button Command(string text, Action click, bool primary = false)
        => BoardControls.Action(text, click, primary);

    private Button Async(string text, Func<Task> action, bool primary = false)
        => Command(text, () => _run(action), primary);
}
