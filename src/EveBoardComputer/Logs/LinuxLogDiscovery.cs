using System.Text.RegularExpressions;

namespace EveBoardComputer.Logs;

internal interface ILogDiscovery
{
    string Resolve();
}

internal sealed class LogDiscovery : ILogDiscovery
{
    internal static readonly ILogDiscovery Current = OperatingSystem.IsLinux() ? new LinuxLogDiscovery() : new LogDiscovery();

    public string Resolve()
    {
        var docs = OperatingSystem.IsMacOS() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents")
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return Path.Combine(docs, "EVE", "logs");
    }
}

internal sealed partial class LinuxLogDiscovery : ILogDiscovery
{
    public string Resolve() => Resolve(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetEnvironmentVariable("WINEPREFIX"), Environment.GetEnvironmentVariable("STEAM_COMPAT_DATA_PATH"));

    internal static string Resolve(string home, string? winePrefix, string? compatData)
    {
        var documents = Path.Combine(home, "Documents", "EVE", "logs");
        foreach (var prefix in Prefixes().OfType<string>().Where(Path.IsPathFullyQualified).Distinct())
        {
            var users = Path.Combine(prefix, "drive_c", "users");
            foreach (var user in new[] { Path.Combine(users, "steamuser"), Path.Combine(users, Environment.UserName) }
                .Concat(Directories(users)).Distinct())
            {
                foreach (var docs in new[] { "Documents", "My Documents" })
                {
                    var candidate = Path.Combine(user, docs, "EVE", "logs");
                    if (Directory.Exists(candidate)) return candidate;
                }
            }
        }
        return documents;

        IEnumerable<string?> Prefixes()
        {
            yield return winePrefix;
            if (compatData is not null) yield return Path.Combine(compatData, "pfx");
            foreach (var location in new[] { ".local/share/Steam", ".steam/steam", ".var/app/com.valvesoftware.Steam/.local/share/Steam", "snap/steam/common/.local/share/Steam" })
            {
                var steam = Path.Combine(home, location);
                foreach (var library in new[] { steam }.Concat(Libraries(steam)))
                    yield return Path.Combine(library, "steamapps", "compatdata", "8500", "pfx");
            }
            foreach (var folder in new[] { ".wine", "Games/eve-online", "Games/eve", "Games/EVE Online",
                "Games/Heroic/Prefixes/default/EVE Online", ".eve/wineenv" }) yield return Path.Combine(home, folder);
            foreach (var bottles in new[] { ".local/share/bottles/bottles", ".var/app/com.usebottles.bottles/data/bottles/bottles" })
                foreach (var prefix in Directories(Path.Combine(home, bottles))) yield return prefix;
        }
    }

    private static IEnumerable<string> Libraries(string steam)
    {
        try
        {
            return LibraryPath().Matches(File.ReadAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf")))
                .Select(m => m.Groups[1].Value.Replace(@"\\", @"\")).Where(Path.IsPathFullyQualified);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string[] Directories(string folder)
    {
        try { return Directory.GetDirectories(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    [GeneratedRegex(""" "path"\s+"([^"]+)" """, RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase)]
    private static partial Regex LibraryPath();
}
