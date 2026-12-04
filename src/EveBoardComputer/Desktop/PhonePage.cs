using EveBoardComputer.Computer;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using EveBoardComputer.WebUi;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed record PhoneProjection(string Status, bool Available, string? Address, string? Pin, string? PairUrl, Uri? LocalUrl)
{
    internal static PhoneProjection Build(bool enabled, bool active, bool bound, string? problem, string? address, string? pin, string? secret, int? port = null)
    {
        var ready = enabled && active && bound && address is not null;
        var status = !enabled ? "Sharing off" : !active ? "Unavailable" : ready ? "Sharing on"
            : problem is not null || bound ? "Unavailable" : "Starting…";
        return new(status, ready, address, pin, ready && secret is not null ? $"{address!.TrimEnd('/')}/#pair={secret}" : null,
            enabled && active && bound && address is null && secret is not null && port is { } localPort
                ? new UriBuilder("http", "localhost", localPort) { Fragment = $"pair={secret}" }.Uri : null);
    }
}

internal sealed class PhonePage(BoardData data, Window window, Action<Func<Task>> run, CancellationToken stop, Action diagnostics) : IDisposable
{
    internal StackPanel View { get; } = Page();
    private readonly WebUiServer _web = data.Get<WebUiServer>();
    private string? _pin;
    private HashSet<string> _devicesAtPin = [];
    private bool _pending, _demoLan = data.Sample == "settings-phone-lan";
    private Bitmap? _bitmap;
    private readonly Dictionary<string, TextBlock> _ages = [];
    private readonly DateTime _demoLastSeen = data.Now;
    private (PhoneProjection State, bool Scope, bool Pending, TailscaleServe.State? Serve, string Devices)? _previous;

    internal void StartPairing()
    {
        if (_pending || data.Demo) return;
        run(async () =>
        {
            _pending = true;
            try
            {
                if (!data.Computer.Summary.Active) throw new InvalidOperationException("Open the active instance");
                Refresh();
                _devicesAtPin = WebUiAccess.Sessions().Select(device => device.Hash).ToHashSet();
                var result = await _web.PairPhoneAsync(stop);
                if (stop.IsCancellationRequested) WebUiAccess.CancelPin(result.Pin);
                else _pin = result.Pin;
            }
            finally { _pending = false; if (!stop.IsCancellationRequested) Refresh(); }
        });
    }

    internal void Refresh()
    {
        var demo = data.Demo;
        var sample = data.Sample;
        bool paired = sample is "settings-phone-paired" or "settings-phone-unavailable";
        var pairingDemo = sample is "settings-phone-local" or "settings-phone-pairing" or "settings-phone-lan" || sample?.StartsWith("settings-phone-https-") == true;
        var enabled = demo ? pairingDemo || paired : data.Computer.Config.WebUi;
        var tailscale = demo ? !_demoLan : data.Computer.Config.WebUiTailscale;
        var listener = demo ? null : _web.CurrentListener;
        var bound = demo ? sample != "settings-phone-unavailable" : listener is not null;
        var serve = demo ? sample switch
        {
            "settings-phone-https-available" => TailscaleServe.State.Available,
            "settings-phone-https-unavailable" => TailscaleServe.State.Unavailable,
            "settings-phone-https-portinuse" => TailscaleServe.State.PortInUse,
            "settings-phone-https-certificatesoff" => TailscaleServe.State.CertificatesOff,
            _ => TailscaleServe.State.Serving
        } : listener?.Serve?.Status;
        if (!bound || !tailscale || !enabled || sample == "settings-phone-local") serve = null;
        var networks = demo ? BoardSample.Networks : listener?.PhoneAddresses ?? [];
        var address = sample == "settings-phone-local" ? null : demo && bound && serve == TailscaleServe.State.Serving ? $"https://{BoardSample.PhoneHost}"
            : !bound ? null : networks.FirstOrDefault(a => WebUiServer.InScope(a.Kind, tailscale)).Url;
        var pin = demo ? pairingDemo ? BoardSample.PairPin : null : _pin is not null && WebUiAccess.IsCurrentPin(_pin) ? _pin : null;
        List<WebUiAccess.Session> devices = demo ? paired ? [new("", "Demo phone", _demoLastSeen, _demoLastSeen)] : [] : WebUiAccess.Sessions();
        if (!demo && _pin is not null && pin is null && devices.Any(d => !_devicesAtPin.Contains(d.Hash))) _pin = null;
        var state = PhoneProjection.Build(enabled, data.Computer.Summary.Active, bound, demo && !bound ? "Port unavailable" : _web.Problem,
            address, pin, pin is null ? null : demo ? BoardSample.PairSecret : WebUiAccess.QrSecret(pin), demo ? 8790 : listener?.Port);
        foreach (var device in devices)
            if (_ages.TryGetValue(device.Hash, out var age)) age.Text = LastSeen(device, data.Now);
        var devicesKey = string.Join('|', devices.OrderByDescending(x => x.LastSeen).Select(x => $"{x.Hash}:{x.Device}"));
        if (_previous == (state, tailscale, _pending, serve, devicesKey)) return;
        _previous = (state, tailscale, _pending, serve, devicesKey);
        View.Children.Clear(); _bitmap?.Dispose(); _bitmap = null; _ages.Clear();
        var body = Column(Row(Field(state.Status, 130), BoardControls.Action("LAN", () => Scope(false), !tailscale),
            BoardControls.Action("Tailscale", () => Scope(true), tailscale)));
        ((TextBlock)((StackPanel)body.Children[0]).Children[0]).Foreground = state.Available ? Good : enabled ? Warn : Dim;
        body.Spacing = 6;
        body.Margin = new Thickness(0, 4, 0, 2);
        if (state.Status == "Unavailable" || !demo && enabled && _web.Problem is not null) body.Children.Add(BoardControls.Action("Diagnostics", diagnostics));
        if (serve == TailscaleServe.State.Available)
            body.Children.Add(BoardControls.Action("Enable HTTPS", () => run(async () =>
            {
                if (!demo && !await _web.EnableHttpsAsync(stop)) throw new InvalidOperationException("Could not enable HTTPS");
            })));
        else if (serve == TailscaleServe.State.CertificatesOff)
            body.Children.Add(Row(Field("HTTPS certificates off", 136), BoardControls.Action("DNS settings", () =>
                run(() => window.Launcher.LaunchUriAsync(new Uri("https://login.tailscale.com/admin/dns"))))));
        else if (serve == TailscaleServe.State.PortInUse) body.Children.Add(Caption("HTTPS port in use"));
        else if (serve == TailscaleServe.State.Unavailable) body.Children.Add(Caption("HTTPS unavailable"));
        else if (serve == TailscaleServe.State.Serving && state.Pin is null && state.Address is not null)
            body.Children.Add(Caption(state.Address));
        if (state.Pin is not null)
        {
            var details = Column(Label($"PIN   {state.Pin}", Title, Gold));
            if (state.PairUrl is not null)
            {
                using var stream = new MemoryStream(PairingCode.Png(state.PairUrl));
                _bitmap = new Bitmap(stream);
                var qr = new Image { Source = _bitmap, Width = _bitmap.PixelSize.Width, Height = _bitmap.PixelSize.Height };
                Avalonia.Automation.AutomationProperties.SetName(qr, $"{(tailscale ? "Tailscale" : "LAN")} pairing QR");
                details.Spacing = 4;
                details.Children.Add(Caption(state.Address!));
                details.Children.Add(Row(BoardControls.Action("Copy address", () => run(() => window.Clipboard!.SetTextAsync(state.Address))),
                    BoardControls.Action("New PIN", StartPairing)));
                var pair = Row(qr, details);
                pair.Spacing = 18; pair.Margin = new Thickness(0, 6, 0, 6);
                body.Children.Add(pair);
            }
            else
            {
                if (state.LocalUrl is { } local) details.Children.Add(BoardControls.Action("Open on this computer", () => run(async () =>
                {
                    if (!await window.Launcher.LaunchUriAsync(local)) throw new InvalidOperationException("Could not open dashboard");
                })));
                body.Children.Add(details);
            }
        }
        else body.Children.Add(BoardControls.Action(_pending ? "Starting…" : _pin is null ? "Pair phone" : "New PIN",
            _pending ? null : StartPairing, true));
        View.Children.Add(Card(body));
        if (devices.Count > 0)
        {
            var sessions = Column(Section("Paired devices"));
            foreach (var device in devices.OrderByDescending(s => s.LastSeen))
            {
                var age = Caption(LastSeen(device, data.Now));
                _ages.Add(device.Hash, age);
                var info = Column(Caption(device.Device, Ink), age);
                sessions.Children.Add(Row(info, BoardControls.Action("Revoke", !data.Computer.Summary.Active ? null : () => run(() =>
                {
                    if (!demo) WebUiAccess.SignOut(device.Hash);
                    Refresh();
                    return Task.CompletedTask;
                }))));
            }
            View.Children.Add(Card(sessions));
        }
        if (enabled) View.Children.Add(BoardControls.Action("Stop sharing & revoke", () => run(() =>
        {
            if (!data.Computer.Summary.Active) throw new InvalidOperationException("Open the active instance");
            if (!demo)
            {
                WebUiAccess.SignOutAll();
                data.Computer.Configure(c => c.WebUi = false);
                _pin = null;
                Refresh();
            }
            return Task.CompletedTask;
        })));
    }

    private static string LastSeen(WebUiAccess.Session device, DateTime now) => $"Last seen · {EveTime.Age(device.LastSeen, now)}";

    private void Scope(bool tailscale) => run(() =>
    {
        if (data.Demo) _demoLan = !tailscale;
        else data.Computer.Configure(c => c.WebUiTailscale = tailscale);
        Refresh();
        return Task.CompletedTask;
    });

    public void Dispose()
    {
        _bitmap?.Dispose();
        if (!data.Demo) WebUiAccess.CancelPin(_pin);
    }
}
