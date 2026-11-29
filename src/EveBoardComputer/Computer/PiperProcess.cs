using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

/// <summary>
/// One Piper process kept alive for a voice, so the 60 MB model loads once instead of per line.
/// Piper's <c>--output_dir</c> mode reads one line of text per utterance from stdin, writes a WAV file
/// into the folder and prints a line when it is done. If this program dies, the pipe closes and
/// Piper exits on end of input.
/// </summary>
internal sealed class PiperProcess : IDisposable
{
    private readonly string _exe;
    private readonly string _model;
    private readonly string _lengthScale;
    private readonly ILogger _logger;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"eve-computer-piper-{Environment.ProcessId}");
    private Process? _process;
    private string? _lastError;
    private int _failures;

    public PiperProcess(string exe, string model, string lengthScale, ILogger logger)
    {
        _exe = exe;
        _model = model;
        _lengthScale = lengthScale;
        _logger = logger;
    }

    /// <summary>Same voice and options: the running process can be reused.</summary>
    public bool Matches(string exe, string model, string lengthScale) => _exe == exe && _model == model && _lengthScale == lengthScale;

    /// <summary>Gave up after repeated failures (e.g. a voice this Piper build cannot load).</summary>
    public bool Broken => _failures >= 2;

    /// <summary>Speak one line into PCM; null on failure (the caller falls back to the Windows voice).</summary>
    public short[]? Synthesize(string text, int timeoutMs = 20_000)
    {
        if (Broken) return null;
        try
        {
            var p = EnsureStarted();
            Clean();
            // One utterance per line: no line breaks inside
            p.StandardInput.Write(text.ReplaceLineEndings(" ").Trim() + "\n");
            p.StandardInput.Flush();
            var done = p.StandardOutput.ReadLineAsync();
            if (!done.Wait(timeoutMs))
            {
                _logger.LogWarning("Piper timed out; using the Windows voice");
                Fail();
                return null;
            }
            if (done.Result is null)
            {
                _logger.LogWarning("Piper exited ({Error}); using the Windows voice", _lastError ?? "no message");
                Fail();
                return null;
            }
            var pcm = ReadOutput();
            if (pcm is null) { Fail(); return null; }
            _failures = 0;
            return pcm;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Piper failed; using the Windows voice");
            Fail();
            return null;
        }
    }

    private Process EnsureStarted()
    {
        if (_process is { HasExited: false } running) return running;
        Kill();
        Directory.CreateDirectory(_folder);
        var psi = new ProcessStartInfo(_exe)
        {
            ArgumentList = { "--model", _model, "--output_dir", _folder, "--length_scale", _lengthScale, "--sentence_silence", "0.25" },
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false),
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_exe)!
        };
        var p = Process.Start(psi) ?? throw new InvalidOperationException("Piper did not start");
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _lastError = e.Data; };
        p.BeginErrorReadLine();
        _process = p;
        return p;
    }

    /// <summary>The WAV Piper just wrote (the only one in our folder); waits briefly until it is complete.</summary>
    private short[]? ReadOutput()
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var file = Directory.GetFiles(_folder, "*.wav").FirstOrDefault();
            if (file is not null)
            {
                try
                {
                    byte[] bytes;
                    using (var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        bytes = new byte[f.Length];
                        f.ReadExactly(bytes);
                    }
                    // Piper prints its line just before closing the file: wait until the data is all there
                    if (WavComplete(bytes) && VoiceOutput.ReadWavMono16(bytes) is { } pcm)
                    {
                        try { File.Delete(file); } catch (IOException) { /* still closing: cleaned before the next line */ }
                        return pcm;
                    }
                }
                catch (IOException) { }
            }
            Thread.Sleep(5);
        }
        return null;
    }

    /// <summary>The header's data size is all present in the file.</summary>
    internal static bool WavComplete(byte[] wav)
    {
        if (wav.Length < 44 || Encoding.ASCII.GetString(wav, 0, 4) != "RIFF") return false;
        var pos = 12;
        while (pos + 8 <= wav.Length)
        {
            var id = Encoding.ASCII.GetString(wav, pos, 4);
            var size = BitConverter.ToInt32(wav, pos + 4);
            if (id == "data") return size >= 0 && wav.Length >= pos + 8 + (long)size;
            pos += 8 + size + (size & 1);
        }
        return false;
    }

    private void Clean()
    {
        foreach (var f in Directory.GetFiles(_folder, "*.wav"))
            try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void Fail()
    {
        _failures++;
        Kill();
    }

    private void Kill()
    {
        var p = _process;
        _process = null;
        if (p is null) return;
        try
        {
            if (!p.HasExited)
            {
                try { p.StandardInput.Close(); } catch (IOException) { }
                if (!p.WaitForExit(500)) p.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        p.Dispose();
    }

    public void Dispose()
    {
        Kill();
        try { Directory.Delete(_folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
