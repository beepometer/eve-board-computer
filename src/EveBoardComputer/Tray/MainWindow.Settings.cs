using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using EveBoardComputer.Modules;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private static readonly (string Url, string Kind)[] DemoNetworks =
        [("http://192.168.1.4:8790", "local network"), ("http://100.64.0.10:8790", "Tailscale")];
    private string? _pin;
    private bool _pairing;
    private bool _intelSettings;
    private bool _lan;
    private bool _editPush;
    private bool _demoPushPreview;
    private bool _demoPaired;
    private HashSet<string> _devicesAtPin = [];

    private Control SettingsPage()
    {
        var page = Page();
        page.Controls.Add(Heading("Settings", utc: _intelSettings));
        var tabs = Row(SettingsSections.Select(name => (Control)Action(name, () => ShowSetting(name), primary: name == _setting)).ToArray());
        tabs.Margin = new Padding(0, 0, 0, 12);
        page.Controls.Add(tabs);
        page.Controls.Add(_setting switch
        {
            "Characters" => CharactersSettings(),
            "Phone" => DevicesSettings(),
            "Alerts" => _intelSettings ? IntelChannelSettings() : NotificationsSettings(),
            "Assistant" => AssistantSettings(),
            "Diagnostics" => DiagnosticsSettings(),
            _ => throw new ArgumentOutOfRangeException(nameof(_setting))
        });
        return page;
    }

    private Control CharactersSettings()
    {
        var card = Column(card: true);
        var logins = _computer.IsDemo ? null : _sso.ReadLogins();
        var characters = logins?.Characters ?? TradingDemoRoster();
        var followed = Followed(characters);
        if (logins?.Recovery is { } recovery)
            card.Controls.Add(Caption(recovery, color: Theme.Warn));
        foreach (var pilot in characters)
        {
            var active = pilot.CharacterId == followed?.CharacterId;
            var name = Field(pilot.Name, 170);
            name.ForeColor = Theme.Text;
            Control follow = active ? Field("Following", 118).Also(l => l.ForeColor = Theme.Good)
                : Action("Follow", () =>
                {
                    if (Set(c => c.Character = pilot.Name))
                    {
                        _routeResult = null;
                        _routeOrigin = null;
                        _computer.Feature<PositionFeature>()?.CheckOnlineSoon();
                        ShowSetting("Characters");
                    }
                }, 118);
            var enrolled = _computer.Config.TradingAlts.Contains(pilot.CharacterId) || _computer.IsDemo && pilot.CharacterId == 2;
            var trading = Toggle("Trading alt", enrolled, enabled => Set(c =>
            {
                if (enabled) c.TradingAlts.Add(pilot.CharacterId);
                else c.TradingAlts.Remove(pilot.CharacterId);
            }));
            trading.Enabled = pilot.Scopes.Contains(TradingOrderService.OrdersScope);
            trading.MinimumSize = new Size(105, 0);
            trading.AccessibleName = $"Trading alt · {pilot.Name}";
            var access = Action("Data access", async () =>
            {
                if (await GrantAsync(pilot, SsoOptions.DefaultReadScopes.ToArray())) ShowSetting("Characters");
            });
            access.Enabled = !SsoOptions.DefaultReadScopes.All(pilot.Scopes.Contains);
            card.Controls.Add(Row(name, follow, trading, access, Action("Remove", () =>
            {
                if (_computer.IsDemo) return;
                if (MessageBox.Show(this, $"Remove {pilot.Name} from this PC?", "Remove character",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                if (!Set(c =>
                {
                    if (string.Equals(c.Character, pilot.Name, StringComparison.OrdinalIgnoreCase)) c.Character = null;
                    c.TradingAlts.Remove(pilot.CharacterId);
                })) return;
                _sso.Logout(pilot.CharacterId);
                _computer.Feature<PositionFeature>()?.CheckOnlineSoon();
                _routeResult = null;
                _routeOrigin = null;
                ShowSetting("Characters");
            })));
        }
        card.Controls.Add(Action(characters.Count == 0 ? "Follow pilot" : "Add character", LoginAsync, primary: true));
        return card;
    }

    internal void PairPhone()
    {
        _lan = false;
        if (_pin is { } pin && !WebUiAccess.IsCurrentPin(pin)) _pin = null;
        _pairing = _computer.Config.WebUi || Set(c => c.WebUi = true);
        ShowSetting("Phone");
        if (!_pairing) Feedback("Open the active instance", Theme.Bad);
    }

    internal void ShowPairingDemo(bool paired)
    {
        _demoPaired = paired;
        _pairing = !paired;
        _pin = paired ? null : "0427";
        ShowSetting("Phone");
    }

    internal void ShowPairingNetworkDemo()
    {
        _lan = true;
        ShowSetting("Phone");
    }

    internal void ShowPhoneAlertsSetupDemo(bool editing = true, bool preview = false)
    {
        _editPush = editing;
        _demoPushPreview = preview;
        ShowSetting("Alerts");
    }

    private Control DevicesSettings()
    {
        var body = Column();
        var content = Column();
        body.Controls.Add(content);

        string? previous = null;
        RefreshDevices();
        _refreshPage = RefreshDevices;
        return body;

        void RefreshDevices()
        {
            var enabled = _computer.Config.WebUi || _computer.IsDemo && (_pairing || _demoPaired);
            var listener = _computer.IsDemo ? new WebUiServer.Listener(8790, DemoNetworks) : _web.CurrentListener;
            var problem = _computer.IsDemo ? null : _web.Problem;
            var devices = _computer.IsDemo
                ? _demoPaired ? new List<WebUiAccess.Session> { new("", "Demo phone", DateTime.UtcNow, DateTime.UtcNow) } : []
                : WebUiAccess.Sessions();
            if (_pairing && _pin is null && enabled && listener is not null)
                IssuePin();

            var pinValid = _pin is { } pin && (_computer.IsDemo || WebUiAccess.IsCurrentPin(pin));
            if (_pairing && _pin is not null && !pinValid && devices.Any(device => !_devicesAtPin.Contains(device.Hash)))
            {
                _pairing = false;
                _pin = null;
            }
            var signature = $"{enabled}:{listener?.Port}:{string.Join(' ', listener?.PhoneAddresses.Select(a => a.Url) ?? [])}:{problem}:{pinValid}:{_pin}:" +
                string.Join(' ', devices.Select(d => d.Hash));
            if (signature == previous) return;
            previous = signature;
            content.SuspendLayout();
            foreach (Control old in content.Controls.Cast<Control>().ToArray()) old.Dispose();

            var pairing = Column(card: true);
            content.Controls.Add(pairing);
            if (!_pairing)
            {
                pairing.Controls.Add(Row(Action("Pair phone", PairPhone, primary: true),
                    Field(enabled ? "Sharing on" : "Sharing off", 130).Also(l => l.ForeColor = enabled ? Theme.Good : Theme.Dim)));
            }
            else if (!_computer.Summary.Active)
                pairing.Controls.Add(Caption("Open the active instance", color: Theme.Warn));
            else if (problem is not null && listener is null)
                pairing.Controls.Add(Row(Field("Phone sharing unavailable", 190), Action("Diagnostics", () => ShowSetting("Diagnostics"))));
            else if (listener is null)
                pairing.Controls.Add(Caption("Starting phone sharing…"));
            else if (!pinValid)
                pairing.Controls.Add(Row(Field("PIN unavailable", 165),
                    Action("New PIN", NewPin, primary: true)));
            else
            {
                var (here, phone) = PairingLinks(listener.Port, _pin!, listener.PhoneAddresses);
                if (phone.Length == 0)
                    pairing.Controls.Add(Caption("No phone network", color: Theme.Warn));
                else
                {
                    var link = _lan ? phone.FirstOrDefault(p => p.Label == "LAN", phone[0]) : phone[0];
                    if (phone.Length > 1)
                        pairing.Controls.Add(Row(phone.Select(network => (Control)Action(network.Label, () =>
                        {
                            _lan = network.Label == "LAN";
                            ShowSetting("Phone");
                        }, primary: network.Label == link.Label)).ToArray()));
                    else pairing.Controls.Add(Section(link.Label));
                    pairing.Controls.Add(Row(PairingQr(link.Url, link.Label), PairingDetails(link.Url)));
                }
                if (phone.Length == 0)
                    pairing.Controls.Add(Row(Field($"PIN  {_pin}", 96), Action("Open on this PC", () => LaunchDashboard(here))));
            }

            var paired = Column(card: true);
            paired.Controls.Add(Section("Paired devices"));
            if (devices.Count == 0) paired.Controls.Add(Caption("No paired devices"));
            foreach (var device in devices.OrderByDescending(x => x.LastSeen))
            {
                var deviceInfo = Column();
                deviceInfo.Controls.Add(Caption(device.Device, 300, Theme.Text));
                deviceInfo.Controls.Add(Caption($"Last seen · {EveTime.Age(device.LastSeen, _computer.UtcNow)}", 300));
                paired.Controls.Add(Row(deviceInfo, Action("Revoke", () =>
                {
                    if (!_computer.IsDemo) WebUiAccess.SignOut(device.Hash);
                    RefreshDevices();
                }).Also(b => b.Enabled = _computer.Summary.Active)));
            }
            content.Controls.Add(paired);

            if (enabled)
                content.Controls.Add(Action("Stop sharing", () =>
                {
                    if (!Set(c => c.WebUi = false)) return;
                    _pairing = false;
                    WebUiAccess.CancelPin(_pin);
                    _pin = null;
                    ShowSetting("Phone");
                }));
            if (!_updating)
            {
                foreach (Control item in content.Controls)
                {
                    item.Scale(new SizeF(S, S));
                    Theme.Apply(item);
                }
            }
            content.ResumeLayout();

            void NewPin()
            {
                IssuePin();
                ShowSetting("Phone");
            }

            void IssuePin()
            {
                _devicesAtPin = devices.Select(d => d.Hash).ToHashSet();
                _pin = _computer.IsDemo ? "0427" : WebUiAccess.NewPin();
            }

            Control PairingDetails(string url)
            {
                var details = Column();
                var address = url.Split('#')[0].TrimEnd('/');
                details.Controls.Add(Theme.Label($"PIN   {_pin}", Theme.Title, Theme.Gold));
                details.Controls.Add(Caption(address, 344));
                details.Controls.Add(Row(Action("Copy address", () =>
                {
                    Clipboard.SetText(address);
                    Feedback("Address copied");
                }), Action("New PIN", NewPin)));
                return details;
            }
        }
    }

    internal static (Uri Here, (string Url, string Label)[] Phone) PairingLinks(int port, string pin, IReadOnlyList<(string Url, string Kind)> addresses)
    {
        var fragment = $"pair={pin}";
        var phone = addresses.OrderBy(a => a.Kind != "Tailscale").DistinctBy(a => a.Kind)
            .Select(a => (Url: $"{a.Url}/#{fragment}", Label: a.Kind == "Tailscale" ? "Tailscale" : "LAN")).ToArray();
        return (DashboardAddress(port, fragment), phone);
    }

    private static Uri DashboardAddress(int port, string fragment)
        => new UriBuilder(Uri.UriSchemeHttp, "localhost", port) { Fragment = fragment }.Uri;

    private static PictureBox PairingQr(string url, string network)
    {
        using var generator = new QRCoder.QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.M);
        using var qr = new QRCoder.PngByteQRCode(data);
        using var stream = new MemoryStream(qr.GetGraphic(4));
        using var image = Image.FromStream(stream);
        var preview = new Bitmap(image);
        var picture = new PictureBox
        {
            Image = preview, SizeMode = PictureBoxSizeMode.Zoom, Size = preview.Size,
            Margin = new Padding(0, 6, 18, 6), AccessibleName = $"{network} pairing QR"
        };
        picture.Disposed += (_, _) => preview.Dispose();
        return picture;
    }

    private Control NotificationsSettings()
    {
        var body = Column();
        var config = _computer.Config;
        var windows = Column(card: true);
        windows.Controls.Add(Section("Desktop"));
        windows.Controls.Add(Toggle("Windows alerts", config.Notifications, value => Set(c => c.Notifications = value)));
        windows.Controls.Add(Toggle("Auto reroute", config.AutoReroute, value => Set(c => c.AutoReroute = value)));
        var muteStatus = Caption("");
        windows.Controls.Add(muteStatus);
        _refreshPage = () =>
        {
            var muted = _computer.AlertsMutedUntil;
            muteStatus.Visible = muted is not null;
            muteStatus.Text = muted is { } until ? $"Muted until {EveTime.Clock(until)} UTC" : "";
        };
        body.Controls.Add(windows);

        var phone = Column(card: true);
        if (config.PushUrl is null && !_editPush)
            phone.Controls.Add(Action("Set up phone push", () =>
            {
                _editPush = true;
                ShowSetting("Alerts");
            }, primary: true));
        else
        {
            phone.Controls.Add(Section("Phone push"));
            if (config.PushUrl is { } saved && !_editPush)
            {
                phone.Controls.Add(Caption(Ambient.IsPushUrl(saved) ? new Uri(saved).Host : "Invalid URL", color: Theme.Dim));
                phone.Controls.Add(PushChoices(config.PushEvents, (flag, value) =>
                    Set(c => c.PushEvents = Select(c.PushEvents, flag, value))));
                phone.Controls.Add(PushTest(() => saved, null, Action("Edit", () =>
                {
                    _editPush = true;
                    ShowSetting("Alerts");
                }), Action("Disable", () =>
                {
                    if (Set(c => c.PushUrl = null)) ShowSetting("Alerts");
                })));
            }
            else
            {
                var url = Input("HTTPS topic URL", config.PushUrl ?? (_computer.IsDemo ? "https://ntfy.sh/demo" : null), 342);
                var selected = config.PushEvents;
                var save = Action("Save", () =>
                {
                    if (Ambient.IsPushUrl(url.Text.Trim()) && Set(c =>
                    {
                        if (c.PushUrl is null) c.WebUi = true; // Event links use the paired dashboard.
                        c.PushUrl = url.Text.Trim();
                        c.PushEvents = selected;
                    }))
                    {
                        _editPush = false;
                        ShowSetting("Alerts");
                    }
                }, primary: true);
                void UpdateSave() => save.Enabled = Ambient.IsPushUrl(url.Text.Trim()) && selected != AwayAlerts.None;
                url.TextChanged += (_, _) => UpdateSave();
                UpdateSave();
                phone.Controls.Add(Row(Field("ntfy", 62), url));
                phone.Controls.Add(PushChoices(selected, (flag, value) =>
                {
                    selected = Select(selected, flag, value);
                    UpdateSave();
                    return true;
                }));
                phone.Controls.Add(PushTest(() => url.Text.Trim(), url, save, Action("Cancel", () =>
                {
                    _editPush = false;
                    ShowSetting("Alerts");
                })));
            }
        }
        body.Controls.Add(phone);

        var speech = Column(card: true);
        speech.Controls.Add(Toggle("Speak urgent alerts", config.Voice, value =>
        {
            if (!Set(c => c.Voice = value)) return false;
            ShowSetting("Alerts");
            return true;
        }));
        if (config.Voice)
        {
            var volume = new NumericUpDown
            {
                AccessibleName = "Volume percent", Minimum = 0, Maximum = 100, Increment = 5,
                Value = (decimal)Math.Round(config.Volume * 100), Width = 68, Margin = new Padding(0, 9, 8, 4)
            };
            var sample = Action("Play sample", () =>
            {
                try { _computer.Say("Gate danger reported.", 2); }
                catch (ToolUserException ex) { Feedback(ex.Message, Theme.Warn); }
            });
            sample.Enabled = volume.Value > 0;
            volume.ValueChanged += (_, _) =>
            {
                if (!_updating) Set(c => c.Volume = (double)volume.Value / 100);
                sample.Enabled = volume.Value > 0;
            };
            speech.Controls.Add(Row(Field("Volume (%)"), volume, sample));
        }
        body.Controls.Add(speech);
        body.Controls.Add(Action("Intel channels", () => ShowSetting("Alerts", intel: true)));
        return body;

        Control PushChoices(AwayAlerts selected, Func<AwayAlerts, bool, bool> change)
        {
            return Row(Choice("Deadlines", AwayAlerts.Deadlines), Choice("Gate danger", AwayAlerts.Gate), Choice("Player tackle", AwayAlerts.Tackle));

            CheckBox Choice(string label, AwayAlerts flag) => Toggle(label, selected.HasFlag(flag), value => change(flag, value))
                .Also(box => box.Margin = new Padding(0, 6, 14, 4));
        }

        static AwayAlerts Select(AwayAlerts selected, AwayAlerts flag, bool value) => value ? selected | flag : selected & ~flag;
    }

    private Control PushTest(Func<string> destination, TextBox? url, params Button[] actions)
    {
        var payload = PushPayload.Test;
        var group = Column();
        var preview = Column();
        var expanded = _demoPushPreview;
        var toggle = ActionButton(expanded ? "Hide test" : "Preview test", 124);
        toggle.Click += (_, _) =>
        {
            expanded = !expanded;
            preview.Visible = expanded;
            toggle.Text = expanded ? "Hide test" : "Preview test";
        };
        var send = ActionButton("Send test", primary: true);
        var sending = false;
        BindAction(send, async () =>
        {
            if (_computer.IsDemo || sending) return;
            sending = true;
            UpdateDestination();
            try
            {
                var sent = await _computer.Ambient.PushAsync(destination(), payload, _lifetime.Token);
                if (!send.IsDisposed) Feedback(sent ? "Test sent" : "Delivery failed", sent ? Theme.Good : Theme.Bad);
            }
            finally
            {
                sending = false;
                if (!send.IsDisposed) UpdateDestination();
            }
        });
        void UpdateDestination() => send.Enabled = !sending && Ambient.IsPushUrl(destination());
        if (url is not null) url.TextChanged += (_, _) => UpdateDestination();
        UpdateDestination();

        preview.Controls.Add(Section("Test payload"));
        preview.Controls.Add(PayloadField("Title", payload.Title));
        preview.Controls.Add(PayloadField("Message", payload.Body));
        preview.Controls.Add(PayloadField("Priority", payload.Priority));
        preview.Controls.Add(send);
        preview.Visible = expanded;
        group.Controls.Add(Row([.. actions, toggle]));
        group.Controls.Add(preview);
        return group;

        static Control PayloadField(string label, string value)
        {
            var key = Field(label, 76);
            var text = Field(value, 260);
            text.ForeColor = Theme.Text;
            foreach (var field in new[] { key, text })
            {
                field.Height = 22;
                field.Margin = new Padding(0, 1, 8, 1);
            }
            return Row(key, text);
        }
    }

    private Control AssistantSettings()
    {
        const int buttonWidth = 140;
        var body = Column();
        var card = Column(card: true);
        body.Controls.Add(card);
        var exe = _computer.IsDemo ? @"C:\Apps\EVE Board Computer\eve-board-computer.exe" : Application.ExecutablePath;
        card.Controls.Add(Row(Field("Claude Code"), SetupButton("Claude Code", "claude")));
        card.Controls.Add(Row(Field("Claude Desktop"), Action("Download .mcpb", () =>
            Open(TrayApp.RepoUrl + "/releases/latest/download/eve-board-computer.mcpb"), buttonWidth)));
        card.Controls.Add(Row(Field("Codex CLI"), SetupButton("Codex CLI", "codex")));
        card.Controls.Add(Row(Field("Other MCP client"), Action("Copy command", () =>
        {
            Clipboard.SetText($"\"{exe}\" --mcp");
            Feedback("Copied", Theme.Good);
        }, buttonWidth)));
        var writes = Column(card: true);
        var allowed = _computer.Config.AllowAssistantWrites;
        writes.Controls.Add(Toggle("Allow mail, contact, fleet and calendar writes", allowed, enabled =>
        {
            if (!Set(c => c.AllowAssistantWrites = enabled)) return false;
            ShowSetting("Assistant");
            return true;
        }));
        if (allowed)
        {
            IReadOnlyList<StoredCharacter> pilots = _computer.IsDemo ? [] : _sso.Characters;
            var scopes = _sso.RequestedAssistantScopes;
            if (_computer.IsDemo || pilots.Count == 0)
                writes.Controls.Add(Action("Grant EVE access", LoginAsync));
            else
                foreach (var pilot in pilots.Where(p => scopes.Except(p.Scopes).Any()))
                    writes.Controls.Add(Row(Field(pilot.Name, 170), Action("Grant EVE access", async () =>
                    {
                        if (await GrantAsync(pilot, scopes)) ShowSetting("Assistant");
                    })));
        }
        body.Controls.Add(writes);
        return body;

        Button SetupButton(string label, string cli)
        {
            var button = ActionButton("Set up", buttonWidth);
            button.AccessibleName = $"Set up {label}";
            BindAction(button, async () =>
            {
                if (_computer.IsDemo) return;
                var path = AssistantSetup.FindCli(cli, Environment.GetEnvironmentVariable("PATH"));
                if (path is null)
                {
                    Feedback($"{label} not found", Theme.Warn);
                    return;
                }

                button.Enabled = false;
                Feedback(null);
                try
                {
                    using var process = Process.Start(AssistantSetup.StartInfo(path, exe, claude: cli == "claude"));
                    if (process is null) Feedback("Setup failed", Theme.Bad);
                    else
                    {
                        await process.WaitForExitAsync(_lifetime.Token);
                        if (!button.IsDisposed)
                            Feedback(process.ExitCode == 0 ? $"Added to {label}" : $"{label} setup failed",
                                process.ExitCode == 0 ? Theme.Good : Theme.Bad);
                    }
                }
                catch (Win32Exception)
                {
                    if (!button.IsDisposed) Feedback($"{label} setup failed", Theme.Bad);
                }
                finally { if (!button.IsDisposed) button.Enabled = true; }
            });
            return button;
        }
    }

    private Control DiagnosticsSettings()
    {
        var body = Column();
        var readiness = Readiness();
        var build = _computer.IsDemo && (!_demoFirstRun || _demoDataReady) ? 3141592 : _setup.SdeBuild;
        if (build is not null) readiness.Controls.Add(Caption($"Build {build}"));
        readiness.Controls.Add(Row(Action("Update", () =>
        {
            if (_computer.IsDemo) return;
            using var dialog = new ProgressDialog("Static data", _setup.UpdateAllAsync, () => _setup.Progress);
            dialog.ShowDialog(this);
            ShowSetting("Diagnostics");
        }), Action("Data folder", () => Open(Path.GetDirectoryName(_computer.AlertLogPath)!))));

        body.Controls.Add(readiness);
        var logs = Column(card: true);
        logs.Controls.Add(Section("Logs"));
        logs.Controls.Add(Row(Action("EVE logs", () => Open(_logs.Root)),
            Action("Alerts", () => Open(_computer.AlertLogPath)),
            Action("App log", () => Open(Path.Combine(Path.GetDirectoryName(_computer.AlertLogPath)!, "app.log")))));
        body.Controls.Add(logs);

        var lead = Column(card: true);
        lead.Controls.Add(Section("Gate warning lead time"));
        var summary = _computer.IsDemo ? new WarningLeadTime.Summary(9, 12)
            : _computer.Feature<RouteFeature>()?.LeadTimeSummary();
        var count = summary switch
        {
            { Available: true, Matched: > 0 } => $"{summary.Before / (double)summary.Matched:P0} · {summary.Before}/{summary.Matched} matched",
            { Available: true } => "No matched arrivals",
            _ => "Unavailable"
        };
        lead.Controls.Add(Row(Field("Before logged jump", 132), Field(count, 190)));
        lead.Controls.Add(Toggle("Record locally", _computer.IsDemo || _computer.Config.WarningLeadTime,
            value => Set(c => c.WarningLeadTime = value)));
        body.Controls.Add(lead);

        var connection = Column(card: true);
        connection.Controls.Add(Section("Phone connection"));
        if (_web.Problem is { } problem) connection.Controls.Add(Caption(problem, color: Theme.Warn));
        var port = new NumericUpDown
        {
            AccessibleName = "Phone port", Minimum = 1024, Maximum = 65535, Value = _computer.Config.WebUiPort,
            Width = 85, Margin = new Padding(0, 9, 8, 4)
        };
        connection.Controls.Add(Row(Field("Port"), port, Action("Save", () =>
        {
            if (Set(c => c.WebUiPort = (int)port.Value)) Feedback("Port saved");
        })));
        if (_web.CurrentListener is { } listener)
            foreach (var (url, kind) in listener.PhoneAddresses)
                connection.Controls.Add(Row(Field(kind), Caption(url)));
        body.Controls.Add(connection);

        if (!_computer.IsDemo)
        {
            var modules = ModuleLoader.Scan();
            if (modules.Count > 0)
            {
                var local = Column(card: true);
                local.Controls.Add(Section("Local modules"));
                local.Controls.Add(Toggle("Enable on restart", _computer.Config.OptionalModules, value => Set(c => c.OptionalModules = value)));
                foreach (var module in modules)
                {
                    var approved = _computer.Config.ApprovedModules.TryGetValue(module.Name, out var hash)
                        && string.Equals(hash, module.Sha256, StringComparison.OrdinalIgnoreCase);
                    local.Controls.Add(Row(Caption(module.Name, 350, Theme.Text), Action(approved ? "Revoke" : "Approve", () =>
                    {
                        if (!approved && MessageBox.Show(this,
                            $"Runs with your Windows permissions.\n\nSHA-256: {module.Sha256}", $"Approve {module.Name}?",
                            MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                        if (!Set(c =>
                        {
                            if (approved) c.ApprovedModules.Remove(module.Name);
                            else c.ApprovedModules[module.Name] = module.Sha256;
                        })) return;
                        ShowSetting("Diagnostics");
                        Feedback("Restart to apply");
                    })));
                }
                body.Controls.Add(local);
            }
        }

        var system = Column(card: true);
        system.Controls.Add(Toggle("Start with Windows", !_computer.IsDemo && Autostart.Enabled, value =>
        {
            if (!_computer.IsDemo) Autostart.Enabled = value;
            return true;
        }));
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        system.Controls.Add(Row(Field($"Version {version}"), Action("Report a problem", () => Open(TrayApp.RepoUrl + "/issues"))));
        body.Controls.Add(system);
        return body;
    }

    internal static (string Label, string Target)? AlertActionFor(Alert alert)
    {
        if (alert.Kind == "kill" && Uri.TryCreate(alert.Url, UriKind.Absolute, out var kill)
            && kill.Scheme == Uri.UriSchemeHttps && kill.Host == "zkillboard.com")
            return ("Open kill", kill.AbsoluteUri);
        return null;
    }

    private void LaunchDashboard(Uri address)
    {
        if (!Launch(address.AbsoluteUri)) Feedback("Could not open dashboard", Theme.Bad);
    }
}
