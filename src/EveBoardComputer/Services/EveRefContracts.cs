using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using ICSharpCode.SharpZipLib.BZip2;
using Microsoft.VisualBasic.FileIO;

namespace EveBoardComputer.Services;

/// <summary>One archive per published snapshot, shared by the engine and MCP processes.</summary>
internal sealed class EveRefContracts(HttpClient http, string folder, TimeProvider clock)
{
    private const string Url = "https://data.everef.net/public-contracts/public-contracts-latest.v2.tar.bz2";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan UploadLag = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(2);
    internal sealed record Snapshot(DateTimeOffset At, Dictionary<long, ContractRegion> Regions)
    {
        internal DateTimeOffset NextPublish => At + Interval + UploadLag;
        internal DateTimeOffset Expires => NextPublish + RetryInterval;
    }

    private sealed record State(DateTimeOffset Next, Guid? Archive = null, long? SourceModifiedMillis = null, bool Revalidate = false);
    private readonly SemaphoreSlim _gate = new(1);
    private Snapshot? _loaded;
    private Guid? _generation;
    private string Archive(Guid generation) => Path.Combine(folder, $"contracts-{generation:N}.bz2");

    internal async Task<Snapshot> GetAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(folder);
            using var lease = await LockAsync(ct);
            var path = Path.Combine(folder, "everef.json");
            var previousState = File.Exists(path) ? JsonSerializer.Deserialize<State>(File.ReadAllBytes(path)) : null;
            var now = clock.GetUtcNow();
            if (previousState?.Next > now)
            {
                if (previousState.Archive is not { } cached || previousState.Revalidate)
                    throw new UpstreamUnavailableException("EVE Ref", $"EVE Ref snapshot unavailable until {previousState.Next:HH:mm} UTC.", retryAfter: previousState.Next - now);
                return Load(cached, ct);
            }

            var pending = (previousState ?? new(now)) with { Next = now + RetryInterval };
            Save(pending);
            try { return await RefreshAsync(); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (previousState is null) File.Delete(path);
                else Save(previousState);
                throw;
            }

            async Task<Snapshot> RefreshAsync()
            {
                if (pending.Archive is { } previous && File.Exists(Archive(previous)))
                {
                    using var head = await SendAsync(HttpMethod.Head);
                    var length = head.Content.Headers.ContentLength;
                    var modified = SourceModifiedMillis(head);
                    // The origin timestamp distinguishes replacements even when the compressed size is unchanged.
                    var unchanged = modified.HasValue && pending.SourceModifiedMillis.HasValue
                        ? modified == pending.SourceModifiedMillis
                        : length == new FileInfo(Archive(previous)).Length;
                    if (unchanged)
                    {
                        var data = Load(previous, ct);
                        var next = NextCheck(data);
                        if (head.Headers.CacheControl?.NoStore == true) Forget(pending with { Next = next });
                        else Save(pending with { Next = next, SourceModifiedMillis = modified ?? pending.SourceModifiedMillis,
                            Revalidate = head.Headers.CacheControl?.NoCache ?? pending.Revalidate });
                        return data;
                    }
                }

                using var response = await SendAsync(HttpMethod.Get);
                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                using var stream = new MemoryStream(bytes, writable: false);
                var snapshot = Parse(stream, ct);
                var nextCheck = NextCheck(snapshot);
                if (response.Headers.CacheControl?.NoStore == true)
                {
                    Forget(pending with { Next = nextCheck });
                    return snapshot;
                }

                var id = Guid.NewGuid();
                var archive = Archive(id);
                try
                {
                    await File.WriteAllBytesAsync(archive, bytes, ct);
                    Save(new(nextCheck, id, SourceModifiedMillis(response), response.Headers.CacheControl?.NoCache == true));
                }
                catch { File.Delete(archive); throw; }
                if (pending.Archive is { } old) File.Delete(Archive(old));
                _generation = id;
                return _loaded = snapshot;
            }

            DateTimeOffset NextCheck(Snapshot data)
            {
                var earliest = clock.GetUtcNow() + RetryInterval;
                return data.NextPublish > earliest ? data.NextPublish : earliest;
            }

            async Task<HttpResponseMessage> SendAsync(HttpMethod method)
            {
                using var request = new HttpRequestMessage(method, Url);
                var reply = await http.SendAsync(request, ct);
                if (reply.IsSuccessStatusCode) return reply;
                using (reply)
                {
                    var received = clock.GetUtcNow();
                    var delay = reply.StatusCode == HttpStatusCode.TooManyRequests || (int)reply.StatusCode >= 500 ? Interval : RetryInterval;
                    var retry = reply.Headers.RetryAfter?.Date ?? received + reply.Headers.RetryAfter?.Delta;
                    var next = received + delay;
                    Save(pending with { Next = retry > next ? retry.Value : next });
                    throw new HttpRequestException($"EVE Ref returned HTTP {(int)reply.StatusCode}.", null, reply.StatusCode);
                }
            }

            void Save(State value)
            {
                File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(value));
                File.Move(path + ".tmp", path, true);
            }

            void Forget(State value)
            {
                Save(new(value.Next));
                if (value.Archive is { } oldId) File.Delete(Archive(oldId));
                _loaded = null;
                _generation = null;
            }
        }
        catch (Exception ex) when (ex is BZip2Exception or MalformedLineException or FormatException or OverflowException
            or InvalidDataException or KeyNotFoundException or IndexOutOfRangeException or JsonException)
        {
            throw new UpstreamUnavailableException("EVE Ref", "Could not read the EVE Ref contract snapshot.", inner: ex);
        }
        finally { _gate.Release(); }
    }

    private static long? SourceModifiedMillis(HttpResponseMessage response) =>
        response.Headers.TryGetValues("x-bz-info-src_last_modified_millis", out var values)
            && long.TryParse(values.FirstOrDefault(), CultureInfo.InvariantCulture, out var millis) ? millis : null;

    private Snapshot Load(Guid generation, CancellationToken ct)
    {
        if (_generation == generation && _loaded is not null) return _loaded;
        using var file = File.OpenRead(Archive(generation));
        var snapshot = Parse(file, ct);
        _generation = generation;
        return _loaded = snapshot;
    }

    private async Task<FileStream> LockAsync(CancellationToken ct)
    {
        var path = Path.Combine(folder, "everef.lock");
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when (ex.HResult is 11 or 35 || (ex.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(100, ct);
            }
        }
    }

    private Snapshot Parse(Stream archive, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        using var bz = new BZip2InputStream(archive) { IsStreamOwner = false };
        using var tar = new TarReader(bz);
        var listings = new Dictionary<long, List<PublicContract>>();
        var items = new Dictionary<long, List<ContractItem>>();
        DateTimeOffset? at = null;
        bool hasContracts = false, hasItems = false;
        while (tar.GetNextEntry() is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.DataStream is not { } data) continue;
            switch (entry.Name)
            {
                case "meta.json":
                    using (var meta = JsonDocument.Parse(data))
                        at = meta.RootElement.GetProperty("scrape_end").GetDateTimeOffset();
                    break;
                case "contracts.csv":
                    ReadCsv(data, row =>
                    {
                        var c = new PublicContract
                        {
                            ContractId = row.Long("contract_id"), Type = row["type"], StartLocationId = row.Long("start_location_id"),
                            IssuerId = row.Long("issuer_id"), Price = row.Double("price"), Reward = row.Double("reward"),
                            Buyout = row["buyout"] == "" ? null : row.Double("buyout"), Title = row["title"], Volume = row.Double("volume"),
                            DateIssued = row.Date("date_issued"), DateExpired = row.Date("date_expired")
                        };
                        if (!ContractService.Eligible(c, now)) return;
                        var region = row.Long("region_id");
                        if (!listings.TryGetValue(region, out var list)) listings[region] = list = [];
                        list.Add(c);
                    }, ct);
                    hasContracts = true;
                    break;
                case "contract_items.csv":
                    ReadCsv(data, row =>
                    {
                        var id = row.Long("contract_id");
                        if (!items.TryGetValue(id, out var lines)) items[id] = lines = [];
                        lines.Add(new()
                        {
                            RecordId = row.Long("record_id"), TypeId = row.Long("type_id"), Quantity = row.Long("quantity"),
                            IsIncluded = bool.Parse(row["is_included"]),
                            IsBlueprintCopy = row["is_blueprint_copy"] == "" ? null : bool.Parse(row["is_blueprint_copy"]),
                            MaterialEfficiency = row.OptionalInt("material_efficiency"), Runs = row.OptionalInt("runs")
                        });
                    }, ct);
                    hasItems = true;
                    break;
            }
            if (hasContracts && hasItems && at.HasValue) break;
        }
        if (!hasContracts || !hasItems || at is null) throw new InvalidDataException("Incomplete EVE Ref contract archive.");
        return new(at.Value, listings.ToDictionary(kv => kv.Key, kv => new ContractRegion(kv.Value,
            items, true, false, at, null)));
    }

    private sealed class CsvRow(string[] header)
    {
        private readonly Dictionary<string, int> _columns = header.Select((name, i) => (name, i)).ToDictionary(p => p.name, p => p.i);
        internal string[] Fields = [];
        internal string this[string name] => Fields[_columns[name]];
        internal long Long(string name) => long.Parse(this[name], CultureInfo.InvariantCulture);
        internal double Double(string name) => double.Parse(this[name], CultureInfo.InvariantCulture);
        internal int? OptionalInt(string name) => this[name] == "" ? null : int.Parse(this[name], CultureInfo.InvariantCulture);
        internal DateTime Date(string name) => DateTime.Parse(this[name], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
    }

    private static void ReadCsv(Stream data, Action<CsvRow> consume, CancellationToken ct)
    {
        using var csv = new TextFieldParser(data, Encoding.UTF8, true, leaveOpen: true) { TrimWhiteSpace = false };
        csv.SetDelimiters(",");
        var row = new CsvRow(csv.ReadFields() ?? throw new InvalidDataException("Missing contract CSV header."));
        while (csv.ReadFields() is { } fields)
        {
            ct.ThrowIfCancellationRequested();
            row.Fields = fields;
            consume(row);
        }
    }
}
