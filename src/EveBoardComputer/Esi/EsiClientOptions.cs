namespace EveBoardComputer.Esi;

/// <summary>
/// Configuration options for the ESI HTTP client.
/// Bound from the "ESI" configuration section, so every value can be
/// overridden with environment variables (ESI__UserAgent, ESI__BaseUrl, ...).
/// </summary>
public sealed class EsiClientOptions
{
    /// <summary>
    /// Base URL for the ESI API. Routes are unversioned; API behavior is pinned
    /// with the X-Compatibility-Date header (see <see cref="CompatibilityDate"/>).
    /// </summary>
    public string BaseUrl { get; set; } = "https://esi.evetech.net";

    /// <summary>
    /// User-Agent string sent with every request. ESI best practices require
    /// identifying your application; CCP strongly prefers a reachable contact
    /// (email address) — set ESI__UserAgent to include yours.
    /// </summary>
    public string UserAgent { get; set; } = "EVEBoardComputer/1.0 (+https://github.com/beepometer/eve-board-computer)";

    /// <summary>Data source (tranquility or singularity).</summary>
    public string Datasource { get; set; } = "tranquility";

    /// <summary>
    /// ESI compatibility date (ISO yyyy-MM-dd): "give me the API behavior as it
    /// was at this date". Bump it after reviewing ESI changelogs.
    /// </summary>
    public string CompatibilityDate { get; set; } = "2026-11-19";

    /// <summary>Per-request HTTP timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Check CCP's per-route health (/meta/status) and fail fast on routes reported down.</summary>
    public bool CheckRouteHealth { get; set; } = true;

    /// <summary>Upper bound on memory used by the response cache, in bytes.</summary>
    public long MaxCacheSizeBytes { get; set; } = 32 * 1024 * 1024;

    /// <summary>
    /// Upper bound on the separate cache for bulk routes (public contract lists and contents),
    /// in bytes. Kept apart so a contract scan cannot evict the small polled routes.
    /// </summary>
    public long MaxBulkCacheSizeBytes { get; set; } = 16 * 1024 * 1024;
}
