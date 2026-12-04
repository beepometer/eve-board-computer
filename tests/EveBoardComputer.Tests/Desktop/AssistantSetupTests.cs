#if WINDOWS
using System.Diagnostics;

namespace EveBoardComputer.Tests.Desktop;

[Trait("Platform", "Windows")]
public sealed class AssistantSetupTests
{
    [Fact]
    public async Task CopiedCommandInvokesTheLauncherInPowerShell()
    {
        var directory = Directory.CreateTempSubdirectory("evebc's $command ");
        try
        {
            var launcher = Path.Combine(directory.FullName, "eve-board-computer-mcp.cmd");
            File.WriteAllText(launcher, "@echo off\r\necho launched\r\n");
            var command = AssistantSetup.ForLaunch(true, "", null, launcher);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-Command", command.ShellText })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            Assert.True(process.ExitCode == 0, await errors);
            Assert.Equal("launched", (await output).Trim());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CodexCmdShim_PreservesSpacesAndShellCharactersInPaths()
    {
        var directory = Directory.CreateTempSubdirectory("evebc CLI & test ");
        try
        {
            var shim = Path.Combine(directory.FullName, "codex.cmd");
            File.WriteAllText(shim, "@echo off\r\necho %*\r\n");
            Assert.Equal(shim, AssistantSetup.FindCli("codex", directory.FullName));

            const string exe = @"C:\Apps\100%PATH%! & EVE Board Computer\eve-board-computer-mcp.exe";
            var start = AssistantSetup.StartInfo(shim, new AssistantSetup.Command(exe, [], true), claude: false);
            start.RedirectStandardOutput = true;
            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);

            Assert.Equal(0, process.ExitCode);
            Assert.Equal($"mcp add eve-board-computer -- \"{exe}\"", output.Trim());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void ClaudeExecutable_RegistersLauncherInUserScope()
    {
        const string cli = @"C:\Apps\CLI\claude.exe";
        var exe = AssistantSetup.LauncherPath;
        var start = AssistantSetup.StartInfo(cli, new AssistantSetup.Command(exe, [], true), claude: true);

        Assert.Equal(cli, start.FileName);
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "eve-board-computer-mcp.exe"), exe);
        Assert.Equal(["mcp", "add", "--scope", "user", "eve-board-computer", "--", exe], start.ArgumentList);
    }
}
#endif
