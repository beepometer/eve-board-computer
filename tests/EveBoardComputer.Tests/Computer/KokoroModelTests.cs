using System.Formats.Tar;
using System.Net;
using System.Net.Http.Headers;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Computer;

public sealed class KokoroModelTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("evebc-model-test-");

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
