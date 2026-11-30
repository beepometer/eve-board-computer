using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private static readonly Dictionary<string, long> DemoIntelSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Tama"] = 30002813, ["Kedama"] = 30002814
    };
    private static readonly Dictionary<long, int> DemoIntelNear = new()
    {
        [30002813] = 0, [30002814] = 1
    };

    private bool _demoIntelTest;
    private bool _demoIntelExpired;
    private bool _demoIntelCooldown;

    internal void ShowIntelTestDemo(bool expired, bool cooldown = false)
    {
        _demoIntelTest = true;
        _demoIntelExpired = expired;
        _demoIntelCooldown = cooldown;
        ShowSetting("Alerts", intel: true);
    }

    private Control IntelChannelSettings()
    {
        var config = _computer.Config;
        var demo = _computer.IsDemo;
        var feature = _computer.Feature<ChatIntelFeature>();
        var body = Column();
        body.Controls.Add(Row(Action("‹ Alerts", () => ShowSetting("Alerts")), Section("Intel channels")));
        var latest = Column(card: true);
        latest.Controls.Add(Section("Last matching lines"));
        var lines = Column();
        latest.Controls.Add(lines);
        (ChatIntelFeature.ChannelLine Line, bool Expired)[]? displayed = null;
        int? displayedExpiry = null;

        var setup = Column(card: true);
        var channels = Input("Comma-separated channel names", string.Join(", ", config.IntelChannels), 460);
        var aliases = Input("Alias = system", string.Join(Environment.NewLine, config.IntelAliases.Select(pair => $"{pair.Key} = {pair.Value}")), 460);
        aliases.Multiline = true;
        aliases.Height = 49;
        aliases.ScrollBars = ScrollBars.Vertical;

        var expiry = Number("Expiry in minutes", config.IntelExpiryMinutes, 1, 120);
        var radius = Number("Radius in jumps", config.Radius, 0, 30);
        setup.Controls.Add(Toggle("Chat intel", config.ChatIntel, enabled => Set(c => c.ChatIntel = enabled)));
        setup.Controls.Add(Row(Field("Name matches"), channels));
        setup.Controls.Add(Row(Field("Alias = system"), aliases));
        setup.Controls.Add(Row(Field("Expiry (min)"), expiry, Field("Radius (jumps)", 105), radius,
            Action("Save", () =>
            {
                if (!TryDraft(out var draft)) return;
                if (Set(c =>
                {
                    c.IntelChannels = draft.IntelChannels;
                    c.IntelAliases = draft.IntelAliases;
                    c.IntelExpiryMinutes = draft.IntelExpiryMinutes;
                    c.Radius = draft.Radius;
                })) Feedback("Saved", Theme.Good);
                RefreshLines();
            }, primary: true)));
        body.Controls.Add(setup);

        var sample = Column(card: true);
        sample.Controls.Add(Section("Test line"));
        var channel = Input("Channel name", demo ? "Tama Intel" : feature?.LastLines().FirstOrDefault()?.Channel
            ?? config.IntelChannels.FirstOrDefault(), 220);
        var paste = Input("Chat line", width: 389);
        var results = Column();
        var test = Action("Test", ShowResult, primary: true);
        test.Enabled = false;
        sample.Controls.Add(Row(Field("Channel"), channel));
        sample.Controls.Add(Row(Field("Line"), paste, test));
        sample.Controls.Add(results);
        body.Controls.Add(sample);
        body.Controls.Add(latest);

        foreach (Control field in new Control[] { channel, paste, channels, aliases })
            field.TextChanged += (_, _) => ClearResult();
        radius.ValueChanged += (_, _) => ClearResult();
        expiry.ValueChanged += (_, _) => ClearResult();

        RefreshLines();
        _refreshPage = RefreshLines;
        if (demo && _demoIntelTest)
        {
            paste.Text = _demoIntelExpired
                ? $"[ {_computer.UtcNow.AddMinutes(-30):yyyy.MM.dd HH:mm:ss} ] Demo Scout > TMA +5 on gate"
                : "TMA +5 on gate, Kedama clr";
            ShowResult();
        }
        return body;

        void ClearResult()
        {
            test.Enabled = !string.IsNullOrWhiteSpace(paste.Text) && !string.IsNullOrWhiteSpace(channel.Text);
            Clear(results);
        }

        void RefreshLines()
        {
            var now = _computer.UtcNow;
            var minutes = _computer.Config.IntelExpiryMinutes;
            if (demo && displayed is not null && displayedExpiry == minutes) return;
            var seen = demo ? new ChatIntelFeature.ChannelLine[]
            {
                new("Kedama Intel", now.AddMinutes(-19), "Demo Scout", "Kedama clr"),
                new("Tama Intel", now.AddMinutes(-2), "Demo Scout", "TMA +5 on gate")
            } : feature?.LastLines() ?? [];
            var rows = seen.Select(line => (Line: line, Expired: line.Observed.AddMinutes(minutes) <= now)).ToArray();
            if (displayedExpiry == minutes && displayed is not null && displayed.SequenceEqual(rows)) return;
            displayed = rows;
            displayedExpiry = minutes;
            lines.SuspendLayout();
            Clear(lines);
            if (rows.Length == 0) Add(lines, Caption("No matches yet"));
            foreach (var (line, expired) in rows)
            {
                var match = Column();
                var state = expired ? "Expired" : $"Expires {EveTime.Clock(line.Observed.AddMinutes(minutes))}";
                match.Controls.Add(Row(Field(line.Channel, 310).Also(l => l.ForeColor = Theme.Text),
                    Field(state, 175).Also(l => l.ForeColor = expired ? Theme.Dim : Theme.Cyan)));
                match.Controls.Add(Caption($"{EveTime.Clock(line.Observed)} · {line.Speaker} · {line.Message}", 560));
                Add(lines, match);
            }
            lines.ResumeLayout();
        }

        void ShowResult()
        {
            if (!TryDraft(out var draft)) return;
            var fix = _computer.FollowedPilot;
            var names = demo ? DemoIntelSystems : fix.Sde?.SystemByName;
            var near = demo
                ? DemoIntelNear.Where(pair => pair.Value <= draft.Radius).ToDictionary()
                : fix.Radius != draft.Radius && fix.Sde is { } sde && fix.SystemId != 0
                    ? Galaxy.Distances(sde, fix.SystemId, draft.Radius, false, fix.ZarzakhLock?.ExitSystem)
                    : fix.Near;
            var result = feature is not null && !demo
                ? feature.TestDelivery(channel.Text.Trim(), paste.Text, draft, names, near, _computer.UtcNow, fix.Who?.CharacterId)
                : ChatIntelFeature.Test(channel.Text.Trim(), paste.Text, draft, names, near, _computer.UtcNow);
            Clear(results);
            if (result.Problem is { } problem)
                Add(results, Caption(problem, color: Theme.Warn));
            foreach (var trigger in result.Triggers)
            {
                var system = demo ? DemoIntelSystems.Single(pair => pair.Value == trigger.SystemId).Key
                    : fix.Sde!.Systems[trigger.SystemId].Name;
                var state = trigger.Status switch
                {
                    ChatIntelFeature.IntelStatus.Hostile => "Hostiles reported",
                    ChatIntelFeature.IntelStatus.Clear => "Clear report",
                    _ => "Raw intel"
                };
                var color = trigger.Status switch
                {
                    ChatIntelFeature.IntelStatus.Hostile => Theme.Warn,
                    ChatIntelFeature.IntelStatus.Clear => Theme.Cyan,
                    _ => Theme.Dim
                };
                var priority = draft.Events.GetValueOrDefault("intel")?.Priority ?? trigger.Priority;
                var level = priority switch { 2 => "Urgent", 1 => "Notable", _ => "Info" };
                var distance = trigger.Jumps switch { 0 => "Here", 1 => "1 jump", _ => $"{trigger.Jumps} jumps" };
                Add(results, Row(Field(system, 120).Also(l => l.ForeColor = Theme.Text),
                    Field(state, 140).Also(l => l.ForeColor = color), Field(distance, 80), Field(trigger.OnCooldown || demo && _demoIntelCooldown && trigger.Jumps == 0
                        ? "Cooldown" : level, 85)));
            }
            if (result.Problem is null && result.Expires is { } until)
                Add(results, Caption($"Expires {EveTime.Clock(until)}"));
        }

        bool TryDraft(out ComputerConfig draft)
        {
            var current = _computer.Config;
            draft = new ComputerConfig
            {
                Enabled = current.Enabled,
                ChatIntel = current.ChatIntel,
                Events = current.Events,
                IntelChannels = channels.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList(),
                IntelExpiryMinutes = (int)expiry.Value,
                Radius = (int)radius.Value
            };
            var names = demo ? DemoIntelSystems : _computer.FollowedPilot.Sde?.SystemByName;
            foreach (var line in aliases.Lines.Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
                if (pair.Length != 2 || !ChatIntelFeature.ValidAlias(pair[0]) || pair[1].Length == 0)
                {
                    Feedback("Use alias = system", Theme.Warn);
                    return false;
                }
                if (names?.ContainsKey(pair[1]) == false)
                {
                    Feedback($"Unknown system · {pair[1]}", Theme.Warn);
                    return false;
                }
                if (names?.ContainsKey(pair[0]) == true || !draft.IntelAliases.TryAdd(pair[0], pair[1]))
                {
                    Feedback($"Name already used · {pair[0]}", Theme.Warn);
                    return false;
                }
            }
            Feedback(null);
            return true;
        }

        void Add(Control target, Control child)
        {
            if (!_updating)
            {
                child.Scale(new SizeF(S, S));
                Theme.Apply(child);
            }
            target.Controls.Add(child);
        }

        static void Clear(Control target)
        {
            foreach (Control child in target.Controls.Cast<Control>().ToArray()) child.Dispose();
        }

        static NumericUpDown Number(string label, int value, int min, int max) => new()
        {
            AccessibleName = label, Minimum = min, Maximum = max, Value = value,
            Width = 68, Margin = new Padding(0, 9, 8, 4)
        };
    }
}
