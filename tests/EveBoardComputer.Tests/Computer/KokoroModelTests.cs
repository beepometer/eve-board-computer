using System.Formats.Tar;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EveBoardComputer.Tests.Computer;

public sealed class KokoroModelTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("evebc-model-test-");

    [Fact]
    public async Task FirstArchiveHashMismatchIsLoggedAtWarning()
    {
        var voices = _folder.CreateSubdirectory("voices");
        var partial = Path.Combine(voices.FullName, KokoroModel.InstallName + ".tar.bz2.part");
        using (var stream = File.Create(partial)) stream.SetLength(KokoroModel.ArchiveSize);
        var logPath = Path.Combine(_folder.FullName, "test.log");
        using var logger = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Warning)
            .AddProvider(new FileLoggerProvider(logPath)));
        using var transport = new DownloadStub(_ => throw new InvalidOperationException("Unexpected download"));
        using var synth = new KokoroSynthesizer(new ComputerOptions { DataPath = _folder.FullName }, transport,
            logger.CreateLogger<KokoroSynthesizer>());

        Assert.False(await synth.PrepareAsync());

        Assert.False(File.Exists(partial));
        var warning = Assert.Single(File.ReadAllLines(logPath));
        Assert.Contains("[Warning]", warning);
        Assert.Contains("The Kokoro archive failed SHA-256 verification.", warning);
    }

    [Fact]
    public async Task HashMismatchesBackOffAndStopBeforeAnotherDownload()
    {
        var time = new FakeTimeProvider();
        var voices = Directory.CreateDirectory(Path.Combine(_folder.FullName, "voices"));
        var partial = Path.Combine(voices.FullName, KokoroModel.InstallName + ".tar.bz2.part");
        var requests = 0;
        using var transport = new DownloadStub(request =>
        {
            requests++;
            Assert.Equal($"bytes={KokoroModel.ArchiveSize - 1}-", request.Headers.Range?.ToString());
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([0]) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(KokoroModel.ArchiveSize - 1,
                KokoroModel.ArchiveSize - 1, KokoroModel.ArchiveSize);
            return response;
        });
        var model = new KokoroModel(_folder.FullName, transport, NullLogger.Instance, time);

        await RejectArchive();
        time.Advance(TimeSpan.FromSeconds(29));
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.EnsureAsync(default));
        time.Advance(TimeSpan.FromSeconds(1));
        await RejectArchive();
        time.Advance(TimeSpan.FromSeconds(59));
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.EnsureAsync(default));
        time.Advance(TimeSpan.FromSeconds(1));
        await RejectArchive();
        time.Advance(TimeSpan.FromHours(1));
        Assert.True(model.ArchiveRetryExhausted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => model.EnsureAsync(default));
        Assert.Equal(3, requests);

        async Task RejectArchive()
        {
            using (var stream = File.Create(partial)) stream.SetLength(KokoroModel.ArchiveSize - 1);
            await Assert.ThrowsAsync<InvalidDataException>(() => model.EnsureAsync(default));
            Assert.False(File.Exists(partial));
        }
    }

    [Fact]
    public async Task AnInterruptedDownloadResumesOrRestartsAccordingToTheServerResponse()
    {
        var attempt = 0;
        using var transport = new DownloadStub(request =>
        {
            return ++attempt switch
            {
                1 => Reply(null, HttpStatusCode.OK, [1, 2, 3, 4]),
                2 => Reply(4, HttpStatusCode.PartialContent, [5, 6, 7]),
                3 => Reply(7, HttpStatusCode.OK, [8, 9]),
                _ => throw new InvalidOperationException()
            };

            HttpResponseMessage Reply(long? offset, HttpStatusCode status, byte[] bytes)
            {
                Assert.Equal(offset is { } from ? $"bytes={from}-" : null, request.Headers.Range?.ToString());
                var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) };
                if (status == HttpStatusCode.PartialContent)
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset!.Value,
                        KokoroModel.ArchiveSize - 1, KokoroModel.ArchiveSize);
                return response;
            }
        });
        var model = new KokoroModel(_folder.FullName, transport, NullLogger.Instance);

        await Assert.ThrowsAsync<IOException>(() => model.EnsureAsync(default));
        var partial = Assert.Single(_folder.GetFiles("*.part", SearchOption.AllDirectories));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(partial.FullName));
        await Assert.ThrowsAsync<IOException>(() => model.EnsureAsync(default));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7 }, File.ReadAllBytes(partial.FullName));
        await Assert.ThrowsAsync<IOException>(() => model.EnsureAsync(default));
        Assert.Equal(new byte[] { 8, 9 }, File.ReadAllBytes(partial.FullName));
    }

    [Fact]
    public async Task AVerifiedMarkerDoesNotAllowTruncatedVoicesThroughTheInstaller()
    {
        var installed = Path.Combine(_folder.FullName, "voices", KokoroModel.InstallName);
        Directory.CreateDirectory(Path.Combine(installed, "espeak-ng-data"));
        File.WriteAllText(Path.Combine(installed, ".verified"), KokoroModel.Sha256);
        foreach (var file in new[] { "voices.bin", "model.int8.onnx", "tokens.txt", "espeak-ng-data/phontab" })
            File.WriteAllBytes(Path.Combine(installed, file), [1]);

        using var transport = new DownloadStub(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var model = new KokoroModel(_folder.FullName, transport, NullLogger.Instance);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => model.EnsureAsync(default));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
    }

    [Fact]
    public void ManifestChecksEverySizeAndHashIncludingNestedFiles()
    {
        byte[] data = [1, 2, 3];
        var hash = Convert.ToHexStringLower(SHA256.HashData(data));
        var files = new KokoroModel.ModelFile[] { new("voices.bin", 3, hash), new("espeak-ng-data/phontab", 3, hash) };
        Directory.CreateDirectory(Path.Combine(_folder.FullName, "espeak-ng-data"));
        foreach (var file in files)
            File.WriteAllBytes(Path.Combine(_folder.FullName, file.Path), data);
        Assert.True(KokoroModel.VerifyFiles(_folder.FullName, files, default));

        var phonemes = Path.Combine(_folder.FullName, files[1].Path);
        File.WriteAllBytes(phonemes, [1, 2, 4]);
        Assert.False(KokoroModel.VerifyFiles(_folder.FullName, files, default));
        File.WriteAllBytes(phonemes, data);
        File.WriteAllBytes(Path.Combine(_folder.FullName, files[0].Path), [1, 2]);
        Assert.False(KokoroModel.VerifyFiles(_folder.FullName, files, default));
    }

    [Fact]
    public void StartupRemovesOrphanStagesWhilePreservingAnActiveInstall()
    {
        var voices = Path.Combine(_folder.FullName, "voices");
        var orphan = Directory.CreateDirectory(Path.Combine(voices, $"{KokoroModel.InstallName}-{Guid.NewGuid():N}.tmp"));
        File.WriteAllText(Path.Combine(orphan.FullName, "voices.bin"), "partial");
        var unrelated = Directory.CreateDirectory(Path.Combine(voices, $"{KokoroModel.InstallName}-other.tmp"));

        using (File.Open(Path.Combine(voices, KokoroModel.InstallName + ".lock"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            KokoroModel.CleanOrphans(_folder.FullName, NullLogger.Instance);
            Assert.True(Directory.Exists(orphan.FullName));
        }
        KokoroModel.CleanOrphans(_folder.FullName, NullLogger.Instance);
        Assert.False(Directory.Exists(orphan.FullName));
        Assert.True(Directory.Exists(unrelated.FullName));
    }

    [Fact]
    public void ExtractionBacksOffAndStopsAfterThreeFailures()
    {
        var time = new FakeTimeProvider();
        var retry = new KokoroModel.InstallRetry(time, "extraction");
        var attempts = 0;
        void Extract() => retry.Run(() => { attempts++; throw new IOException("Disk full"); });

        Assert.Throws<IOException>(Extract);
        time.Advance(TimeSpan.FromSeconds(29));
        Assert.Throws<InvalidOperationException>(Extract);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Throws<IOException>(Extract);
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Throws<InvalidOperationException>(Extract);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Throws<IOException>(Extract);
        time.Advance(TimeSpan.FromHours(1));
        Assert.Throws<InvalidOperationException>(Extract);
        Assert.Equal(3, attempts);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("kokoro-int8-multi-lang-v1_0/../../escape")]
    [InlineData("kokoro-int8-multi-lang-v1_0/..\\..\\escape")]
    [InlineData("kokoro-int8-multi-lang-v1_0/file:stream")]
    public void ExtractionRejectsPathsOutsideTheModel(string name)
    {
        using var tar = Archive(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream([1]) });
        Assert.Throws<InvalidDataException>(() => KokoroModel.Extract(tar, _folder.FullName, default));
        Assert.Empty(_folder.EnumerateFileSystemInfos());
    }

    [Fact]
    public void ExtractionRejectsLinksEvenInsideTheModel()
    {
        using var tar = Archive(new PaxTarEntry(TarEntryType.SymbolicLink, $"{KokoroModel.Name}/link") { LinkName = ".." });
        Assert.Throws<InvalidDataException>(() => KokoroModel.Extract(tar, _folder.FullName, default));
    }

    [Fact]
    public void ExtractionWritesRegularFilesInsideTheModel()
    {
        var name = $"{KokoroModel.Name}/espeak-ng-data/phontab";
        using var tar = Archive(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream([1, 2, 3]) });
        KokoroModel.Extract(tar, _folder.FullName, default);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(_folder.FullName, name)));
    }

    private static MemoryStream Archive(TarEntry entry)
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, leaveOpen: true)) writer.WriteEntry(entry);
        tar.Position = 0;
        return tar;
    }

    private sealed class DownloadStub(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(ThirdPartyHttp.Name, name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
