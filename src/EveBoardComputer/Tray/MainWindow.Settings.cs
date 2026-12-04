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
    private bool _demoLan;
    private static readonly DateTime DemoPhoneLastSeen = DateTime.UtcNow;
    private bool _editPush;
    private bool _demoPaired;
    private bool _demoPhoneUnavailable;
    private TailscaleServe.State _demoServe;
    private bool _demoSubscribed;
    private HashSet<string> _devicesAtPin = [];
    private ModuleLoader.Found[] _demoModules = [];

    internal void ShowModulesDemo()
    {
        _demoModules = [new("Example", "", "example"), new("Sample", "", "sample")];
        _computer.Settings.Freeze(new ComputerConfig { ApprovedModules = { ["Sample"] = "sample" } });
        ShowSetting("Diagnostics");
        _demoModules = [];
    }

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
            AssistantSection => AssistantSettings(),
            "Diagnostics" => DiagnosticsSettings(),
            _ => throw new ArgumentOutOfRangeException(nameof(_setting))
        });
        return page;
    }

    private Control CharactersSettings()
    {
        var card = Column(card: true);
        var logins = _computer.IsDemo ? null : _roster.Current;
        var characters = _computer.IsDemo ? TradingDemoRoster() : logins?.Characters ?? [];
        if (_computer.IsDemo && characters.Count > 0)
            characters = [.. characters, new StoredCharacter(3, "Demo Scout", "", SsoOptions.DefaultScopes.ToList(), DateTimeOffset.UtcNow)];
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
            trading.MinimumSize = new Size(105, 0);
            trading.AccessibleName = $"Trading alt · {pilot.Name}";
            var orderAccess = Action("Order access", async () =>
            {
                if (!await GrantAsync(pilot, TradingOrderService.OrdersScope)) return;
                if (!active) Set(c => c.TradingAlts.Add(pilot.CharacterId));
                ShowSetting("Characters");
            });
            var orderScope = pilot.Scopes.Contains(TradingOrderService.OrdersScope);
            Control tradingAccess = orderScope ? trading : orderAccess;
            if (!orderScope && enrolled)
            {
                tradingAccess = Column().Also(panel =>
                {
                    panel.Margin = Padding.Empty;
                    panel.Controls.AddRange([trading, orderAccess]);
                });
            }
            var access = Action("Data access", async () =>
            {
                if (await GrantAsync(pilot, SsoOptions.DefaultReadScopes.ToArray())) ShowSetting("Characters");
            });
            access.Enabled = !SsoOptions.DefaultReadScopes.All(pilot.Scopes.Contains);
            card.Controls.Add(Row(name, follow, tradingAccess, access, Action("Remove", async () =>
            {
                if (_computer.IsDemo) return;
                if (MessageBox.Show(this, $"Remove {pilot.Name} from this PC?", "Remove character",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                await RemoveCharacterAsync(pilot);
            })));
        }
        foreach (var pilot in _roster.PendingSettingsCleanup.Values.Where(pilot => characters.All(c => c.CharacterId != pilot.CharacterId)))
        {
            card.Controls.Add(Row(Field(pilot.Name, 170), Action("Retry cleanup", () =>
            {
                if (!CleanupRemovedCharacter(pilot)) return;
                _computer.Feature<PositionFeature>()?.CheckOnlineSoon();
                ShowSetting("Characters");
            })));
        }
        card.Controls.Add(Action(characters.Count == 0 ? "Connect EVE" : "Add character", LoginAsync, primary: true));
        var source = new ComboBox { AccessibleName = "Contract source", DropDownStyle = ComboBoxStyle.DropDownList, Width = 108 };
        source.Items.AddRange(["EVE Ref", "ESI"]);
        source.SelectedIndex = _computer.Config.ContractSource == ContractSource.Esi ? 1 : 0;
        source.SelectionChangeCommitted += (_, _) =>
        {
            if (!Set(c => c.ContractSource = source.SelectedIndex == 1 ? ContractSource.Esi : ContractSource.EveRef))
                source.SelectedIndex = _computer.Config.ContractSource == ContractSource.Esi ? 1 : 0;
        };
        card.Controls.Add(Row(Field("Contract source", 170), source));
        if (AbyssEnabled)
            card.Controls.Add(Toggle("Record Abyss HUD (alpha)", _computer.Config.AbyssHudSampling,
                enabled => Set(c => c.AbyssHudSampling = enabled)));
        return card;
    }

    internal async Task RemoveCharacterAsync(StoredCharacter pilot)
    {
        await Task.Run(() => _sso.Logout(pilot.CharacterId));
        if (!CleanupRemovedCharacter(pilot))
            _roster.PendingSettingsCleanup[pilot.CharacterId] = pilot;
        await _roster.RefreshAsync(force: true);
        if (IsDisposed) return;
        _computer.Feature<PositionFeature>()?.CheckOnlineSoon();
        _routeResult = null;
        _routeOrigin = null;
        if (_page == "Settings" && _setting == "Characters") ShowSetting("Characters");
    }

    private bool CleanupRemovedCharacter(StoredCharacter pilot)
    {
        if (!Set(c =>
        {
            if (string.Equals(c.Character, pilot.Name, StringComparison.OrdinalIgnoreCase)) c.Character = null;
            c.TradingAlts.Remove(pilot.CharacterId);
        })) return false;
        _roster.PendingSettingsCleanup.Remove(pilot.CharacterId);
        return true;
    }

    internal void PairPhone()
    {
        if (_pin is { } pin && !WebUiAccess.IsCurrentPin(pin)) _pin = null;
        _pairing = _computer.Config.WebUi || Set(c => c.WebUi = true);
        ShowSetting("Phone");
        if (!_pairing) Feedback("Open the active instance", Theme.Bad);
    }

    internal void ShowPairingDemo(bool paired, bool unavailable = false, TailscaleServe.State serve = TailscaleServe.State.Serving)
    {
        _demoLan = false;
        _demoServe = serve;
        _demoPaired = paired;
        _demoPhoneUnavailable = unavailable;
        _pairing = !paired;
        _pin = paired ? null : "0427";
        ShowSetting("Phone");
    }

    internal void ShowPairingNetworkDemo()
    {
        _demoLan = true;
        ShowSetting("Phone");
    }

    internal void ShowPhoneAlertsSetupDemo(bool editing = true, bool subscribed = true)
    {
        _demoSubscribed = subscribed;
        _editPush = editing;
        ShowSetting("Alerts");
    }

    private Control DevicesSettings()
    {
        var body = Column();
        var content = Column();
        body.Controls.Add(content);

        string? previous = null;
        var ages = new Dictionary<string, Label>();
        RefreshDevices();
        _refreshPage = RefreshDevices;
        return body;

        void RefreshDevices()
        {
            var enabled = _computer.Config.WebUi || _computer.IsDemo && (_pairing || _demoPaired);
            var active = _computer.Summary.Active;
            var tailscale = _computer.IsDemo ? !_demoLan : _computer.Config.WebUiTailscale;
            var listener = _computer.IsDemo
                ? _demoPhoneUnavailable ? null : new WebUiServer.Listener(8790, DemoNetworks)
                : _web.CurrentListener;
            var serve = tailscale && listener is not null && enabled
                ? _computer.IsDemo ? new TailscaleServe("board.demo.ts.net", _demoServe) : listener.Serve : null;
            var phones = listener?.PhoneAddresses.Where(a => WebUiServer.InScope(a.Kind, tailscale)).ToArray() ?? [];
            if (_computer.IsDemo && serve?.Origin is { } origin) phones = [(origin, "Tailscale")];
            var problem = _computer.IsDemo ? _demoPhoneUnavailable ? "Port unavailable" : null : _web.Problem;
            var devices = _computer.IsDemo
                ? _demoPaired ? new List<WebUiAccess.Session> { new("", "Demo phone", DemoPhoneLastSeen, DemoPhoneLastSeen) } : []
                : WebUiAccess.Sessions();
            if (_pairing && _pin is null && enabled && listener is not null)
                IssuePin();

            var pinValid = _pin is { } pin && (_computer.IsDemo || WebUiAccess.IsCurrentPin(pin));
            if (_pairing && _pin is not null && !pinValid && devices.Any(device => !_devicesAtPin.Contains(device.Hash)))
            {
                _pairing = false;
                _pin = null;
            }
            foreach (var device in devices)
                if (ages.TryGetValue(device.Hash, out var age))
                    age.Text = LastSeen(device.LastSeen, _computer.UtcNow);
            var signature = $"{enabled}:{active}:{tailscale}:{listener?.Port}:{string.Join(' ', phones.Select(a => a.Url))}:{problem}:{serve}:{pinValid}:{_pin}:" +
                string.Join(' ', devices.Select(d => d.Hash));
            if (signature == previous) return;
            previous = signature;
            ages.Clear();
            content.SuspendLayout();
            foreach (Control old in content.Controls.Cast<Control>().ToArray()) old.Dispose();

            var pairing = Column(card: true);
            content.Controls.Add(pairing);
            var (status, healthy) = PhoneSharingStatus(enabled, active, phones.Length > 0, problem ?? (listener is not null ? "No phone network" : null));
            pairing.Controls.Add(Row(
                Field(status, 130).Also(l => l.ForeColor = healthy ? Theme.Good : enabled ? Theme.Warn : Theme.Dim),
                Action("LAN", () => SelectScope(false), primary: !tailscale),
                Action("Tailscale", () => SelectScope(true), primary: tailscale)));
            if (status == "Unavailable" || enabled && problem is not null)
                pairing.Controls.Add(Action("Diagnostics", () => ShowSetting("Diagnostics")));

            if (serve?.Status == TailscaleServe.State.CertificatesOff)
                pairing.Controls.Add(Row(Field("HTTPS certificates off", 136), Action("DNS settings", () =>
                    Open("https://login.tailscale.com/admin/dns"))));
            else if (serve?.Status == TailscaleServe.State.Available)
                pairing.Controls.Add(Action("Enable HTTPS", async () =>
                {
                    if (!await _web.EnableHttpsAsync(_lifetime.Token)) Feedback("Could not enable HTTPS", Theme.Bad);
                }));
            else if (serve?.Status == TailscaleServe.State.PortInUse)
                pairing.Controls.Add(Caption("HTTPS port in use"));
            else if (serve?.Status == TailscaleServe.State.Unavailable)
                pairing.Controls.Add(Caption("HTTPS unavailable"));
            else if (!_pairing && serve?.Origin is { } address)
                pairing.Controls.Add(Caption(address));

            if (!_pairing)
                pairing.Controls.Add(Action("Pair phone", PairPhone, primary: true));
            else if (listener is not null)
            {
                if (!pinValid)
                    pairing.Controls.Add(Action("New PIN", NewPin, primary: true));
                else
                {
                    var secret = _computer.IsDemo ? new string('a', 43) : WebUiAccess.QrSecret(_pin!);
                    if (secret is not null)
                    {
                        var (here, phone) = PairingLinks(listener.Port, secret, phones);
                        if (phone.FirstOrDefault() is { Url: not null } link)
                            pairing.Controls.Add(Row(PairingQr(link.Url, link.Label), PairingDetails(link.Url)));
                        else
                            pairing.Controls.Add(Row(Field($"PIN  {_pin}", 96), Action("Open on this PC", () => LaunchDashboard(here))));
                    }
                }
            }

            if (devices.Count != 0)
            {
                var paired = Column(card: true);
                paired.Controls.Add(Section("Paired devices"));
                foreach (var device in devices.OrderByDescending(x => x.LastSeen))
                {
                    var deviceInfo = Column();
                    deviceInfo.Controls.Add(Caption(device.Device, 300, Theme.Text));
                    var age = Caption(LastSeen(device.LastSeen, _computer.UtcNow), 300);
                    ages.Add(device.Hash, age);
                    deviceInfo.Controls.Add(age);
                    paired.Controls.Add(Row(deviceInfo, Action("Revoke", () =>
                    {
                        if (!_computer.IsDemo) WebUiAccess.SignOut(device.Hash);
                        RefreshDevices();
                    }).Also(b => b.Enabled = _computer.Summary.Active)));
                }
                content.Controls.Add(paired);
            }

            if (enabled)
                content.Controls.Add(Action("Stop sharing & revoke", () =>
                {
                    if (!_computer.IsDemo)
                    {
                        if (!_computer.Summary.Active)
                        {
                            Feedback("Open the active instance", Theme.Bad);
                            return;
                        }
                        try { WebUiAccess.SignOutAll(); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            Feedback("Sessions could not be revoked", Theme.Bad);
                            return;
                        }
                    }
                    if (!Set(c => c.WebUi = false)) return;
                    _pairing = false;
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

            void SelectScope(bool useTailscale)
            {
                if (_computer.IsDemo) _demoLan = !useTailscale;
                else if (!Set(c => c.WebUiTailscale = useTailscale)) return;
                ShowSetting("Phone");
            }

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

    internal static string LastSeen(DateTime lastSeen, DateTime now) => $"Last seen · {EveTime.Age(lastSeen, now)}";

    internal static (string Text, bool Ready) PhoneSharingStatus(bool enabled, bool active, bool bound, string? problem)
        => !enabled ? ("Sharing off", false)
            : !active ? ("Unavailable", false)
            : bound ? ("Sharing on", true)
            : problem is not null ? ("Unavailable", false)
            : ("Starting…", false);

    internal static (Uri Here, (string Url, string Label)[] Phone) PairingLinks(int port, string secret, IReadOnlyList<(string Url, string Kind)> addresses)
    {
        var fragment = $"pair={secret}";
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
        phone.Controls.Add(Section("Phone push"));
        var roster = Column();
        phone.Controls.Add(roster);
        string[]? previousPhones = null;
        void RefreshPhones()
        {
            var phones = SubscribedPhones();
            if (previousPhones?.SequenceEqual(phones) == true) return;
            previousPhones = phones;
            foreach (Control old in roster.Controls.Cast<Control>().ToArray()) old.Dispose();
            foreach (var device in phones) roster.Controls.Add(Caption(device, color: Theme.Good));
            roster.Visible = phones.Length > 0;
        }
        RefreshPhones();
        _refreshPage += RefreshPhones;
        if (!_editPush)
        {
            if (config.PushUrl is { } saved)
                phone.Controls.Add(Caption(Ambient.IsPushUrl(saved) ? new Uri(saved).Host : "Invalid URL", color: Theme.Dim));
            phone.Controls.Add(PushChoices(config.PushEvents, (flag, value) =>
                Set(c => c.PushEvents = Select(c.PushEvents, flag, value))));
            var edit = Action(config.PushUrl is null ? "Add ntfy" : "Edit ntfy", () =>
            {
                _editPush = true;
                ShowSetting("Alerts");
            });
            var actions = new List<Button> { edit };
            if (config.PushUrl is not null) actions.Add(Action("Disable ntfy", () =>
            {
                if (Set(c => c.PushUrl = null)) ShowSetting("Alerts");
            }));
            phone.Controls.Add(PushTest(() => config.PushUrl ?? "", null, actions.ToArray()));
        }
        else
        {
            var url = Input("HTTPS topic URL", config.PushUrl ?? (_computer.IsDemo ? "https://ntfy.sh/demo" : null), 342);
            var selected = config.PushEvents;
            var save = Action("Save", () =>
            {
                if (Ambient.IsPushUrl(url.Text.Trim()) && Set(c =>
                {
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
            var voice = SpeechVoicePicker(() => _computer.Config.SpeechVoice,
                selected => !_updating && Set(c => c.SpeechVoice = selected));
            speech.Controls.Add(Row(Field("Voice"), voice));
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
            return Row(Choice("Deadlines", AwayAlerts.Deadlines), Choice("Gate danger", AwayAlerts.Gate), Choice("Autopilot", AwayAlerts.Autopilot), Choice("Player tackle", AwayAlerts.Tackle));

            CheckBox Choice(string label, AwayAlerts flag) => Toggle(label, selected.HasFlag(flag), value => change(flag, value))
                .Also(box => box.Margin = new Padding(0, 6, 14, 4));
        }

        static AwayAlerts Select(AwayAlerts selected, AwayAlerts flag, bool value) => value ? selected | flag : selected & ~flag;
    }

    internal static ComboBox SpeechVoicePicker(Func<string> activeVoice, Func<string, bool> save)
    {
        var voice = new ComboBox
        {
            AccessibleName = "Voice", DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 108, Margin = new Padding(0, 6, 8, 4)
        };
        voice.Items.AddRange([KokoroVoice.George.Name, KokoroVoice.Nicole.Name, KokoroVoice.System]);
        voice.SelectedItem = activeVoice();
        voice.SelectionChangeCommitted += (_, _) =>
        {
            if (voice.SelectedItem is string selected && !save(selected))
                voice.SelectedItem = activeVoice();
        };
        return voice;
    }

    private string[] SubscribedPhones() => _computer.IsDemo ? _demoSubscribed ? ["Android · Chrome"] : []
        : _computer.Config is { WebUi: true, WebUiTailscale: true }
            ? WebUiAccess.Sessions().Where(s => s.Push is not null).Select(s => s.Device).ToArray() : [];

    private Control PushTest(Func<string> destination, TextBox? url, params Button[] actions)
    {
        var payload = PushPayload.Test;
        var send = ActionButton("Send test", primary: true);
        var sending = false;
        BindAction(send, async () =>
        {
            if (_computer.IsDemo || sending) return;
            sending = true;
            UpdateDestination();
            try
            {
                var results = await _computer.Ambient.DeliverAsync(_computer.Settings, destination(), payload,
                    AwayAlerts.None, null, TimeSpan.FromMinutes(2), _lifetime.Token);
                var sent = results.Length > 0 && results.All(ok => ok);
                if (!send.IsDisposed) Feedback(sent ? "Test sent" : "Delivery failed", sent ? Theme.Good : Theme.Bad);
            }
            finally
            {
                sending = false;
                if (!send.IsDisposed) UpdateDestination();
            }
        });
        void UpdateDestination() => send.Enabled = !sending && (Ambient.IsPushUrl(destination()) || SubscribedPhones().Length > 0);
        _refreshPage += UpdateDestination;
        if (url is not null) url.TextChanged += (_, _) => UpdateDestination();
        UpdateDestination();

        return Row([.. actions, send]);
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
        }), Action("Data folder", () => Open(_computer.DataFolder))));

        body.Controls.Add(readiness);
        body.Controls.Add(KillfeedDiagnostics());
        var logs = Column(card: true);
        logs.Controls.Add(Section("Logs"));
        logs.Controls.Add(Row(Action("EVE logs", () => Open(_logs.Root)),
            Action("Alerts", () => Open(_computer.Journal.Path!)),
            Action("App log", () => Open(Path.Combine(DataPaths.Root, "app.log")))));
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

        IReadOnlyList<ModuleLoader.Found> modules = _computer.IsDemo ? _demoModules : ModuleLoader.Scan();
        if (modules.Count > 0)
        {
            var card = Column(card: true);
            card.Controls.Add(Section("Modules"));
            card.Controls.Add(Toggle("Enable on restart", _computer.Config.OptionalModules, value => Set(c => c.OptionalModules = value)));
            foreach (var module in modules)
            {
                var approved = _computer.Config.ApprovedModules.TryGetValue(module.Name, out var hash)
                    && string.Equals(hash, module.Sha256, StringComparison.OrdinalIgnoreCase);
                card.Controls.Add(Row(Caption(module.Name, 350, Theme.Text), Action(approved ? "Revoke" : "Approve", () =>
                {
                    if (!Set(c =>
                    {
                        if (approved) c.ApprovedModules.Remove(module.Name);
                        else c.ApprovedModules[module.Name] = module.Sha256;
                    })) return;
                    ShowSetting("Diagnostics");
                    Feedback("Restart to apply");
                })));
            }
            body.Controls.Add(card);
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
