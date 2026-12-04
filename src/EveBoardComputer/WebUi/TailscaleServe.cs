using System.Text.Json;
using System.Text.Json.Nodes;

namespace EveBoardComputer.WebUi;

internal sealed record TailscaleServe(string Host, TailscaleServe.State Status)
{
    internal enum State { CertificatesOff, Available, Serving, PortInUse, Unavailable }
    internal string? Origin => Status == State.Serving ? $"https://{Host}" : null;

    internal static async Task<TailscaleServe?> DetectAsync(int port, CancellationToken stop)
    {
        var status = await TailscaleIp.CommandAsync(["status", "--json"], stop);
        if (status is null) return null;
        var serve = await TailscaleIp.CommandAsync(["serve", "status", "--json"], stop);
        return Parse(status, serve, port);
    }

    internal static TailscaleServe? Parse(string status, string? serve, int port)
    {
        try
        {
            var node = JsonNode.Parse(status);
            var host = ((string?)node?["Self"]?["DNSName"])?.TrimEnd('.').ToLowerInvariant();
            if ((string?)node?["BackendState"] != "Running" || host is null || !host.EndsWith(".ts.net", StringComparison.Ordinal)
                || Uri.CheckHostName(host) != UriHostNameType.Dns) return null;
            if (node?["CertDomains"] is not JsonArray domains ||
                !domains.Any(d => string.Equals(((string?)d)?.TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase)))
                return new(host, State.CertificatesOff);
            if (serve is null) return new(host, State.Unavailable);
            var config = JsonNode.Parse(serve);
            var authority = host + ":443";
            if (config?["Foreground"] is JsonObject foreground)
            {
                var active = foreground.Select(entry => entry.Value).FirstOrDefault(entry => entry?["TCP"]?["443"] is not null);
                if (active is not null) config = active;
            }
            var tcp = config?["TCP"]?["443"];
            var web = config?["Web"]?[authority];
            if (config?["AllowFunnel"]?[authority]?.GetValue<bool>() == true) return new(host, State.PortInUse);
            if (tcp is null && web is null) return new(host, State.Available);
            var handlers = web?["Handlers"] as JsonObject;
            var target = ((string?)handlers?["/"]?["Proxy"])?.TrimEnd('/');
            var board = target == $"http://127.0.0.1:{port}" || target == $"http://localhost:{port}";
            return new(host, (bool?)tcp?["HTTPS"] == true && handlers?.Count == 1 && board
                ? State.Serving : State.PortInUse);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { return null; }
    }
}
