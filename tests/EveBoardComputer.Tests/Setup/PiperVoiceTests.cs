using System.Diagnostics;
using EveBoardComputer.Computer;
using EveBoardComputer.Setup;

namespace EveBoardComputer.Tests.Setup;

public class PiperVoiceTests
{
    [Fact]
    public void VoicePins_AreFullHashesAtOneFixedRevision()
    {
        Assert.Matches("^[0-9a-f]{40}$", DataSetup.VoiceRevision);
        foreach (var (name, v) in DataSetup.Voices)
        {
            Assert.Matches("^[0-9a-f]{64}$", v.ModelSha);
            Assert.Matches("^[0-9a-f]{64}$", v.ConfigSha);
            foreach (var url in new[] { DataSetup.VoiceUrl(name, ".onnx"), DataSetup.VoiceUrl(name, ".onnx.json") })
            {
                Assert.StartsWith($"https://huggingface.co/rhasspy/piper-voices/resolve/{DataSetup.VoiceRevision}/en/", url);
                Assert.DoesNotContain("/main/", url);
                Assert.Contains(name, url);
            }
        }
    }

    [Fact]
    public void VoicePins_AreTheReleasedVoices_NotTheRetrainedOnes()
    {
        // The configs on "main" since 2026-11-09 carry diphthong phonemes the pinned Piper cannot read
        Assert.Equal("a9a7a93a317c9a3cb6563e37eb057df9ef09c06188a8a4341b0fcb58cba54dd4", DataSetup.Voices["en_GB-jenny_dioco-medium"].ConfigSha);
        Assert.NotEqual("2d28804145e37cf6b277d17417769a2c84f6e4157273678dfe495240cc6e00e9", DataSetup.Voices["en_GB-jenny_dioco-medium"].ConfigSha);
        Assert.Equal("95a23eb4d42909d38df73bb9ac7f45f597dbfcde2d1bf9526fdeaf5466977d77", DataSetup.Voices["en_US-amy-medium"].ConfigSha);
        Assert.NotEqual("27490c2197e3e7b566b051fc0b1dae21200e72b44c209731419effdbbe0789e5", DataSetup.Voices["en_US-amy-medium"].ConfigSha);
    }

    [Fact]
    public void DefaultVoice_IsAPinnedVoice()
        => Assert.True(DataSetup.Voices.ContainsKey(new ComputerConfig().PiperVoice));

    [Fact]
    public void VoiceCurrent_RejectsMissingUnknownAndOtherRevisions()
    {
        var dir = Path.Combine(Path.GetTempPath(), "evebc-tests", Guid.NewGuid().ToString("N"));
        try
        {
            const string voice = "en_GB-jenny_dioco-medium";
            Assert.False(DataSetup.VoiceCurrent(dir, voice)); // nothing there
            Directory.CreateDirectory(Path.Combine(dir, "voices"));
            var model = Path.Combine(dir, "voices", voice + ".onnx");
            File.WriteAllText(model, "model");
            Assert.False(DataSetup.VoiceCurrent(dir, voice)); // no config
            File.WriteAllText(model + ".json", """{"phoneme_id_map": {"aɪ": [161]}}""");
            Assert.False(DataSetup.VoiceCurrent(dir, voice)); // a config from another revision
            Assert.False(DataSetup.VoiceCurrent(dir, "../../evil"));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// The real check: the pinned Piper speaks with every pinned voice. Needs EVEBC_PIPER_EXE (piper.exe of
    /// 2023.11.14-2) and EVEBC_PIPER_VOICES (a folder whose voices\ holds the voices downloaded from the pins).
    /// </summary>
    [PiperFact]
    public void PinnedPiper_SpeaksWithEveryPinnedVoice()
    {
        var exe = Environment.GetEnvironmentVariable("EVEBC_PIPER_EXE")!;
        var folder = Environment.GetEnvironmentVariable("EVEBC_PIPER_VOICES")!;
        var output = Path.Combine(Path.GetTempPath(), "evebc-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(output);
        try
        {
            foreach (var voice in DataSetup.Voices.Keys)
            {
                Assert.True(DataSetup.VoiceCurrent(folder, voice), $"{voice} in {folder} is not the pinned version");
                var wav = Path.Combine(output, voice + ".wav");
                var start = new ProcessStartInfo(exe)
                {
                    ArgumentList = { "--model", Path.Combine(folder, "voices", voice + ".onnx"), "--output_file", wav },
                    RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
                };
                using var p = Process.Start(start)!;
                p.StandardInput.WriteLine("Hostile frigate on grid. Shields at forty percent.");
                p.StandardInput.Close();
                var log = p.StandardError.ReadToEndAsync();
                Assert.True(p.WaitForExit(60_000), $"{voice}: Piper did not finish");
                Assert.True(p.ExitCode == 0, $"{voice}: Piper exit {p.ExitCode}: {log.Result}");
                Assert.True(new FileInfo(wav).Length > 10_000, $"{voice}: no speech written");
            }
        }
        finally
        {
            try { Directory.Delete(output, true); } catch (IOException) { }
        }
    }
}

/// <summary>Runs only with a local pinned Piper and the pinned voices (see the test).</summary>
public sealed class PiperFactAttribute : FactAttribute
{
    public PiperFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("EVEBC_PIPER_EXE") is not { Length: > 0 } exe || !File.Exists(exe)
            || Environment.GetEnvironmentVariable("EVEBC_PIPER_VOICES") is not { Length: > 0 } dir || !Directory.Exists(Path.Combine(dir, "voices")))
            Skip = "Set EVEBC_PIPER_EXE (pinned piper.exe) and EVEBC_PIPER_VOICES (folder with voices\\ from the pins) to run.";
    }
}
