#if !WINDOWS
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class VoiceOutput : IDisposable
{
    private static readonly object Gate = new();
    private static long _generation;
    private static Process? _active;
    private readonly ILogger _logger;

    public VoiceOutput(ILogger logger, string? clipFolder = null) => _logger = logger;

    public static long Generation { get { lock (Gate) return _generation; } }

    public void Prepare(CancellationToken stop = default) { }

    public bool Speak(string text, double volume, long? generation = null)
    {
        // Pass one literal argument after the option terminator. Escape say's embedded command delimiter.
        var level = Math.Clamp(volume, 0, 1).ToString("0.###", CultureInfo.InvariantCulture);
        var start = new ProcessStartInfo("/usr/bin/say") { UseShellExecute = false };
        start.ArgumentList.Add("--");
        start.ArgumentList.Add($"[[volm {level}]] {text.Replace("[[", "［［", StringComparison.Ordinal)}");
        using var child = new Process { StartInfo = start };
        long expected;
        lock (Gate)
        {
            expected = generation ?? _generation;
            if (expected != _generation) return false;
            if (volume <= 0) return true;
            child.Start();
            _active = child;
        }

        try
        {
            child.WaitForExit();
            lock (Gate)
                if (expected != _generation) return false;
            if (child.ExitCode != 0) _logger.LogWarning("macOS speech exited with code {Code}", child.ExitCode);
            return true;
        }
        finally
        {
            lock (Gate)
                if (ReferenceEquals(_active, child)) _active = null;
        }
    }

    public static void Stop()
    {
        lock (Gate)
        {
            _generation++;
            _active?.Kill();
        }
    }

    public void Dispose() => Stop();
}
#endif
