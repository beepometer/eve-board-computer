using System.Diagnostics;
using System.Text.Json;
using EveBoardComputer.Tray;

namespace EveBoardComputer.Tests.Tray;

[Trait("Platform", "Windows")]
public sealed class McpLauncherTests
{
    [Fact]
    public async Task PowerShell_ExchangesMcpMessagesWhileStdinIsOpen()
    {
        var directory = Directory.CreateTempSubdirectory("evebc mcp ");
        try
        {
            var powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var start = new ProcessStartInfo(powerShell)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = directory.FullName
            };
            start.Environment["EVEBC_DATA"] = directory.FullName;
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-Command");
            start.ArgumentList.Add($"& '{AssistantSetup.LauncherPath.Replace("'", "''")}'; exit $LASTEXITCODE");

            using var process = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                const string initialize = """
                    {"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"Test client","version":"1"}}}
                    """;
                await process.StandardInput.WriteLineAsync(initialize.AsMemory(), timeout.Token);
                var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
                Assert.NotNull(line);
                using var response = JsonDocument.Parse(line);
                Assert.Equal(0, response.RootElement.GetProperty("id").GetInt32());
                Assert.Equal("2025-06-18", response.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());

                const string initialized = """{"jsonrpc":"2.0","method":"notifications/initialized"}""";
                const string ping = """{"jsonrpc":"2.0","id":1,"method":"ping"}""";
                await process.StandardInput.WriteLineAsync(initialized.AsMemory(), timeout.Token);
                await process.StandardInput.WriteLineAsync(ping.AsMemory(), timeout.Token);
                line = await process.StandardOutput.ReadLineAsync(timeout.Token);
                Assert.NotNull(line);
                using var pong = JsonDocument.Parse(line);
                Assert.Equal(1, pong.RootElement.GetProperty("id").GetInt32());
                Assert.Equal(JsonValueKind.Object, pong.RootElement.GetProperty("result").ValueKind);

                process.StandardInput.Close();
                Assert.Empty(await process.StandardOutput.ReadToEndAsync(timeout.Token));
                await process.WaitForExitAsync(timeout.Token);
                Assert.True(process.ExitCode == 0, await stderr);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
