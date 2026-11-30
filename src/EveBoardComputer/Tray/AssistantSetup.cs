using System.Diagnostics;

namespace EveBoardComputer.Tray;

internal static class AssistantSetup
{
    internal static string LauncherPath => Path.Combine(AppContext.BaseDirectory, "eve-board-computer-mcp.exe");

    internal static string? FindCli(string name, string? path)
    {
        foreach (var entry in (path ?? "").Split(Path.PathSeparator))
        {
            var directory = entry.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            foreach (var extension in new[] { ".exe", ".cmd" })
            {
                var candidate = Path.Combine(directory, name + extension);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    internal static ProcessStartInfo StartInfo(string cli, string launcher, bool claude)
    {
        var args = claude ? "mcp add --scope user eve-board-computer --" : "mcp add eve-board-computer --";
        var start = new ProcessStartInfo(cli)
        {
            CreateNoWindow = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (string.Equals(Path.GetExtension(cli), ".cmd", StringComparison.OrdinalIgnoreCase))
        {
            // npm's Windows shims need cmd.exe. Expand each path once inside quotes, with ! expansion disabled.
            start.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            start.Environment["EVEBC_SETUP_CLI"] = cli;
            start.Environment["EVEBC_SETUP_EXE"] = launcher;
            start.Arguments = $"/d /v:off /s /c \"\"%EVEBC_SETUP_CLI%\" {args} \"%EVEBC_SETUP_EXE%\"\"";
        }
        else
        {
            foreach (var arg in args.Split(' ')) start.ArgumentList.Add(arg);
            start.ArgumentList.Add(launcher);
        }
        return start;
    }
}
