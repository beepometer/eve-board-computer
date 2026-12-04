namespace EveBoardComputer.Computer;

internal sealed record SpeechPlayers(string? Pcm, string? SystemVoice)
{
    internal static SpeechPlayers Current { get; } = OperatingSystem.IsWindows() ? new("waveOut", "SAPI")
        : OperatingSystem.IsMacOS() ? new(Executable("/usr/bin/afplay"), Executable("/usr/bin/say"))
        : Linux(Executable);

    internal static SpeechPlayers Linux(Func<string, string?> find) =>
        new(find("pw-play") ?? find("paplay") ?? find("aplay"), find("espeak-ng") ?? find("espeak"));

    internal bool Available => Pcm is not null || SystemVoice is not null;
    internal string Select(string voice) => Pcm is null ? KokoroVoice.System :
        voice == KokoroVoice.System && SystemVoice is null ? KokoroVoice.George.Name : voice;

    internal string[] Choices => [.. Pcm is null ? Array.Empty<string>() : new[] { KokoroVoice.George.Name, KokoroVoice.Nicole.Name },
        .. SystemVoice is null ? Array.Empty<string>() : new[] { KokoroVoice.System }];

    private static string? Executable(string name)
    {
        if (OperatingSystem.IsWindows()) return null;
        if (Path.IsPathFullyQualified(name)) return File.Exists(name) && access(name, 1) == 0 ? name : null;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathRooted(folder)) continue;
            var path = Path.Combine(folder, name);
            if (File.Exists(path) && access(path, 1) == 0) return path;
        }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("libc")]
    private static extern int access(string path, int mode);
}
