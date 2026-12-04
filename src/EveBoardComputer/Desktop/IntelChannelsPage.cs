using Avalonia;
using Avalonia.Controls;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;
using static EveBoardComputer.Desktop.BoardControls;
using static EveBoardComputer.Desktop.SettingsControls;

namespace EveBoardComputer.Desktop;

internal sealed record IntelLineProjection(string Channel, string Time, string Message, bool Expired);
internal sealed record IntelTriggerProjection(string System, string Status, string Distance, string Delivery, ChatIntelFeature.IntelStatus Kind);
internal sealed record IntelTestProjection(string? Problem, IntelTriggerProjection[] Triggers, string? Expiry)
{
    internal static IntelTestProjection Build(ChatIntelFeature.Preview preview, Func<long, string> name, int? priorityOverride,
        bool sampleCooldown = false)
    {
        var rows = preview.Triggers.Select(trigger => new IntelTriggerProjection(name(trigger.SystemId), trigger.Status switch
        {
            ChatIntelFeature.IntelStatus.Hostile => "Hostiles reported",
            ChatIntelFeature.IntelStatus.Clear => "Clear report",
            _ => "Raw intel"
        }, trigger.Jumps switch { 0 => "Here", 1 => "1 jump", _ => $"{trigger.Jumps} jumps" },
        trigger.OnCooldown || sampleCooldown && trigger.Jumps == 0 ? "Cooldown" :
            (priorityOverride ?? trigger.Priority) switch { 2 => "Urgent", 1 => "Notable", _ => "Info" }, trigger.Status)).ToArray();
        return new(preview.Problem, rows, preview.Problem is null && preview.Expires is { } expires ? $"Expires {EveTime.Clock(expires)}" : null);
    }

    internal static IntelLineProjection Line(ChatIntelFeature.ChannelLine line, int expiry, DateTime now)
    {
        var until = line.Observed.AddMinutes(expiry);
        var expired = until <= now;
        return new(line.Channel, expired ? "Expired" : $"Expires {EveTime.Clock(until)}",
            $"{EveTime.Clock(line.Observed)} · {line.Speaker} · {line.Message}", expired);
    }

    internal static (ComputerConfig Draft, string? Problem) Draft(ComputerConfig current, string matches, string aliases,
        int expiry, int radius, IReadOnlyDictionary<string, long>? names)
    {
        var draft = new ComputerConfig
        {
            Enabled = current.Enabled, ChatIntel = current.ChatIntel, Events = current.Events,
            IntelChannels = matches.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList(),
            IntelExpiryMinutes = expiry, Radius = radius
        };
        foreach (var line in aliases.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2 || !ChatIntelFeature.ValidAlias(pair[0]) || pair[1].Length == 0)
                return (draft, "Use alias = system");
            if (names?.ContainsKey(pair[1]) == false) return (draft, $"Unknown system · {pair[1]}");
            if (names?.ContainsKey(pair[0]) == true || !draft.IntelAliases.TryAdd(pair[0], pair[1]))
                return (draft, $"Name already used · {pair[0]}");
        }
        return (draft, null);
    }
}

internal sealed class IntelChannelsPage
{
    private readonly SettingsContext _context;
    private readonly ChatIntelFeature? _feature;
    private readonly StackPanel _results = Column(), _lines = Column();
    private readonly TextBox _matches, _aliases, _channel, _paste;
    private readonly NumericUpDown _expiry, _radius;
    private sealed record DraftInput(string Channel, string Paste, string Matches, string Aliases, int Expiry, int Radius);
    private DraftInput? _tested;
    private IntelLineProjection[]? _shown;
    private (long? Pilot, Guid? Grant) _pilot;
    private readonly ComputerConfig? _sample;

    internal StackPanel View { get; }

    internal IntelChannelsPage(SettingsContext context)
    {
        _context = context;
        _feature = context.Computer.Feature<ChatIntelFeature>();
        if (context.Data.Demo) _sample = new() { IntelAliases = new(StringComparer.OrdinalIgnoreCase) { ["TMA"] = "Tama" } };
        var config = Config;
        _matches = Box("Comma-separated channel names", string.Join(", ", config.IntelChannels), 460);
        _aliases = Box("Alias = system", string.Join(Environment.NewLine, config.IntelAliases.Select(a => $"{a.Key} = {a.Value}")), 444, 49);
        _expiry = Number("Expiry in minutes", config.IntelExpiryMinutes, 1, 120);
        _radius = Number("Radius in jumps", config.Radius, 0, 30);
        var setup = Card(
            Line(36, Check("Chat intel", config.ChatIntel, enabled => Save(c => c.ChatIntel = enabled))),
            Line(42, Field("Name matches"), _matches),
            Line(58, Field("Alias = system"), _aliases),
            Line(45, Field("Expiry (min)"), _expiry, Field("Radius (jumps)", 105), _radius, Button("Save", SaveDraft, primary: true)));
        _channel = Box("Channel name", context.Data.Demo ? "Tama Intel" :
            _feature?.LastLines().FirstOrDefault()?.Channel ?? config.IntelChannels.FirstOrDefault(), 220);
        var paste = !context.Data.Demo ? null : context.Data.Sample == "settings-intel-channels-expired"
            ? $"[ {Now.AddMinutes(-30):yyyy.MM.dd HH:mm:ss} ] Demo Scout > TMA +5 on gate"
            : "TMA +5 on gate, Kedama clr";
        _paste = Box("Chat line", paste, 389);
        var test = Button("Test", TestLine, primary: true);
        test.IsEnabled = false;
        View = Column(Line(44, Button("‹ Alerts", () => context.Navigate("Alerts")), Section("Intel channels")), setup,
            Card(Section("Test line"), Line(40, Field("Channel"), _channel), Line(46, Field("Line"), _paste, test), _results),
            Card(Section("Last matching lines"), _lines));
        foreach (var box in new[] { _channel, _paste, _matches, _aliases })
            box.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Clear(); };
        _expiry.ValueChanged += (_, _) => Clear();
        _radius.ValueChanged += (_, _) => Clear();
        _pilot = PilotKey();
        Refresh();

        Clear();
        if (context.Data.Demo) TestLine();

        void Clear()
        {
            test.IsEnabled = !string.IsNullOrWhiteSpace(_channel.Text) && !string.IsNullOrWhiteSpace(_paste.Text);
            if (_tested == Input()) return;
            _tested = null;
            _results.Children.Clear();
        }
    }

    private DraftInput Input() => new(_channel.Text?.Trim() ?? "", _paste.Text ?? "", _matches.Text ?? "", _aliases.Text ?? "",
        (int)(_expiry.Value ?? Config.IntelExpiryMinutes), (int)(_radius.Value ?? Config.Radius));

    private DateTime Now => _context.Data.Demo ? BoardSample.SettingsTime : _context.Data.Now;

    private ComputerConfig Config => _sample ?? _context.Computer.Config;

    private bool Save(Action<ComputerConfig> change)
    {
        if (_sample is null) return _context.Save(change);
        change(_sample);
        return true;
    }

    private (long? Pilot, Guid? Grant) PilotKey()
    {
        if (_context.Data.Demo) return default;
        var pilot = _context.Data.Pilot;
        return (pilot?.CharacterId, pilot?.GrantId);
    }

    internal void Refresh()
    {
        if (_pilot != PilotKey())
        {
            _pilot = PilotKey();
            _results.Children.Clear();
        }

        var now = Now;
        var lines = _context.Data.Demo ? BoardSample.IntelLines(now) : _feature?.LastLines() ?? [];
        var state = lines.Select(line => IntelTestProjection.Line(line, Config.IntelExpiryMinutes, now)).ToArray();
        if (_shown is not null && _shown.SequenceEqual(state)) return;
        _shown = state;
        _lines.Children.Clear();
        if (state.Length == 0) _lines.Children.Add(Caption("No matches yet"));
        foreach (var item in state)
        {
            var source = Field(item.Channel, 310);
            source.Foreground = Ink;
            _lines.Children.Add(Line(31, source, Caption(item.Time, item.Expired ? Dim : Cyan)));
            var line = Caption(item.Message);
            line.Margin = new Thickness(0, 0, 0, 12);
            _lines.Children.Add(line);
        }
    }

    private IReadOnlyDictionary<string, long>? Names()
        => _context.Data.Demo ? BoardSample.IntelSystems : _context.Computer.FollowedPilot.Sde?.SystemByName;

    private ComputerConfig? Draft()
    {
        var input = Input();
        var (draft, problem) = IntelTestProjection.Draft(Config, input.Matches, input.Aliases, input.Expiry, input.Radius, Names());
        _context.Feedback(problem);
        return problem is null ? draft : null;
    }

    private void SaveDraft()
    {
        if (Draft() is not { } draft) return;
        if (Save(c =>
        {
            c.IntelChannels = draft.IntelChannels;
            c.IntelAliases = draft.IntelAliases;
            c.IntelExpiryMinutes = draft.IntelExpiryMinutes;
            c.Radius = draft.Radius;
        })) _context.Feedback("Saved");
        Refresh();
    }

    private void TestLine()
    {
        if (Draft() is not { } draft) return;
        var fix = _context.Computer.FollowedPilot;
        var demo = _context.Data.Demo;
        var near = demo ? BoardSample.IntelDistances.Where(pair => pair.Value <= draft.Radius).ToDictionary()
            : fix.Radius != draft.Radius && fix.Sde is { } sde && fix.SystemId != 0
                ? Galaxy.Distances(sde, fix.SystemId, draft.Radius, false, fix.ZarzakhLock?.ExitSystem) : fix.Near;
        var input = Input();
        _tested = input;
        var now = Now;
        var result = !demo && _feature is not null
            ? _feature.TestDelivery(input.Channel, input.Paste, draft, Names(), near, now, fix.Who?.CharacterId)
            : ChatIntelFeature.Test(input.Channel, input.Paste, draft, Names(), near, now);
        var state = IntelTestProjection.Build(result, id => demo ? BoardSample.IntelSystems.Single(pair => pair.Value == id).Key
            : fix.Sde!.Systems[id].Name, draft.Events.GetValueOrDefault("intel")?.Priority,
            _context.Data.Sample == "settings-intel-channels-cooldown");
        _results.Children.Clear();
        if (state.Problem is { } problem) _results.Children.Add(Line(42, Caption(problem, Warn)));
        foreach (var row in state.Triggers)
        {
            var system = Field(row.System, 120);
            system.Foreground = Ink;
            var status = Field(row.Status, 140);
            status.Foreground = row.Kind == ChatIntelFeature.IntelStatus.Hostile ? Warn
                : row.Kind == ChatIntelFeature.IntelStatus.Clear ? Cyan : Dim;
            _results.Children.Add(Line(42, system, status, Field(row.Distance, 80), Field(row.Delivery, 85)));
        }
        if (state.Expiry is { } time) _results.Children.Add(Line(25, Caption(time)));
    }
}
