using System.Xml.Linq;

namespace EveBoardComputer.Setup;

internal static class StartupCommand
{
    internal static string? EntryAssembly => string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath),
        "dotnet", StringComparison.OrdinalIgnoreCase) ? Path.Combine(AppContext.BaseDirectory, "eve-board-computer.dll") : null;

    internal static string[] Arguments(string mode)
    {
        var exe = Environment.ProcessPath!;
        return EntryAssembly is { } assembly ? [exe, assembly, mode] : [exe, mode];
    }
}

internal sealed class UnixAutostart(string file, string content) : IAutostart
{
    public string Label => "Start at login";
    public bool Enabled
    {
        get => File.Exists(file) && File.ReadAllText(file) == content;
        set
        {
            if (!value) { if (File.Exists(file)) File.Delete(file); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + "." + Guid.NewGuid().ToString("N");
            try { File.WriteAllText(tmp, content); File.Move(tmp, file, overwrite: true); }
            finally { File.Delete(tmp); }
        }
    }

    internal static IAutostart? Create()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var args = StartupCommand.Arguments("--desktop");
        if (OperatingSystem.IsMacOS())
        {
            if (MacBoard.Bundled) return OperatingSystem.IsMacOSVersionAtLeast(13) ? new MacLoginItem() : null;
            return new UnixAutostart(Path.Combine(home, "Library/LaunchAgents", BoardIdentity.Id + ".plist"), Plist(args));
        }
        if (!OperatingSystem.IsLinux()) return null;
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var config = Path.IsPathFullyQualified(xdg ?? "") ? xdg! : Path.Combine(home, ".config");
        return new UnixAutostart(Path.Combine(config, "autostart", BoardIdentity.Id + ".desktop"), DesktopEntry(args));
    }

    internal static string Plist(string[] args) => new XDocument(
        new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
        new XElement("plist", new XAttribute("version", "1.0"), new XElement("dict",
            new XElement("key", "Label"), new XElement("string", BoardIdentity.Id),
            new XElement("key", "RunAtLoad"), new XElement("true"), new XElement("key", "ProgramArguments"),
            new XElement("array", args.Select(arg => new XElement("string", arg)))))).ToString();

    internal static string DesktopEntry(string[] args)
    {
        // Exec is tokenized after the desktop entry's string escapes are decoded.
        var command = string.Join(" ", args.Select(arg => "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("$", "\\$").Replace("`", "\\`").Replace("%", "%%") + "\""));
        return "[Desktop Entry]\nType=Application\nName=EVE Board Computer\nExec=" +
            command.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r") +
            $"\nIcon={BoardIdentity.Id}\nTerminal=false\n";
    }
}
