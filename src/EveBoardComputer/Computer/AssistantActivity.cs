using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

internal sealed record AssistantClient(string Name, DateTimeOffset? LastUsed);

/// <summary>Shared by the desktop and the short-lived MCP processes.</summary>
internal sealed class AssistantActivity(ComputerOptions options, ILogger<AssistantActivity> logger)
{
    private readonly AssistantFile _file = new(options.Folder, "assistant-clients.json");

    internal List<AssistantClient> Clients()
    {
        try { return _file.Locked(path => AssistantFile.Read<List<AssistantClient>>(path) ?? []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not read assistant clients");
            return [];
        }
    }

    internal void SetUp(string name) => Record(name, null);
    internal void Used(string name) => Record(name, DateTimeOffset.UtcNow);

    internal static string Actor(string? name)
    {
        var clean = ShareReport.Clean(name);
        if (string.IsNullOrWhiteSpace(clean)) return "Assistant";
        return clean.ToLowerInvariant() switch
        {
            "claude" => "Claude",
            "claude-code" or "claude cli" or "claude code" => "Claude Code",
            "claude-ai" or "claude-desktop" or "claude desktop" => "Claude Desktop",
            "codex" or "codex-cli" or "codex cli" or "codex-tui" or "codex_cli_rs" => "Codex",
            _ => clean.Length > 80 ? clean[..80] : clean
        };
    }

    private void Record(string name, DateTimeOffset? at)
    {
        try
        {
            _file.Locked(path =>
            {
                var clients = AssistantFile.Read<List<AssistantClient>>(path) ?? [];
                var index = clients.FindIndex(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (index < 0) clients.Add(new(name, at));
                else if (at is { } time && (clients[index].LastUsed is not { } last || last < time))
                    clients[index] = clients[index] with { LastUsed = time };
                else return false;
                AssistantFile.Write(path, clients);
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or TimeoutException)
        {
            logger.LogWarning(ex, "Could not record assistant client");
        }
    }
}

// MCP and the engine can run in different processes. Serialize their writes by data folder.
internal sealed class AssistantFile(string folder, string name)
{
    private readonly string _path = Path.GetFullPath(Path.Combine(folder, name));

    internal T Locked<T>(Func<string, T> action)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path.ToUpperInvariant())));
        using var mutex = ProcessMutex.Open(ProcessMutex.LocalName($"EveBoardComputer.Assistant.{key}"));
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(2))) throw new TimeoutException("Assistant data is busy.");
        }
        catch (AbandonedMutexException) { /* the writer exited; use the last committed file */ }
        try { return action(_path); }
        finally { mutex.ReleaseMutex(); }
    }

    internal static T? Read<T>(string path)
    {
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path)); }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }

    internal static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
