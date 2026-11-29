using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace EveBoardComputer.Computer;

/// <summary>
/// Pre-rendered speech for the fixed urgent phrases ("Warp out now.", "Scrambled.", "12 seconds."),
/// one folder per voice (engine + voice name + rate), so the lines that matter most start playing
/// without waiting for a synthesizer. Clips are sentence-sized: a line is split into sentences,
/// known ones come from the cache, the rest (names, ships) are synthesized and spliced in.
/// Clips are raw 16-bit mono PCM at 22050 Hz, before volume and chime.
/// </summary>
public sealed partial class ClipCache
{
    public const int Rate = 22050;

    /// <summary>Bump when the rendering changes (trim, SSML, Piper options) so old clips are not reused.</summary>
    internal const int Format = 1;

    /// <summary>Fixed sentences of urgent (and frequent combat) lines, most important first.</summary>
    internal static readonly string[] Fixed =
    [
        "Warp out now.", "Scrambled.", "Pointed.", "Propulsion still works.", "Player.",
        "Tank fading.", "Losing.", "Plan exit.", "Combat probes on scan.", "Someone is probing.",
        "Pulse the rep.", "Neut on you.", "Contact.", "New wave.", "Trigger down.", "Alert.",
        "Hits are grazing.", "Check range.", "Missing a lot.", "Tracking.",
    ];

    /// <summary>Every phrase worth pre-rendering, in render order: fixed phrases, then the "N seconds" countdowns.</summary>
    public static readonly IReadOnlyList<string> Phrases = Fixed
        .Concat(Enumerable.Range(1, 60).Select(n => $"{n} seconds."))
        .Concat(Enumerable.Range(1, 60).Select(n => $"Cap {n} seconds."))
        .ToArray();

    private static readonly HashSet<string> Known = new(Phrases, StringComparer.Ordinal);

    public static bool IsKnown(string sentence) => Known.Contains(sentence);

    /// <summary>The cache key of a voice: engine, voice name and rate (volume is applied at play time).</summary>
    public static string Key(string engine, string voice, int rate) => $"{engine}|{voice}|{rate}|v{Format}";

    /// <summary>A line split into sentences at ". ", "! " or "? " (the pause points of both engines).</summary>
    internal static List<string> Sentences(string text)
        => SentenceBreak().Split(text.Trim()).Where(s => s.Length > 0).ToList();

    /// <summary>
    /// How to voice a line: known sentences from the cache, unknown neighbours merged into one piece to
    /// synthesize (so a name with a dot in it stays whole). A line with no known sentence is one piece.
    /// </summary>
    public static List<(string Text, bool Cached)> Plan(string text)
    {
        var plan = new List<(string Text, bool Cached)>();
        foreach (var s in Sentences(text))
        {
            var known = IsKnown(s);
            if (!known && plan.Count > 0 && !plan[^1].Cached)
                plan[^1] = (plan[^1].Text + " " + s, false);
            else
                plan.Add((s, known));
        }
        return plan;
    }

    private readonly string _root;
    private readonly ConcurrentDictionary<string, short[]> _memory = new(StringComparer.Ordinal);
    private volatile string? _current;
    private readonly object _switch = new();

    public ClipCache(string root) => _root = root;

    /// <summary>The voice whose clips are held in memory.</summary>
    public string? Current => _current;

    /// <summary>
    /// Switch to a voice: forget the clips of the previous one (they stay on disk) and load this one's.
    /// Returns false when it already was the current voice.
    /// </summary>
    public bool Use(string key)
    {
        lock (_switch)
        {
            if (_current == key) return false;
            _current = key;
            _memory.Clear();
            var folder = Folder(key);
            try
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "voice.txt"), key);
                foreach (var phrase in Phrases)
                    if (Read(ClipPath(key, phrase)) is { } pcm)
                        _memory[phrase] = pcm;
                Prune(keep: folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* cache is best effort */ }
            return true;
        }
    }

    /// <summary>A cached clip for this voice, or null.</summary>
    public short[]? Get(string key, string phrase)
    {
        if (!IsKnown(phrase)) return null;
        if (key == _current && _memory.TryGetValue(phrase, out var pcm)) return pcm;
        pcm = Read(ClipPath(key, phrase));
        if (pcm is not null && key == _current) _memory[phrase] = pcm;
        return pcm;
    }

    public bool Has(string key, string phrase) => key == _current ? _memory.ContainsKey(phrase) : File.Exists(ClipPath(key, phrase));

    /// <summary>Store a clip for this voice (only known phrases are kept).</summary>
    public void Put(string key, string phrase, short[] pcm)
    {
        if (!IsKnown(phrase) || pcm.Length == 0) return;
        if (key == _current) _memory[phrase] = pcm;
        var path = ClipPath(key, phrase);
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var bytes = new byte[pcm.Length * 2];
            Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Known phrases not rendered yet for this voice, in render order.</summary>
    public List<string> Missing(string key) => Phrases.Where(p => !Has(key, p)).ToList();

    /// <summary>Folder of one voice: readable prefix plus a hash (voice names may hold any character).</summary>
    internal string Folder(string key)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12];
        var readable = Unsafe().Replace(key.Split('|')[0] + "-" + key.Split('|').ElementAtOrDefault(1), "_");
        return Path.Combine(_root, $"{readable[..Math.Min(40, readable.Length)]}-{hash}");
    }

    internal string ClipPath(string key, string phrase)
        => Path.Combine(Folder(key), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(phrase)))[..16] + ".pcm");

    private static short[]? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 2 || bytes.Length % 2 != 0) return null;
            var pcm = new short[bytes.Length / 2];
            Buffer.BlockCopy(bytes, 0, pcm, 0, bytes.Length);
            return pcm;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Drop clip folders of voices not used for 60 days.</summary>
    private void Prune(string keep)
    {
        foreach (var dir in Directory.GetDirectories(_root))
        {
            if (string.Equals(dir, keep, StringComparison.OrdinalIgnoreCase)) continue;
            var marker = Path.Combine(dir, "voice.txt");
            if (!File.Exists(marker) || DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromDays(60)) continue;
            try { Directory.Delete(dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"[^A-Za-z0-9_-]+")]
    private static partial Regex Unsafe();
}
