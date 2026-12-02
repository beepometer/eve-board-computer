using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using EveBoardComputer.Services;
using ICSharpCode.SharpZipLib.BZip2;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

internal sealed class KokoroModel(string folder, IHttpClientFactory httpFactory, ILogger logger, TimeProvider? time = null)
{
    internal const string Name = "kokoro-int8-multi-lang-v1_0";
    internal const string Url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/" + Name + ".tar.bz2";
    internal const string Sha256 = "72c347230107ef8a31098ec4d468a605244beef5f1ed00db97efa13518800653";
    internal const long ArchiveSize = 132353410;

    private readonly string _voices = Path.Combine(folder, "voices");
    private readonly InstallRetry _extraction = new(time ?? TimeProvider.System, "extraction");
    private readonly InstallRetry _verification = new(time ?? TimeProvider.System, "archive verification");
    internal bool ArchiveRetryExhausted => _verification.Exhausted;
    internal TimeSpan ArchiveRetryDelay => _verification.Delay;
    internal const string InstallName = Name + "-72c347230107";
    internal readonly record struct ModelFile(string Path, long Size, string Hash);
    private static readonly Lazy<ModelFile[]> Manifest = new(ReadManifest);

    internal async Task<string> EnsureAsync(CancellationToken ct)
    {
        var installed = Path.Combine(_voices, InstallName);
        DataPathOptions.CreatePrivateDirectory(_voices);
        // Keep the resumable download and installation single-writer across processes.
        using var installLock = LockInstallation(_voices);
        RemoveStagingDirectories(_voices, logger);
        if (File.Exists(Path.Combine(installed, ".verified")) && VerifyFiles(installed, Manifest.Value, ct))
            return installed;

        _extraction.Check();
        _verification.Check();
        var partial = Path.Combine(_voices, InstallName + ".tar.bz2.part");
        await DownloadAsync(partial, ct);
        string digest;
        await using (var archive = File.OpenRead(partial))
            digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(archive, ct));
        if (digest != Sha256)
        {
            _verification.Failed();
            File.Delete(partial);
            throw new InvalidDataException("The Kokoro archive failed SHA-256 verification.");
        }
        _verification.Reset();

        logger.LogInformation("Kokoro model archive verified. Extracting to {Folder}", _voices);
        // Stage on the same volume so the finished model can be published with a directory rename.
        var stage = Path.Combine(_voices, InstallName + "-" + Guid.NewGuid().ToString("N") + ".tmp");
        _extraction.Run(() =>
        {
            try
            {
                DataPathOptions.CreatePrivateDirectory(stage);
                using (var archive = File.OpenRead(partial))
                using (var bzip = new BZip2InputStream(archive))
                    Extract(bzip, stage, ct);

                var model = Path.Combine(stage, Name);
                if (!VerifyFiles(model, Manifest.Value, ct))
                    throw new InvalidDataException("The extracted Kokoro model failed verification.");
                File.WriteAllText(Path.Combine(model, ".verified"), Sha256);
                ct.ThrowIfCancellationRequested();
                if (Directory.Exists(installed)) Directory.Delete(installed, recursive: true);
                Directory.Move(model, installed);
            }
            finally { RemoveStagingDirectory(stage, logger); }
        });
        File.Delete(partial);
        logger.LogInformation("Kokoro model installed at {Folder}", installed);
        return installed;
    }

    internal static void CleanOrphans(string folder, ILogger logger)
    {
        var voices = Path.Combine(folder, "voices");
        try
        {
            if (!Directory.Exists(voices)) return;
            using var installLock = LockInstallation(voices);
            RemoveStagingDirectories(voices, logger);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not clean Kokoro staging folders");
        }
    }

    private static FileStream LockInstallation(string voices)
        => File.Open(Path.Combine(voices, InstallName + ".lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);

    private static void RemoveStagingDirectories(string voices, ILogger logger)
    {
        foreach (var path in Directory.EnumerateDirectories(voices, InstallName + "-*.tmp"))
        {
            var name = Path.GetFileName(path);
            if (Guid.TryParseExact(name.AsSpan(InstallName.Length + 1, name.Length - InstallName.Length - 5), "N", out _))
                RemoveStagingDirectory(path, logger);
        }
    }

    private static void RemoveStagingDirectory(string path, ILogger logger)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not remove Kokoro staging folder {Folder}", path);
        }
    }

    // Generated from the pinned archive, including all of the eSpeak data files.
    private static ModelFile[] ReadManifest()
    {
        using var reader = new StreamReader(typeof(KokoroModel).Assembly.GetManifestResourceStream("kokoro-model-manifest.tsv")!);
        var files = new List<ModelFile>();
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            files.Add(new ModelFile(fields[2], long.Parse(fields[1], CultureInfo.InvariantCulture), fields[0]));
        }
        return files.ToArray();
    }

    internal static bool VerifyFiles(string path, IReadOnlyList<ModelFile> files, CancellationToken ct)
    {
        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                using var stream = File.OpenRead(Path.Combine(path, file.Path));
                if (stream.Length != file.Size || Convert.ToHexStringLower(SHA256.HashData(stream)) != file.Hash)
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // The installer lock protects this state. A restart permits three more attempts.
    internal sealed class InstallRetry(TimeProvider time, string stage)
    {
        private const int MaxAttempts = 3;
        private int _failures;
        private long _lastFailure;

        internal bool Exhausted => _failures >= MaxAttempts;
        internal TimeSpan Delay => _failures == 0 ? TimeSpan.Zero :
            TimeSpan.FromSeconds(30 * (1 << (_failures - 1))) - time.GetElapsedTime(_lastFailure);

        internal void Check()
        {
            if (Exhausted)
                throw new InvalidOperationException($"Kokoro {stage} retry limit reached for this session.");
            if (Delay > TimeSpan.Zero)
                throw new InvalidOperationException($"Kokoro {stage} retry is waiting for backoff.");
        }

        internal void Reset() => _failures = 0;

        internal void Failed()
        {
            _failures++;
            _lastFailure = time.GetTimestamp();
        }

        internal void Run(Action extract)
        {
            Check();
            try
            {
                extract();
                Reset();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Failed();
                throw;
            }
        }
    }

    private async Task DownloadAsync(string path, CancellationToken ct)
    {
        var offset = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (offset == ArchiveSize) return;
        using var http = ThirdPartyHttp.Create(httpFactory);
        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        if (offset is > 0 and < ArchiveSize)
            request.Headers.Range = new RangeHeaderValue(offset, null);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var transfer = timeout.Token;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, transfer);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && request.Headers.Range is not null)
            File.Delete(path);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = response.Content.Headers.ContentRange;
            if (request.Headers.Range is null || range?.From != offset ||
                range.To != ArchiveSize - 1 || range.Length != ArchiveSize)
                throw new InvalidDataException("The server returned an unexpected Kokoro download range.");
        }
        else
        {
            offset = 0;
        }

        logger.LogInformation("Downloading Kokoro model ({Downloaded}/{Total} bytes)", offset, ArchiveSize);
        await using var source = await response.Content.ReadAsStreamAsync(transfer);
        await using var output = new FileStream(path, offset == 0 ? FileMode.Create : FileMode.Append,
            FileAccess.Write, FileShare.None, bufferSize: 1, useAsync: true);
        var buffer = new byte[128 * 1024];
        var nextLog = offset + 16 * 1024 * 1024;
        int count;
        while ((count = await source.ReadAsync(buffer, transfer)) != 0)
        {
            if (offset + count > ArchiveSize) throw new InvalidDataException("The Kokoro download exceeds its expected size.");
            await output.WriteAsync(buffer.AsMemory(0, count), transfer);
            offset += count;
            if (offset < nextLog) continue;
            logger.LogInformation("Downloading Kokoro model ({Downloaded}/{Total} bytes)", offset, ArchiveSize);
            nextLog = offset + 16 * 1024 * 1024;
        }
        if (offset != ArchiveSize) throw new IOException("The Kokoro download ended early.");
        logger.LogInformation("Kokoro download complete ({Downloaded} bytes)", offset);
    }

    internal static void Extract(Stream tar, string stage, CancellationToken ct)
    {
        using var reader = new TarReader(tar, leaveOpen: true);
        var buffer = new byte[128 * 1024];
        while (reader.GetNextEntry() is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            var name = entry.Name.TrimEnd('/');
            if ((name != Name && !name.StartsWith(Name + "/", StringComparison.Ordinal)) ||
                name.Contains('\\') || name.Contains(':') ||
                name.Split('/').Any(part => part is "" or "." or ".." || part != part.TrimEnd(' ', '.')))
                throw new InvalidDataException($"Invalid Kokoro archive path: {entry.Name}");

            var path = Path.Combine(stage, name);
            if (entry.EntryType == TarEntryType.Directory)
            {
                Directory.CreateDirectory(path);
                continue;
            }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                throw new InvalidDataException($"Unsupported Kokoro archive entry: {entry.EntryType}");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write);
            if (entry.DataStream is not { } source) continue;
            int count;
            while ((count = source.Read(buffer)) != 0)
            {
                ct.ThrowIfCancellationRequested();
                file.Write(buffer, 0, count);
            }
        }
    }
}
