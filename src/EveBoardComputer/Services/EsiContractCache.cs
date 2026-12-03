using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using EveBoardComputer.Esi;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Services;

/// <summary>Only the active engine writes region files. MCP reads the last published batch while the engine warms the next.</summary>
internal sealed class EsiContractCache(EsiClient esi, string folder, ILogger logger, TimeSpan spacing)
{
    private const int Batch = 24;
    private readonly ConcurrentDictionary<long, (DateTime Stamp, ContractRegion Data)> _regions = new();
    private readonly Dictionary<long, DateTime> _retry = [];
    private string RegionFile(long region) => Path.Combine(folder, $"esi-{region}.json.gz");

    internal ContractRegion? Read(long region)
    {
        var path = RegionFile(region);
        var stamp = File.GetLastWriteTimeUtc(path);
        if (_regions.TryGetValue(region, out var cached) && cached.Stamp == stamp) return cached.Data;
        if (!File.Exists(path)) return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var gz = new GZipStream(file, CompressionMode.Decompress);
            var data = JsonSerializer.Deserialize<ContractRegion>(gz) ?? throw new InvalidDataException("Empty contract cache.");
            _regions[region] = (stamp, data);
            return data;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not read contract region {Region}", region);
            return cached.Data;
        }
    }

    // A search outside the default hubs (including the pilot's jump radius) gets the same background coverage.
    internal void Request(ContractArea area)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(area);
        var path = Path.Combine(folder, $"area-{Convert.ToHexStringLower(SHA256.HashData(json))}.json");
        if (File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddMinutes(-5)) return;
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(tmp, json);
            File.Move(tmp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not queue contract area");
        }
    }

    internal IEnumerable<ContractArea> RequestedAreas()
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "area-*.json"))
        {
            if (File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddHours(-1))
            {
                File.Delete(path);
                continue;
            }
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (JsonSerializer.Deserialize<ContractArea>(file) is { } area) yield return area;
        }
    }

    internal async Task PrefetchAsync(long region, Func<PublicContract, bool> keep, CancellationToken ct)
    {
        var data = Read(region);
        if (data is null || data.Expires <= DateTimeOffset.UtcNow || !data.Complete && !data.Capped)
        {
            var first = await Page<PublicContract>($"/contracts/public/{region}?page=1", ct);
            if (first?.Data is null) return;
            var listings = new List<PublicContract>(first.Data);
            var capped = first.TotalPages > 60;
            var complete = !capped;
            var observed = first.ModifiedAt ?? first.ObservedAt;
            var expires = FreshUntil(first);
            for (var p = 2; p <= Math.Min(60, first.TotalPages); p++)
            {
                var next = await Page<PublicContract>($"/contracts/public/{region}?page={p}", ct);
                if (next?.Data is null || next.TotalPages != first.TotalPages || next.ModifiedAt != first.ModifiedAt)
                {
                    complete = false;
                    capped = false;
                    break;
                }
                listings.AddRange(next.Data);
                if (FreshUntil(next) < expires) expires = FreshUntil(next);
            }
            var eligible = listings.Where(ContractService.Eligible).DistinctBy(c => c.ContractId).ToList();
            var live = complete || capped ? eligible.Select(c => c.ContractId).ToHashSet() : null;
            data = new(eligible, data?.Items.Where(kv => KeepContents(kv.Key)).ToDictionary() ?? [],
                complete, capped, observed, expires) { CappedContents = data?.CappedContents.Where(KeepContents).ToHashSet() ?? [] };
            Publish(region, data);

            bool KeepContents(long id) => live is null || live.Contains(id);
        }

        foreach (var id in _retry.Where(kv => kv.Value <= DateTime.UtcNow).Select(kv => kv.Key).ToArray()) _retry.Remove(id);
        var missing = data.Listings.Where(c => ContractService.Eligible(c) && keep(c) && !data.Items.ContainsKey(c.ContractId)
                && !data.CappedContents.Contains(c.ContractId) && !_retry.ContainsKey(c.ContractId))
            .OrderByDescending(c => c.DateIssued).Take(Batch);
        var items = new Dictionary<long, List<ContractItem>>(data.Items);
        var caps = new HashSet<long>(data.CappedContents);
        foreach (var c in missing)
        {
            var (lines, capped) = await Contents(c.ContractId, ct);
            if (capped) caps.Add(c.ContractId);
            else if (lines is not null) items[c.ContractId] = lines;
            else _retry[c.ContractId] = DateTime.UtcNow.AddMinutes(15);
        }
        if (items.Count != data.Items.Count || caps.Count != data.CappedContents.Count)
            Publish(region, data with { Items = items, CappedContents = caps });
    }

    private static DateTimeOffset? FreshUntil(EsiPage<List<PublicContract>> page)
        => page.FreshUntil ?? page.ExpiresAt ?? page.ObservedAt?.AddMinutes(30);

    private async Task<EsiPage<List<T>>?> Page<T>(string endpoint, CancellationToken ct)
    {
        await Task.Delay(spacing, ct);
        return await CharacterDataService.TryReadAsync(() => esi.GetPageAsync<List<T>>(endpoint, ct), ct);
    }

    private async Task<(List<ContractItem>? Lines, bool Capped)> Contents(long id, CancellationToken ct)
    {
        var endpoint = $"/contracts/public/items/{id}";
        await Task.Delay(spacing, ct);
        EsiPage<List<ContractItem>> first;
        try { first = await esi.GetPageAsync<List<ContractItem>>(endpoint, ct); }
        catch (EsiApiException ex) when (ex.StatusCode is 403 or 404) { return ([], false); }
        catch (Exception ex) when (CharacterDataService.IsReadFailure(ex, ct)) { return (null, false); }
        if (first.TotalPages > 20) return (null, true);
        if (first.Data is null) return (first.ObservedAt is null ? [] : null, false);
        var lines = new List<ContractItem>(first.Data);
        for (var p = 2; p <= first.TotalPages; p++)
        {
            var next = await Page<ContractItem>($"{endpoint}?page={p}", ct);
            if (next?.Data is null || next.TotalPages != first.TotalPages || next.ModifiedAt != first.ModifiedAt) return (null, false);
            lines.AddRange(next.Data);
        }
        return (lines.Where(i => i.RecordId > 0).GroupBy(i => i.RecordId).Any(g => g.Count() > 1) ? null : lines, false);
    }

    private void Publish(long region, ContractRegion data)
    {
        var path = RegionFile(region);
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(folder);
            using (var file = File.Create(tmp))
            using (var gz = new GZipStream(file, CompressionLevel.Fastest)) JsonSerializer.Serialize(gz, data);
            File.Move(tmp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not save contract region {Region}", region);
        }
        _regions[region] = (File.GetLastWriteTimeUtc(path), data);
    }
}
