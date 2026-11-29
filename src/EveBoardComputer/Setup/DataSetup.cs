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
    private const string VoiceBaseUrl = "https://huggingface.co/rhasspy/piper-voices/resolve/main/en/";

    /// <summary>Voices offered for download: name → (path under VoiceBaseUrl, model SHA-256, config SHA-256).</summary>
    public static readonly IReadOnlyDictionary<string, (string Path, string ModelSha, string ConfigSha)> Voices =
        new Dictionary<string, (string, string, string)>
        {
            ["en_GB-jenny_dioco-medium"] = ("en_GB/jenny_dioco/medium/", "62ba183a504cfcd8816ec1b50ee856ed318ccc9dd22fd0bedd7d839c95dfa20e", "2d28804145e37cf6b277d17417769a2c84f6e4157273678dfe495240cc6e00e9"),
            ["en_GB-alan-medium"] = ("en_GB/alan/medium/", "0a309668932205e762801f1efc2736cd4b0120329622adf62be09e56339d3330", "c0f0d124e5895c00e7c03b35dcc8287f319a6998a365b182deb5c8e752ee8c1e"),
            ["en_US-amy-medium"] = ("en_US/amy/medium/", "cf9ccdec59f05adee47173f6fb4d89e8b0c5f30c178748d2572fe4efd1d2724c", "27490c2197e3e7b566b051fc0b1dae21200e72b44c209731419effdbbe0789e5"),
            ["en_US-lessac-medium"] = ("en_US/lessac/medium/", "5efe09e69902187827af646e1a6e9d269dee769f9877d17b16b1b46eeaaf019f", "efe19c417bed055f2d69908248c6ba650fa135bc868b0e6abb3da181dab690a0"),
        };

    private readonly SdeService _sde;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<DataSetup> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public DataSetup(SdeService sde, IHttpClientFactory http, ILogger<DataSetup> logger)
    {
        _sde = sde;
        _http = http;
        _logger = logger;
    }

    /// <summary>Human-readable progress of the current download, if any.</summary>
    public string? Progress { get; private set; }

    public bool SdeInstalled => File.Exists(_sde.ZipPath);
    public bool StaticsInstalled => File.Exists(Path.Combine(DataPaths.Wormholes, "system_static.csv"))
                                    && WormholeData.Files.All(f => File.Exists(Path.Combine(DataPaths.Wormholes, f)));
    public bool PiperInstalled => File.Exists(Path.Combine(DataPaths.Piper, "piper", "piper.exe"));
    public IEnumerable<string> InstalledVoices => Directory.Exists(Path.Combine(DataPaths.Piper, "voices"))
        ? Directory.GetFiles(Path.Combine(DataPaths.Piper, "voices"), "*.onnx").Select(Path.GetFileNameWithoutExtension).OfType<string>()
        : [];

    private HttpClient Client() => _http.CreateClient(nameof(DataSetup));

    /// <summary>Download whatever required data is missing (SDE, wormhole statics). Safe to call repeatedly.</summary>
    public async Task EnsureRequiredAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!SdeInstalled)
                await DownloadSdeCoreAsync(ct);
            if (!StaticsInstalled)
                await DownloadStaticsCoreAsync(ct);
        }
        finally
        {
            Progress = null;
            _lock.Release();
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
        await DownloadAsync(SdeZipUrl, _sde.ZipPath, "CCP static data", null, ct);
        _sde.Invalidate();
        Progress = "Building static data cache…";
        await _sde.GetAsync(ct);
    }

    private async Task DownloadStaticsCoreAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(DataPaths.Wormholes);
        await DownloadAsync(StaticsUrl, Path.Combine(DataPaths.Wormholes, "system_static.csv"), "wormhole statics", null, ct);
        await DownloadAsync(StaticsLicenseUrl, Path.Combine(DataPaths.Wormholes, "PATHFINDER-LICENSE.txt"), "wormhole statics license", null, ct);
        foreach (var file in WormholeData.Files)
            await DownloadAsync($"{WormholeSystemsBase}data/static/{file}", Path.Combine(DataPaths.Wormholes, file), $"wormhole data ({file})", null, ct);
        await DownloadAsync($"{WormholeSystemsBase}LICENSE", Path.Combine(DataPaths.Wormholes, "WORMHOLESYSTEMS-LICENSE.txt"), "wormhole data license", null, ct);
    }

    /// <summary>
    /// The danger baseline from CCP's latest Monthly Economic Report (published mid-month for the
    /// previous month). Skips the 70 MB download when the newest report is already in use.
    /// </summary>
    public async Task<string?> RefreshDangerBaselineAsync(CancellationToken ct)
    {
        var current = DangerBaseline.Load();
        foreach (var back in new[] { 1, 2 })
        {
            var month = DateTime.UtcNow.AddMonths(-back).ToString("yyyyMM");
            if (current?.Month == month) return month;
            var url = $"https://web.ccpgamescdn.com/aws/community/EVEOnline_MER_{month}.zip";
            using (var head = new HttpRequestMessage(HttpMethod.Head, url))
            using (var response = await Client().SendAsync(head, ct))
                if (!response.IsSuccessStatusCode) continue;
            await _lock.WaitAsync(ct);
            var zip = Path.Combine(DataPaths.Root, "mer.zip");
            try
            {
                await DownloadAsync(url, zip, $"CCP economic report {month}", null, ct);
                Progress = "Building the danger baseline…";
                var baseline = await Task.Run(() => DangerBaseline.FromMerZip(zip, month), ct);
                baseline.Save();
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
            Directory.CreateDirectory(Path.Combine(DataPaths.Piper, "voices"));
            if (!PiperInstalled)
            {
                var zip = Path.Combine(DataPaths.Piper, "piper.zip");
                await DownloadAsync(PiperZipUrl, zip, "Piper voice engine", PiperZipSha256, ct);
                ZipFile.ExtractToDirectory(zip, DataPaths.Piper, overwriteFiles: true);
                File.Delete(zip);
            }
            var model = Path.Combine(DataPaths.Piper, "voices", voice + ".onnx");
            if (!File.Exists(model))
            {
                await DownloadAsync($"{VoiceBaseUrl}{v.Path}{voice}.onnx", model, $"voice {voice}", v.ModelSha, ct);
                await DownloadAsync($"{VoiceBaseUrl}{v.Path}{voice}.onnx.json", model + ".json", $"voice {voice} config", v.ConfigSha, ct);
            }
        }
        finally
        {
            Progress = null;
            _lock.Release();
        }
    }

    /// <summary>Stream a file to disk via a temp name, reporting progress, verifying SHA-256 when given.</summary>
    private async Task DownloadAsync(string url, string target, string label, string? sha256, CancellationToken ct)
    {
        // Unique per process: the tray and Claude's instance may both be downloading
        var tmp = $"{target}.{Environment.ProcessId}.download";
        try
        {
        using (var response = await Client().GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            await using var src = await response.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(tmp);
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                Progress = total is > 0 ? $"Downloading {label}: {done * 100 / total}%" : $"Downloading {label}: {done / 1_048_576} MB";
            }
        }
        if (sha256 is not null)
        {
            await using var f = File.OpenRead(tmp);
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
            if (hash != sha256)
            {
                throw new InvalidDataException($"{label}: checksum mismatch (got {hash}); the download was rejected.");
            }
        }
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tmp, target, overwrite: true);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5)
            {
                await Task.Delay(500 * attempt, ct); // target briefly open by a reader
            }
        }
        _logger.LogInformation("Downloaded {Label} to {Target}", label, target);
        }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
