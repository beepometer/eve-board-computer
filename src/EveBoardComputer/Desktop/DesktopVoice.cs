using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Desktop;

internal interface IVoiceCommands : IDisposable
{
    void Rebind();
}

internal sealed class DesktopVoice(Func<IVoiceCommands>? create, ILogger log) : IDisposable
{
    private IVoiceCommands? _active;
    private bool _ignored;

    internal void Update(bool enabled)
    {
        if (!enabled)
        {
            _active?.Dispose();
            _active = null;
            _ignored = false;
        }
        else if (_active is not null) _active.Rebind();
        else if (create is not null) _active = create();
        else if (!_ignored)
        {
            _ignored = true;
            log.LogWarning("VoiceCommands ignored on this platform");
        }
    }

    public void Dispose() => Update(false);
}
