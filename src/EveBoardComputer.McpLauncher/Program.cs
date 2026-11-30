using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

try
{
    var serverPath = Path.Combine(AppContext.BaseDirectory, "eve-board-computer.exe");
    var start = new ProcessStartInfo(serverPath, "--mcp")
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    using var server = Process.Start(start)!;

    // Forward bytes unchanged and close the server's stdin when the client disconnects.
    // The input pump can still be waiting on the client if the server exits first.
    var input = server.StandardInput.BaseStream;
    _ = Task.Run(() => ForwardInput(input));
    await Task.WhenAll(
        server.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput()),
        server.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError()));
    server.WaitForExit();
    return server.ExitCode;
}
catch (Exception ex) when (ex is Win32Exception or IOException)
{
    Console.Error.WriteLine($"EVE Board Computer MCP: {ex.Message}");
    return 1;
}

static void ForwardInput(Stream serverInput)
{
    try
    {
        using (serverInput)
        {
            // Bypass the .NET Framework console input wait, which can stall on SSH pipes.
            const int standardInputHandle = -10;
            using var handle = new SafeFileHandle(GetStdHandle(standardInputHandle), ownsHandle: false);
            if (handle.IsInvalid) return;
            using var clientInput = new FileStream(handle, FileAccess.Read);
            var buffer = new byte[4096];
            int count;
            while ((count = clientInput.Read(buffer, 0, buffer.Length)) != 0)
            {
                serverInput.Write(buffer, 0, count);
                // A client can wait for a reply while leaving stdin open for more requests.
                serverInput.Flush();
            }
        }
    }
    catch (IOException)
    {
        // A pipe can close while the server or client is disconnecting.
    }
}

[DllImport("kernel32.dll")]
static extern IntPtr GetStdHandle(int standardHandle);
