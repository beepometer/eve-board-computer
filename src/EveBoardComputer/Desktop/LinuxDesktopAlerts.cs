using System.Security;
using System.Threading.Channels;
using EveBoardComputer.Setup;
using Tmds.DBus.Protocol;

namespace EveBoardComputer.Desktop;

internal sealed class LinuxDesktopAlerts : IDesktopAlerts
{
    private const string Service = "org.freedesktop.Notifications", Path = "/org/freedesktop/Notifications";

    public async Task ShowAsync(BoardNotice notice, Action invoke, CancellationToken stop)
    {
        uint id = 0;
        using var bus = new DBusConnection(DBusAddress.Session ?? throw new IOException("No session bus"));
        await bus.ConnectAsync().AsTask().WaitAsync(stop);
        var capabilities = await bus.CallMethodAsync(Message("GetCapabilities"),
            static (m, _) => m.GetBodyReader().ReadArrayOfString()).WaitAsync(stop);
        if (notice.Button is not null && !capabilities.Contains("actions"))
            throw new InvalidOperationException("Notification actions unavailable");

        // Queue signals before Notify replies. A fast daemon can send the action immediately.
        var signals = Channel.CreateUnbounded<(uint Id, string? Action)>();
        using var actions = await bus.AddMatchAsync(Rule("ActionInvoked"), static (m, _) =>
        {
            var r = m.GetBodyReader();
            return (r.ReadUInt32(), (string?)r.ReadString());
        }, Received);
        using var closures = await bus.AddMatchAsync(Rule("NotificationClosed"),
            static (m, _) => (m.GetBodyReader().ReadUInt32(), (string?)null), Received);
        id = await bus.CallMethodAsync(Message("Notify"), static (m, _) => m.GetBodyReader().ReadUInt32()).WaitAsync(stop);
        try
        {
            await foreach (var signal in signals.Reader.ReadAllAsync(stop))
            {
                if (signal.Id != id) continue;
                if (signal.Action == "board-action" && notice.Button is not null) invoke();
                if (signal.Action is null or "board-action") return;
            }
        }
        finally
        {
            try { await bus.CallMethodAsync(Message("CloseNotification")).WaitAsync(TimeSpan.FromSeconds(1)); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { /* May already be dismissed. */ }
        }

        static MatchRule Rule(string member) => new() { Type = MessageType.Signal, Sender = Service,
            Path = Path, Interface = Service, Member = member };

        void Received(Notification<(uint, string?)> signal)
        {
            if (signal.HasValue) signals.Writer.TryWrite(signal.Value);
            else if (signal.IsCompletion) signals.Writer.TryComplete(signal.Exception);
        }

        MessageBuffer Message(string member)
        {
            using var w = bus.GetMessageWriter();
            w.WriteMethodCallHeader(destination: Service, path: Path, @interface: Service, member: member,
                signature: member switch { "Notify" => "susssasa{sv}i", "CloseNotification" => "u", _ => null });
            if (member == "CloseNotification") w.WriteUInt32(id);
            if (member == "Notify")
            {
                w.WriteString("EVE Board Computer");
                w.WriteUInt32(0);
                w.WriteString("");
                w.WriteString(notice.Title);
                w.WriteString(SecurityElement.Escape(notice.NativeBody) ?? "");
                w.WriteArray(notice.Button is { } label ? new[] { "board-action", label } : Array.Empty<string>());
                var hints = w.WriteDictionaryStart();
                w.WriteDictionaryEntryStart();
                w.WriteString("desktop-entry");
                w.WriteVariantString(BoardIdentity.Id);
                w.WriteDictionaryEnd(hints);
                var lifetime = notice.Route?.Expires is { } expiry ? expiry - DateTime.UtcNow
                    : TimeSpan.FromSeconds(notice.Route is null ? 5 : 15);
                w.WriteInt32((int)Math.Clamp(lifetime.TotalMilliseconds, 1, int.MaxValue));
            }
            return w.CreateMessage();
        }
    }
}
