using Avalonia;
using Avalonia.Controls;
using EveBoardComputer.Computer;
using EveBoardComputer.WebUi;
using static EveBoardComputer.Desktop.BoardControls;
using static EveBoardComputer.Desktop.SettingsControls;

namespace EveBoardComputer.Desktop;

internal sealed record AlertsProjection(string[] Phones, string? Muted, string? TopicHost, bool CanTest)
{
    internal static string DesktopLabel(bool windows, bool mac) =>
        windows ? "Windows alerts" : mac ? "macOS notifications" : "Desktop notifications";

    internal static AlertsProjection Build(string[] phones, DateTime? muted, string? topic)
    {
        var validUrl = Ambient.IsPushUrl(topic ?? "");
        return new(phones, muted is { } until ? $"Muted until {EveTime.Clock(until)} UTC" : null,
            topic is null ? null : validUrl ? new Uri(topic).Host : "Invalid URL", validUrl || phones.Length > 0);
    }

    internal static bool CanSaveTopic(string topic, AwayAlerts selected) =>
        Ambient.IsPushUrl(topic) && selected != AwayAlerts.None;

    internal static void SaveTopic(ComputerConfig config, string topic, AwayAlerts selected)
    {
        config.PushUrl = topic;
        config.PushEvents = selected;
    }
}

internal sealed class AlertsPage
{
    private static readonly (string Name, AwayAlerts Kind)[] Kinds =
        [("Deadlines", AwayAlerts.Deadlines), ("Gate danger", AwayAlerts.Gate), ("Autopilot", AwayAlerts.Autopilot), ("Player tackle", AwayAlerts.Tackle)];
    private readonly SettingsContext _context;
    private readonly ComputerConfig _sample;
    private readonly TextBlock _muted = Caption("");
    private readonly StackPanel _phones = Column();
    private readonly ContentControl _push = new();
    private readonly Border _pushCard;
    private Task<TimeSpan?>? _idleProbe;
    private DateTime _nextIdleProbe;
    private readonly ContentControl _speech = new();
    private string[] _subscribed = [];
    private string? _externalTopic;
    private AwayAlerts _externalKinds;
    private (bool Enabled, string Voice, double Volume)? _shownSpeech;
    private bool _editing;
    private bool _sending;
    private Action? _updateSend;

    internal StackPanel View { get; }

    internal AlertsPage(SettingsContext context)
    {
        _context = context;
        _sample = BoardSample.SettingsAlerts(context.Data.Sample);
        _editing = context.Data.Sample == "settings-alerts-setup";
        var notifications = Check(AlertsProjection.DesktopLabel(context.Data.Sample == "settings-alerts-voice-commands" || OperatingSystem.IsWindows(), OperatingSystem.IsMacOS()),
            Config.Notifications, value => Save(c => c.Notifications = value));
        var desktop = Card(Section("Desktop"), Line(28, notifications), _muted);
        _pushCard = Card(Section("Phone push"), _phones, _push);
        _pushCard.IsVisible = context.Data.Demo;
        View = Column(desktop, _pushCard, _speech,
            Button("Intel channels", () => context.Navigate("Intel channels")));
        if (context.Data.VoiceCommandsAvailable || context.Data.Sample == "settings-alerts-voice-commands")
            ((StackPanel)desktop.Child!).Children.Add(Line(31, Check("Voice commands · " + Config.VoiceCommandHotkey,
                Config.VoiceCommands, value => Save(c => c.VoiceCommands = value))));
        _muted.Margin = new Thickness(3, 3, 0, 3);
        Refresh();
        BuildPush();
    }

    private ComputerConfig Config => _context.Data.Demo ? _sample : _context.Computer.Config;

    private bool Save(Action<ComputerConfig> change)
    {
        if (!_context.Data.Demo) return _context.Save(change);
        change(_sample);
        return true;
    }

    private string[] Phones() => _context.Data.Demo ? BoardSample.SettingsPhones(_context.Data.Sample)
        : Config is { WebUi: true, WebUiTailscale: true }
            ? WebUiAccess.Sessions().Where(s => s.Push is not null).Select(s => s.Device).ToArray() : [];

    internal void Refresh()
    {
        if (!_context.Data.Demo)
        {
            if (_idleProbe is { IsCompleted: true } probe)
            {
                _pushCard.IsVisible = probe.IsCompletedSuccessfully && probe.Result.HasValue;
                _idleProbe = null;
            }
            if (_idleProbe is null && _context.Data.Now >= _nextIdleProbe)
            {
                _nextIdleProbe = _context.Data.Now.AddSeconds(30);
                _idleProbe = Task.Run(Ambient.ReadIdle, _context.Stop);
            }
        }
        var config = Config;
        var state = AlertsProjection.Build(Phones(), _context.Data.Sample == "settings-alerts-muted"
            ? BoardSample.SettingsTime.AddMinutes(30) : _context.Computer.AlertsMutedUntil, config.PushUrl);
        _muted.IsVisible = state.Muted is not null;
        _muted.Text = state.Muted;
        if (!_subscribed.SequenceEqual(state.Phones))
        {
            _subscribed = state.Phones;
            _phones.Children.Clear();
            foreach (var name in _subscribed) _phones.Children.Add(Line(24, Caption(name, Good)));
        }
        if (!_editing && (_externalTopic != config.PushUrl || _externalKinds != config.PushEvents) &&
            _push.Content is not null && !_sending)
            BuildPush();
        _updateSend?.Invoke();
        if (_shownSpeech != (config.Voice, config.SpeechVoice, config.Volume)) BuildSpeech();
    }

    private void BuildPush()
    {
        var config = Config;
        _externalTopic = config.PushUrl;
        _externalKinds = config.PushEvents;
        var body = Column();
        _push.Content = body;
        if (!_editing)
        {
            var topic = config.PushUrl;
            var state = AlertsProjection.Build(_subscribed, null, topic);
            if (state.TopicHost is { } host) body.Children.Add(Line(24, Caption(host)));
            body.Children.Add(Choices(config.PushEvents, (flag, value) =>
            {
                if (!Save(c => c.PushEvents = Select(c.PushEvents, flag, value))) return false;
                _externalKinds = Config.PushEvents;
                return true;
            }));
            var actions = new List<Control> { Button(topic is null ? "Add ntfy" : "Edit ntfy", () => EditPush(true)) };
            if (topic is not null) actions.Add(Button("Disable ntfy", () =>
            {
                if (Save(c => c.PushUrl = null)) EditPush(false);
            }));
            actions.Add(TestButton(() => Config.PushUrl ?? ""));
            body.Children.Add(Line(44, actions.ToArray()));
            return;
        }

        var url = Box("HTTPS topic URL", config.PushUrl ?? (_context.Data.Demo ? "https://ntfy.sh/demo" : null), 342);
        var selected = config.PushEvents;
        string Destination() => url.Text?.Trim() ?? "";
        var save = Button("Save", () =>
        {
            var topic = Destination();
            if (AlertsProjection.CanSaveTopic(topic, selected) && Save(c => AlertsProjection.SaveTopic(c, topic, selected)))
                EditPush(false);
        }, primary: true);
        var send = TestButton(Destination);
        url.TextChanged += (_, _) => UpdateDraft();
        body.Children.Add(Line(42, Field("ntfy", 62), url));
        body.Children.Add(Choices(selected, (flag, value) =>
        {
            selected = Select(selected, flag, value);
            UpdateDraft();
            return true;
        }));
        body.Children.Add(Line(44, save, Button("Cancel", () => EditPush(false)), send));
        UpdateDraft();

        void UpdateDraft()
        {
            save.IsEnabled = AlertsProjection.CanSaveTopic(Destination(), selected);
            _updateSend?.Invoke();
        }
    }

    private Button TestButton(Func<string> destination)
    {
        var send = Button("Send test", () => _context.Run(async () =>
        {
            if (_context.Data.Demo || _sending) return;
            _sending = true;
            _updateSend?.Invoke();
            try
            {
                var results = await _context.Computer.Ambient.DeliverAsync(_context.Computer.Settings, destination(),
                    PushPayload.Test, AwayAlerts.None, null, TimeSpan.FromMinutes(2), _context.Stop);
                if (!_context.Stop.IsCancellationRequested)
                    _context.Feedback(results.Length > 0 && results.All(ok => ok) ? "Test sent" : "Delivery failed");
            }
            finally
            {
                _sending = false;
                if (!_context.Stop.IsCancellationRequested) _updateSend?.Invoke();
            }
        }), primary: true);
        _updateSend = () => send.IsEnabled = !_sending && AlertsProjection.Build(_subscribed, null, destination()).CanTest;
        _updateSend();
        return send;
    }

    private void EditPush(bool editing)
    {
        _editing = editing;
        BuildPush();
    }

    private static StackPanel Choices(AwayAlerts selected, Func<AwayAlerts, bool, bool> change)
    {
        var row = Line(33, Kinds.Select(k => Check(k.Name, selected.HasFlag(k.Kind), value => change(k.Kind, value))).ToArray());
        row.Spacing = 16;
        return row;
    }

    private static AwayAlerts Select(AwayAlerts selected, AwayAlerts flag, bool value)
        => value ? selected | flag : selected & ~flag;

    private void BuildSpeech()
    {
        var config = Config;
        _shownSpeech = (config.Voice, config.SpeechVoice, config.Volume);
        var rows = Column(Line(31, Check("Speak urgent alerts", config.Voice, value =>
        {
            if (!Save(c => c.Voice = value)) return false;
            BuildSpeech();
            return true;
        })));
        var players = SpeechPlayers.Current;
        _speech.Content = Card(rows);
        _speech.IsVisible = _context.Data.Demo || players.Available;
        if (!config.Voice || !_speech.IsVisible) return;

        var voices = _context.Data.Demo ? new[] { "George", "Nicole", "System" } : players.Choices;
        var voice = SavedPicker("Voice", voices,
            () => _context.Data.Demo ? Config.SpeechVoice : players.Select(Config.SpeechVoice), selected =>
            {
                if (!Save(c => c.SpeechVoice = selected)) return false;
                _shownSpeech = (true, Config.SpeechVoice, Config.Volume);
                return true;
            }, 108);
        var volume = Number("Volume percent", (int)Math.Round(config.Volume * 100), 0, 100, step: 5);
        var sample = Button("Play sample", () =>
        {
            if (_context.Data.Demo) return;
            try { _context.Computer.Say("Gate danger reported.", 2); }
            catch (ToolUserException ex) { _context.Feedback(ex.Message); }
        });
        sample.IsEnabled = volume.Value > 0;
        volume.ValueChanged += (_, _) =>
        {
            if (volume.Value is not { } value) return;
            if ((decimal)Math.Round(Config.Volume * 100) == value) return;
            if (!Save(c => c.Volume = (double)value / 100))
                volume.Value = (decimal)Math.Round(Config.Volume * 100);
            _shownSpeech = (true, Config.SpeechVoice, Config.Volume);
            sample.IsEnabled = Config.Volume > 0;
        };
        rows.Children.Add(Line(40, Field("Voice"), voice));
        rows.Children.Add(Line(44, Field("Volume (%)"), volume, sample));
    }
}
