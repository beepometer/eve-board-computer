namespace EveBoardComputer.Esi;

/// <summary>
/// Raised when ESI returns a non-recoverable error (4xx other than 404, 5xx,
/// exhausted rate-limit retries, or a network failure). The message is safe to
/// surface to the MCP client as-is.
/// </summary>
public sealed class EsiApiException : Exception
{
    /// <summary>HTTP status code returned by ESI, or 0 for network-level failures.</summary>
    public int StatusCode { get; }

    internal bool MarketTypeNotTradable { get; init; }

    /// <summary>Earliest retry time for a rate-limited request.</summary>
    public DateTimeOffset? RetryAfter { get; }

    public EsiApiException(int statusCode, string message, DateTimeOffset? retryAfter = null) : base(message)
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }
}
