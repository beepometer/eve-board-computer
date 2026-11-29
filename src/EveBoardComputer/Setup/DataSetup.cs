using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using EveBoardComputer.Sde;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Setup;

/// <summary>
/// First-run and update downloads: CCP's static data export, the wormhole
/// statics table, and (optional, user-initiated) the Piper neural voice.
/// Third-party binaries and voices are checked against pinned SHA-256 hashes.
/// </summary>
public sealed class DataSetup
{
    private const string SdeLatestInfo = "https://developers.eveonline.com/static-data/tranquility/latest.jsonl";
    private const string SdeZipUrl = "https://developers.eveonline.com/static-data/eve-online-static-data-latest-jsonl.zip";
    private const string StaticsUrl = "https://raw.githubusercontent.com/exodus4d/pathfinder/master/export/csv/system_static.csv";
    private const string StaticsLicenseUrl = "https://raw.githubusercontent.com/exodus4d/pathfinder/master/LICENSE";
    // WormholeSystems (MIT): wormhole systems, types, effects and signature sites, maintained in 2026
    private const string WormholeSystemsBase = "https://raw.githubusercontent.com/wormholesystems/wormholesystems/main/";

    private const string PiperZipUrl = "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip";
    private const string PiperZipSha256 = "f3c58906402b24f3a96d92145f58acba6d86c9b5db896d207f78dc80811efcea";

    /// <summary>
    /// The rhasspy/piper-voices commit the voices are downloaded from (the v1.0.0 tag), never "main":
    /// on 2026-11-09 jenny_dioco and amy were retrained on main with diphthong phonemes ("aɪ") that the
    /// pinned Piper 2023.11.14-2 cannot read ("is not a single codepoint"). Models and configs at this
    /// commit are the ones that Piper build speaks with.
    /// </summary>
    internal const string VoiceRevision = "375a0fe641dea077c2a47b4e9a056d6da521eed3";
    private const string VoiceBaseUrl = $"https://huggingface.co/rhasspy/piper-voices/resolve/{VoiceRevision}/en/";

    /// <summary>A downloadable voice: its folder under the voice repository and the SHA-256 of the model and its config at <see cref="VoiceRevision"/>.</summary>
    public sealed record PiperVoiceFiles(string Path, string ModelSha, string ConfigSha);

    /// <summary>Voices offered for download (all verified with the pinned Piper build).</summary>
    public static readonly IReadOnlyDictionary<string, PiperVoiceFiles> Voices = new Dictionary<string, PiperVoiceFiles>
    {
        ["en_GB-jenny_dioco-medium"] = new("en_GB/jenny_dioco/medium/", "469c630d209e139dd392a66bf4abde4ab86390a0269c1e47b4e5d7ce81526b01", "a9a7a93a317c9a3cb6563e37eb057df9ef09c06188a8a4341b0fcb58cba54dd4"),
        ["en_GB-alan-medium"] = new("en_GB/alan/medium/", "0a309668932205e762801f1efc2736cd4b0120329622adf62be09e56339d3330", "c0f0d124e5895c00e7c03b35dcc8287f319a6998a365b182deb5c8e752ee8c1e"),
        ["en_US-amy-medium"] = new("en_US/amy/medium/", "b3a6e47b57b8c7fbe6a0ce2518161a50f59a9cdd8a50835c02cb02bdd6206c18", "95a23eb4d42909d38df73bb9ac7f45f597dbfcde2d1bf9526fdeaf5466977d77"),
        ["en_US-lessac-medium"] = new("en_US/lessac/medium/", "5efe09e69902187827af646e1a6e9d269dee769f9877d17b16b1b46eeaaf019f", "efe19c417bed055f2d69908248c6ba650fa135bc868b0e6abb3da181dab690a0"),
    };

    /// <summary>Download address of a voice file at the pinned revision.</summary>
    internal static string VoiceUrl(string voice, string extension) => VoiceUrl(voice, extension, Voices[voice]);

    private static string VoiceUrl(string voice, string extension, PiperVoiceFiles pins) => $"{VoiceBaseUrl}{pins.Path}{voice}{extension}";

    private readonly record struct VoiceFileStamp(long Length, DateTime Written, DateTime Created)
    {
        public static VoiceFileStamp Read(string path)
        {
            var file = new FileInfo(path);
            return new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,
        (PiperVoiceFiles Pins, VoiceFileStamp Model, VoiceFileStamp Config, bool Current)> VoiceChecks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when the model and its config both match the pinned release.</summary>
    public static bool VoiceCurrent(string folder, string voice)
        => Voices.TryGetValue(voice, out var pins) && VoiceCurrent(folder, voice, pins);

    internal static bool VoiceCurrent(string folder, string voice, PiperVoiceFiles pins)
    {
        var model = Path.Combine(folder, "voices", voice + ".onnx");
        var config = model + ".json";
        try
        {
            var modelStamp = VoiceFileStamp.Read(model);
            var configStamp = VoiceFileStamp.Read(config);
            if (VoiceChecks.TryGetValue(config, out var seen)
                && seen.Pins == pins && seen.Model == modelStamp && seen.Config == configStamp)
                return seen.Current;

            var current = HasHash(config, pins.ConfigSha) && HasHash(model, pins.ModelSha);
            if (VoiceFileStamp.Read(model) != modelStamp || VoiceFileStamp.Read(config) != configStamp) return false;
            VoiceChecks[config] = (pins, modelStamp, configStamp, current);
            return current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }

        static bool HasHash(string path, string expected)
        {
            using var file = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(file)) == expected;
        }
    }

    private readonly SdeService _sde;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<DataSetup> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly DataPathOptions _paths;

    /// <param name="caches">Data-set caches to reset after an update of their kind (see <see cref="Updated"/>).</param>
    /// <param name="paths">The data folder; null = <see cref="DataPaths.Current"/>.</param>
    public DataSetup(SdeService sde, IHttpClientFactory http, ILogger<DataSetup> logger,
        IEnumerable<IStaticDataCache>? caches = null, DataPathOptions? paths = null)
    {
        _sde = sde;
        _http = http;
        _logger = logger;
        _paths = paths ?? DataPaths.Current;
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
    public string? DownloadProblem { get; private set; }
    internal TimeSpan BodyInactivityTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public bool SdeInstalled => _sde.HasArchive;
    internal int? SdeBuild => _sde.LoadedBuild;
    public bool StaticsInstalled => File.Exists(Path.Combine(_paths.Wormholes, "system_static.csv"))
                                    && WormholeData.Files.All(f => File.Exists(Path.Combine(_paths.Wormholes, f)));
    public bool PiperInstalled => File.Exists(Path.Combine(_paths.Piper, "piper", "piper.exe"));
    /// <summary>Known voices installed at the pinned revision (one from another revision counts as not installed: it is downloaded again).</summary>
    public IEnumerable<string> InstalledVoices => Voices.Keys.Where(v => VoiceCurrent(_paths.Piper, v));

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

    /// <summary>Latest SDE build CCP publishes.</summary>
    public async Task<int> LatestSdeBuildAsync(CancellationToken ct)
    {
        var text = await Client().GetStringAsync(SdeLatestInfo, ct);
        using var doc = JsonDocument.Parse(text.Split('\n')[0]);
        return doc.RootElement.GetProperty("buildNumber").GetInt32();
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

    /// <summary>One download at a time (first-run setup, tray, Claude's eve_sde_update).</summary>
    private async Task LockedAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try { await work(ct); }
        finally
        {
            Progress = null;
            _lock.Release();
        }
    }

    private async Task DownloadSdeCoreAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_sde.ZipPath)!);
        await DownloadAsync(SdeZipUrl, _sde.ZipPath, "CCP static data", null, ct, async (archive, stop) =>
        {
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
        Directory.CreateDirectory(_paths.Wormholes);
        await DownloadAsync(StaticsUrl, Path.Combine(_paths.Wormholes, "system_static.csv"), "wormhole statics", null, ct);
        await DownloadAsync(StaticsLicenseUrl, Path.Combine(_paths.Wormholes, "PATHFINDER-LICENSE.txt"), "wormhole statics license", null, ct);
        foreach (var file in WormholeData.Files)
            await DownloadAsync($"{WormholeSystemsBase}data/static/{file}", Path.Combine(_paths.Wormholes, file), $"wormhole data ({file})", null, ct);
        await DownloadAsync($"{WormholeSystemsBase}LICENSE", Path.Combine(_paths.Wormholes, "WORMHOLESYSTEMS-LICENSE.txt"), "wormhole data license", null, ct);
        RaiseUpdated(StaticDataKind.Wormholes);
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
            var month = DateTime.UtcNow.AddMonths(-back).ToString("yyyyMM");
            if (current?.Month == month) return month;
            var url = $"https://web.ccpgamescdn.com/aws/community/EVEOnline_MER_{month}.zip";
            using (var head = new HttpRequestMessage(HttpMethod.Head, url))
            using (var response = await Client().SendAsync(head, ct))
                if (!response.IsSuccessStatusCode) continue;
            await _lock.WaitAsync(ct);
            var zip = Path.Combine(_paths.Root, "mer.zip");
            try
            {
                await DownloadAsync(url, zip, $"CCP economic report {month}", null, ct);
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

    /// <summary>Install the Piper engine and one voice (user-initiated; hashes verified).</summary>
    public async Task InstallPiperAsync(string voice, CancellationToken ct)
    {
        if (!Voices.TryGetValue(voice, out var v))
            throw new ArgumentException($"Unknown voice '{voice}'. Known: {string.Join(", ", Voices.Keys)}.");
        await _lock.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.Combine(_paths.Piper, "voices"));
            if (!PiperInstalled)
            {
                var zip = Path.Combine(_paths.Piper, "piper.zip");
                await DownloadAsync(PiperZipUrl, zip, "Piper voice engine", PiperZipSha256, ct);
                ZipFile.ExtractToDirectory(zip, _paths.Piper, overwriteFiles: true);
                File.Delete(zip);
            }
            await DownloadVoiceCoreAsync(voice, v, ct);
        }
        finally
        {
            Progress = null;
            _lock.Release();
        }
    }

    /// <summary>
    /// Replace an installed voice that is not the pinned revision (an earlier download from "main"
    /// crashes the pinned Piper). Runs without the pilot: only for a voice they already installed.
    /// True when the voice was downloaded again.
    /// </summary>
    public Task<bool> RepairVoiceAsync(string voice, CancellationToken ct)
        => Voices.TryGetValue(voice, out var pins) ? RepairVoiceAsync(voice, pins, ct) : Task.FromResult(false);

    internal async Task<bool> RepairVoiceAsync(string voice, PiperVoiceFiles pins, CancellationToken ct)
    {
        if (!PiperInstalled || !File.Exists(Path.Combine(_paths.Piper, "voices", voice + ".onnx"))) return false;
        await _lock.WaitAsync(ct);
        try
        {
            if (VoiceCurrent(_paths.Piper, voice, pins)) return false;
            _logger.LogInformation("Piper voice {Voice} failed verification; downloading it again", voice);
            await DownloadVoiceCoreAsync(voice, pins, ct);
            return true;
        }
        finally
        {
            Progress = null;
            _lock.Release();
        }
    }

    private async Task DownloadVoiceCoreAsync(string voice, PiperVoiceFiles pins, CancellationToken ct)
    {
        if (VoiceCurrent(_paths.Piper, voice, pins)) return;
        var model = Path.Combine(_paths.Piper, "voices", voice + ".onnx");
        await DownloadAsync(VoiceUrl(voice, ".onnx", pins), model, $"voice {voice}", pins.ModelSha, ct);
        await DownloadAsync(VoiceUrl(voice, ".onnx.json", pins), model + ".json", $"voice {voice} config", pins.ConfigSha, ct);
    }

    /// <summary>Stream a file to disk via a temp name, reporting progress, verifying SHA-256 when given.</summary>
    private async Task DownloadAsync(string url, string target, string label, string? sha256, CancellationToken ct,
        Func<string, CancellationToken, Task>? install = null)
    {
        // The tray and Claude's instance may both be downloading.
        var tmp = $"{target}.{Environment.ProcessId}.{Guid.NewGuid():N}.download";
        DownloadProblem = null;
        Progress = $"Downloading {label}…";
        try
        {
            using var client = Client();
            using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await DownloadBodyAsync(response.Content, tmp, label, ct);
            }
            if (sha256 is not null)
            {
                await using var f = File.OpenRead(tmp);
                var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
                if (hash != sha256)
                    throw new InvalidDataException($"{label}: checksum mismatch (got {hash}); the download was rejected.");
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

    private async Task DownloadBodyAsync(HttpContent content, string path, string label, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            idle.CancelAfter(BodyInactivityTimeout);
            await using var src = await content.ReadAsStreamAsync(idle.Token);
            idle.CancelAfter(Timeout.InfiniteTimeSpan);
            await using var dst = File.Create(path);
            var total = content.Headers.ContentLength;
            var buffer = new byte[1 << 16];
            long done = 0;
            while (true)
            {
                idle.CancelAfter(BodyInactivityTimeout);
                var read = await src.ReadAsync(buffer.AsMemory(), idle.Token);
                idle.CancelAfter(Timeout.InfiniteTimeSpan);
                if (read == 0) return;
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                Progress = total is > 0 ? $"Downloading {label}: {done * 100 / total}%" : $"Downloading {label}: {done / 1_048_576} MB";
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && idle.IsCancellationRequested)
        {
            var problem = $"Download stalled for {label}. Retry from Data.";
            DownloadProblem = problem;
            throw new TimeoutException(problem, ex);
        }
    }
}
