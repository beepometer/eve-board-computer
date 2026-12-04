#if !WINDOWS
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class VoiceOutput
{
    private static readonly object Gate = new();
    private static long _generation;
    private static Process? _active;

    public static long Generation { get { lock (Gate) return _generation; } }

    private bool SpeakSystem(string text, double volume, long generation)
    {
        // Pass one literal argument after the option terminator. Escape say's embedded command delimiter.
        var level = Math.Clamp(volume, 0, 1).ToString("0.###", CultureInfo.InvariantCulture);
        if (SpeechPlayers.Current.SystemVoice is not { } player) return false;
        var start = new ProcessStartInfo(player) { UseShellExecute = false };
        if (OperatingSystem.IsLinux())
        {
            start.ArgumentList.Add("-a");
            start.ArgumentList.Add(Math.Round(Math.Clamp(volume, 0, 1) * 100).ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--");
            start.ArgumentList.Add(text);
            return RunPlayer(start, generation);
        }
        start.ArgumentList.Add("--");
        start.ArgumentList.Add($"[[volm {level}]] {text.Replace("[[", "［［", StringComparison.Ordinal)}");
        return RunPlayer(start, generation);
    }

    private bool PlayPcm(short[] pcm, long generation)
    {
        if (SpeechPlayers.Current.Pcm is not { } player) return false;
        var path = Path.Combine(Path.GetTempPath(), $"eve-board-voice-{Guid.NewGuid():N}.wav");
        try
        {
            File.WriteAllBytes(path, Wav(pcm));
            var start = new ProcessStartInfo(player) { UseShellExecute = false };
            start.ArgumentList.Add(path);
            return RunPlayer(start, generation);
        }
        finally
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not remove temporary voice clip");
            }
        }
    }

    private bool RunPlayer(ProcessStartInfo start, long generation)
    {
        using var child = new Process { StartInfo = start };
        lock (Gate)
        {
            if (generation != _generation) return false;
            child.Start();
            _active = child;
        }

        try
        {
            child.WaitForExit();
            lock (Gate)
                if (generation != _generation) return false;
            if (child.ExitCode != 0) _logger.LogWarning("Speech player exited with code {Code}", child.ExitCode);
            return child.ExitCode == 0;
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
            if (_active is { HasExited: false } child)
            {
                try { child.Kill(); }
                catch (InvalidOperationException) { /* Exited after the check. */ }
            }
        }
    }

    private static void DisposeSystem() { }
}
#endif
