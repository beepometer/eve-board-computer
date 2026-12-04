using System.Globalization;
using System.Text.Json;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Setup;

/// <summary>
/// First-run and update downloads: CCP's static data export, the wormhole
/// statics table, and danger baseline.
/// </summary>
public sealed class DataSetup
{
    private const string SdeZipUrl = "https://developers.eveonline.com/static-data/eve-online-static-data-latest-jsonl.zip";
    private const string StaticsUrl = "https://raw.githubusercontent.com/exodus4d/pathfinder/master/export/csv/system_static.csv";
    private const string StaticsLicenseUrl = "https://raw.githubusercontent.com/exodus4d/pathfinder/master/LICENSE";
    // WormholeSystems (MIT): wormhole systems, types, effects and signature sites, maintained in 2026
    private const string WormholeSystemsBase = "https://raw.githubusercontent.com/wormholesystems/wormholesystems/main/";

    private readonly SdeService _sde;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<DataSetup> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly DataPathOptions _paths;
    private readonly StampedCache<StaticsValidation> _staticsValidation;

    private sealed record StaticsValidation(bool Installed);

    /// <param name="caches">Data-set caches to reset after an update of their kind (see <see cref="Updated"/>).</param>
    /// <param name="paths">The data folder; null = <see cref="DataPaths.Current"/>.</param>
    public DataSetup(SdeService sde, IHttpClientFactory http, ILogger<DataSetup> logger,
        IEnumerable<IStaticDataCache>? caches = null, DataPathOptions? paths = null)
    {
        _sde = sde;
        _http = http;
        _logger = logger;
        _paths = paths ?? DataPaths.Current;
        var staticsFiles = WormholeData.Files.Append("system_static.csv")
            .Select(file => Path.Combine(_paths.Wormholes, file)).ToArray();
        _staticsValidation = new(() => FileStamp.Of(staticsFiles), () =>
        {
            try
            {
                ValidateStatics(_paths.Wormholes);
                return new(true);
            }
            catch (InvalidDataException) { return new(false); }
        });
        foreach (var cache in caches ?? [])
            Updated += kind =>
            {
                if ((kind & cache.Kind) != 0) cache.Reset();
            };
    }

    /// <summary>
    /// Raised after downloaded data was replaced in this process (static data, wormhole tables, danger
    /// baseline). The registered caches reset on it; other processes notice the new files by their stamps.
    /// </summary>
    public event Action<StaticDataKind>? Updated;

    private void RaiseUpdated(StaticDataKind kind)
    {
        try { Updated?.Invoke(kind); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "A cache failed to reset after the {Kind} update", kind);
        }
    }

    /// <summary>Human-readable progress of the current download, if any.</summary>
    public string? Progress { get; private set; }
    internal int? DownloadPercent { get; private set; }
    public string? DownloadProblem { get; private set; }
    internal long SdeDownloadLimit { get; init; } = 512L * 1024 * 1024;
    internal TimeSpan SdeDownloadDeadline { get; init; } = TimeSpan.FromMinutes(15);
    internal TimeSpan BodyInactivityTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public bool SdeInstalled => _sde.HasArchive;
    internal int? SdeBuild => _sde.LoadedBuild;
    public bool StaticsInstalled
    {
        get
        {
            try { return _staticsValidation.Get()?.Installed == true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    private HttpClient Client() => _http.CreateClient(nameof(DataSetup));

    /// <summary>Download whatever required data is missing (SDE, wormhole statics). Safe to call repeatedly.</summary>
    public Task EnsureRequiredAsync(CancellationToken ct) => LockedAsync(async c =>
    {
        if (!await SdeReadyAsync(c))
            await DownloadSdeCoreAsync(c);
        if (!StaticsInstalled)
            await DownloadStaticsCoreAsync(c);
    }, ct);

    private async Task<bool> SdeReadyAsync(CancellationToken ct)
    {
        if (!SdeInstalled) return false;
        try
        {
            SdeService.VerifyCore(await _sde.GetCurrentAsync(ct));
            return true;
        }
        catch (Exception ex) when (SdeService.IsInvalidArchive(ex))
        {
            _logger.LogWarning(ex, "Installed SDE is unusable; downloading a replacement");
            return false;
        }
    }

    /// <summary>Download the SDE zip (~100 MB) and rebuild the caches.</summary>
    public Task DownloadSdeAsync(CancellationToken ct) => LockedAsync(DownloadSdeCoreAsync, ct);

    public Task DownloadStaticsAsync(CancellationToken ct) => LockedAsync(DownloadStaticsCoreAsync, ct);

    /// <summary>Refresh everything: CCP static data and the wormhole/signature tables.</summary>
    public Task UpdateAllAsync(CancellationToken ct) => LockedAsync(async c =>
    {
        await DownloadSdeCoreAsync(c);
        await DownloadStaticsCoreAsync(c);
    }, ct);

    /// <summary>One download at a time (first-run setup and desktop).</summary>
    private async Task LockedAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        DownloadProblem = null;
        Progress = "Checking static data…";
        try
        {
            using var install = await LockInstallAsync(ct);
            await work(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            DownloadProblem = ex.Message;
            throw;
        }
        finally
        {
            DownloadPercent = null;
            Progress = null;
            _lock.Release();
        }
    }

    // MCP and the engine can start against the same data folder at the same time.
    private async Task<FileStream> LockInstallAsync(CancellationToken ct)
    {
        DataPathOptions.CreatePrivateDirectory(_paths.Root);
        var path = Path.Combine(_paths.Root, "static-data.lock");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (ex.HResult is 11 or 35 || (ex.HResult & 0xffff) is 32 or 33)
            {
                Progress = "Waiting for another EVE Board Computer process to finish static data setup…";
                await Task.Delay(100, ct);
            }
        }
    }

    private async Task DownloadSdeCoreAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_sde.ZipPath)!);
        await DownloadAsync(SdeZipUrl, _sde.ZipPath, "CCP static data", ct, SdeDownloadLimit, SdeDownloadDeadline, async (archive, stop) =>
        {
            DownloadPercent = null;
            Progress = "Validating static data…";
            try { await _sde.InstallStagedAsync(archive, stop); }
            catch (Exception ex) when (SdeService.IsInvalidArchive(ex))
            {
                throw new InvalidDataException("CCP static data is invalid. Retry the update.", ex);
            }
        });
        RaiseUpdated(StaticDataKind.Sde);
    }

    private async Task DownloadStaticsCoreAsync(CancellationToken ct)
    {
        var stage = Path.Combine(_paths.Root, $"wormholes-{Guid.NewGuid():N}.download");
        Directory.CreateDirectory(stage);
        try
        {
            await DownloadTableAsync(StaticsUrl, Path.Combine(stage, "system_static.csv"), "wormhole statics", ct);
            await DownloadTableAsync(StaticsLicenseUrl, Path.Combine(stage, "PATHFINDER-LICENSE.txt"), "wormhole statics license", ct);
            foreach (var file in WormholeData.Files)
                await DownloadTableAsync($"{WormholeSystemsBase}data/static/{file}", Path.Combine(stage, file), $"wormhole data ({file})", ct);
            await DownloadTableAsync($"{WormholeSystemsBase}LICENSE", Path.Combine(stage, "WORMHOLESYSTEMS-LICENSE.txt"), "wormhole data license", ct);
            ValidateStatics(stage);
            ct.ThrowIfCancellationRequested();

            PublishStatics(stage);
            _staticsValidation.Reset();
        }
        finally { DeleteStaticsStage(stage); }
        RaiseUpdated(StaticDataKind.Wormholes);
    }

    private void PublishStatics(string stage)
    {
        var live = _paths.Wormholes;
        var previous = stage + ".previous";
        if (Directory.Exists(live))
            Directory.Move(live, previous);
        try { Directory.Move(stage, live); }
        catch
        {
            if (Directory.Exists(previous) && !Directory.Exists(live))
                Directory.Move(previous, live);
            throw;
        }
        DeleteStaticsStage(previous);
    }

    private static void DeleteStaticsStage(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void ValidateStatics(string folder)
    {
        try
        {
            if (WormholeData.ParseStatics(Path.Combine(folder, "system_static.csv")).Count == 0)
                throw new InvalidDataException("Wormhole statics table is empty.");
            var data = WormholeData.Parse(folder);
            if (data.SystemsById.Count == 0 || data.Holes.Count == 0)
                throw new InvalidDataException("Wormhole systems or types table is empty.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException
                                   or FormatException or ArgumentException)
        {
            throw new InvalidDataException("Wormhole tables are invalid. Retry the update.", ex);
        }
    }

    /// <summary>
    /// The danger baseline from CCP's latest Monthly Economic Report (published mid-month for the
    /// previous month). Skips the 70 MB download when the newest report is already in use.
    /// </summary>
    public async Task<string?> RefreshDangerBaselineAsync(CancellationToken ct)
    {
        var current = DangerBaseline.Read(_paths.DangerBaseline);
        foreach (var back in new[] { 1, 2 })
        {
            var month = DateTime.UtcNow.AddMonths(-back).ToString("yyyyMM", CultureInfo.InvariantCulture);
            if (current?.Month == month) return month;
            var url = $"https://web.ccpgamescdn.com/aws/community/EVEOnline_MER_{month}.zip";
            using (var head = new HttpRequestMessage(HttpMethod.Head, url))
            using (var response = await Client().SendAsync(head, ct))
                if (!response.IsSuccessStatusCode) continue;
            await _lock.WaitAsync(ct);
            var zip = Path.Combine(_paths.Root, "mer.zip");
            try
            {
                await DownloadAsync(url, zip, $"CCP economic report {month}", ct, 512L * 1024 * 1024, TimeSpan.FromMinutes(15));
                Progress = "Building the danger baseline…";
                var baseline = await Task.Run(() => DangerBaseline.FromMerZip(zip, month), ct);
                baseline.SaveTo(_paths.DangerBaseline);
                RaiseUpdated(StaticDataKind.DangerBaseline);
                _logger.LogInformation("Danger baseline {Month}: {Systems} systems", month, baseline.Systems.Count);
                return month;
            }
            finally
            {
                try { File.Delete(zip); } catch (IOException) { }
                Progress = null;
                _lock.Release();
            }
        }
        return current?.Month;
    }

    private Task DownloadTableAsync(string url, string target, string label, CancellationToken ct)
        => DownloadAsync(url, target, label, ct, 32L * 1024 * 1024, TimeSpan.FromMinutes(2));

    /// <summary>Stream a file to disk via a temp name, reporting progress.</summary>
    private async Task DownloadAsync(string url, string target, string label, CancellationToken ct,
        long maxBytes, TimeSpan deadline, Func<string, CancellationToken, Task>? install = null)
    {
        // The desktop and the MCP process may both be downloading.
        var tmp = $"{target}.{Environment.ProcessId}.{Guid.NewGuid():N}.download";
        DownloadPercent = null;
        Progress = $"Downloading {label}…";
        try
        {
            using (var download = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                download.CancelAfter(deadline);
                try
                {
                    using var client = Client();
                    using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, download.Token);
                    response.EnsureSuccessStatusCode();
                    await DownloadBodyAsync(response.Content, tmp, label, maxBytes, download.Token);
                    download.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && download.IsCancellationRequested)
                {
                    throw new TimeoutException($"Download took too long for {label}.", ex);
                }
            }
            if (install is not null)
            {
                await install(tmp, ct);
            }
            else
            {
                for (var attempt = 1; ; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        File.Move(tmp, target, overwrite: true);
                        break;
                    }
                    catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
                    {
                        await Task.Delay(500 * attempt, ct); // target briefly open by a reader
                    }
                }
            }
            _logger.LogInformation("Downloaded {Label} to {Target}", label, target);
        }
        finally
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task DownloadBodyAsync(HttpContent content, string path, string label, long maxBytes, CancellationToken ct)
    {
        var total = content.Headers.ContentLength;
        if (total > maxBytes) throw new InvalidDataException($"Download too large for {label}.");
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            idle.CancelAfter(BodyInactivityTimeout);
            await using var src = await content.ReadAsStreamAsync(idle.Token);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            await using var dst = File.Create(path);
            var buffer = new byte[1 << 16];
            long done = 0;
            while (true)
            {
                idle.CancelAfter(BodyInactivityTimeout);
                var read = await src.ReadAsync(buffer.AsMemory(), idle.Token);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (read == 0) return;
                done += read;
                if (done > maxBytes) throw new InvalidDataException($"Download too large for {label}.");
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                DownloadPercent = total is > 0 ? (int)Math.Clamp(done * 100 / total.Value, 0, 100) : null;
                Progress = DownloadPercent is { } percent ? $"Downloading {label}: {percent}%" : $"Downloading {label}: {done / 1_048_576} MB";
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && idle.IsCancellationRequested)
        {
            throw new TimeoutException($"Download stalled for {label}.", ex);
        }
    }
}
