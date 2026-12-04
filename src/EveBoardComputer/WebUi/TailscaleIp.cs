using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace EveBoardComputer.WebUi;

internal static class TailscaleIp
{
    private static readonly object CacheLock = new();
    private static (long Timestamp, IPAddress? Address)? _cached;

    internal static bool IsInRange(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 100 && bytes[1] is >= 64 and < 128;
    }

    internal static IPAddress? ParseLiteral(string value)
        => IPAddress.TryParse(value, out var address) && IsInRange(address) && value == address.ToString() ? address : null;

    internal static IPAddress? ParseOutput(string output) => ParseLiteral(output.Trim());

    internal static IPAddress? Find()
    {
        lock (CacheLock)
        {
            if (_cached is { } cached && Stopwatch.GetElapsedTime(cached.Timestamp) < TimeSpan.FromSeconds(10))
                return cached.Address;
            var address = Probe();
            _cached = (Stopwatch.GetTimestamp(), address);
            return address;
        }
    }

    private static IPAddress? Probe() => CommandAsync(["ip", "-4"], default).GetAwaiter().GetResult() is { } output
        ? ParseOutput(output) : null;

    internal static async Task<string?> CommandAsync(string[] arguments, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        return await RunCommandAsync(arguments, deadline.Token).ConfigureAwait(false);
    }

    internal static async Task<string?> RunCommandAsync(string[] arguments, CancellationToken stop)
    {
        var socket = Environment.GetEnvironmentVariable("TS_SOCKET");
        string[] commands = OperatingSystem.IsMacOS()
            ? ["tailscale", "/Applications/Tailscale.app/Contents/MacOS/Tailscale",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "local", "bin", "tailscale")]
            : ["tailscale"];
        foreach (var command in commands)
        {
            if (stop.IsCancellationRequested) break;
            var start = new ProcessStartInfo(command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (!string.IsNullOrEmpty(socket))
            {
                start.ArgumentList.Add("--socket");
                start.ArgumentList.Add(socket);
            }
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            if (await RunAsync(start, stop).ConfigureAwait(false) is { } output) return output;
        }
        return null;
    }

    private static async Task<string?> RunAsync(ProcessStartInfo start, CancellationToken stop)
    {
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return null;
            var output = process.StandardOutput.ReadToEndAsync(stop);
            var errors = process.StandardError.ReadToEndAsync(stop);
            await Task.WhenAll(process.WaitForExitAsync(stop), output, errors).WaitAsync(stop).ConfigureAwait(false);
            return process.ExitCode == 0 ? output.Result : null;
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill();
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException) { }
        return null;
    }
}
