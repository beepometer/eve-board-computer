using System.Diagnostics;

namespace EveBoardComputer;

internal static class AssistantSetup
{
    internal static string LauncherPath => Path.Combine(AppContext.BaseDirectory, "eve-board-computer-mcp.exe");

    internal sealed record Command(string Executable, string[] Arguments, bool Windows)
    {
        internal string ShellText
        {
            get
            {
                var parts = new[] { Executable }.Concat(Arguments);
                return Windows
                    ? "& " + string.Join(' ', parts.Select(arg => "'" + arg.Replace("'", "''") + "'"))
                    : string.Join(' ', parts.Select((arg, i) =>
                        i > 0 && arg == "--mcp" ? arg : "'" + arg.Replace("'", "'\\''") + "'"));
            }
        }
    }

    internal static Command CurrentCommand() => ForLaunch(OperatingSystem.IsWindows(), Environment.ProcessPath!,
        Setup.StartupCommand.EntryAssembly, LauncherPath);

    internal static Command ForLaunch(bool windows, string process, string? assembly, string launcher)
    {
        if (windows) return new(launcher, [], true);
        if (Path.GetFileName(process) == "dotnet" && !string.IsNullOrEmpty(assembly))
            return new(process, [Path.GetFullPath(assembly), "--mcp"], false);
        return new(process, ["--mcp"], false);
    }

    internal static string? FindCli(string name, string? path)
    {
        foreach (var entry in (path ?? "").Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            foreach (var extension in OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd" } : [""])
            {
                var candidate = Path.Combine(directory, name + extension);
                if (!File.Exists(candidate)) continue;
                if (OperatingSystem.IsWindows() || (File.GetUnixFileMode(candidate) &
                        (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return candidate;
            }
        }
        return null;
    }

    internal static ProcessStartInfo StartInfo(string cli, Command command, bool claude)
    {
        var args = claude ? "mcp add --scope user eve-board-computer --" : "mcp add eve-board-computer --";
        var start = new ProcessStartInfo(cli)
        {
            CreateNoWindow = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (command.Windows && string.Equals(Path.GetExtension(cli), ".cmd", StringComparison.OrdinalIgnoreCase))
        {
            // npm's Windows shims need cmd.exe. Expand each path once inside quotes, with ! expansion disabled.
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Environment["EVEBC_SETUP_CLI"] = cli;
            start.Environment["EVEBC_SETUP_EXE"] = command.Executable;
            start.Arguments = $"/d /v:off /s /c \"\"%EVEBC_SETUP_CLI%\" {args} \"%EVEBC_SETUP_EXE%\"\"";
        }
        else
        {
            foreach (var arg in args.Split(' ')) start.ArgumentList.Add(arg);
            start.ArgumentList.Add(command.Executable);
            foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
        }
        return start;
    }
}
