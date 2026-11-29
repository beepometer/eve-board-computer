using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Logs;
using EveBoardComputer.Sde;
using EveBoardComputer.Services;
using EveBoardComputer.Tools;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;


namespace EveBoardComputer.Computer;

/// <summary>Board computer: periodic checks of the character (skills, industry, notifications, orders, PI).</summary>
public sealed partial class BoardComputer
{
    // ---- watchers ----

    private readonly HashSet<long> _seenJobs = [];
    private readonly HashSet<long> _seenNotifications = [];
    private readonly HashSet<long> _undercutOrders = [];
    private DateTime _queueWarned = DateTime.MinValue;

    private async Task WatchLoop(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stop);
        var first = true;
        var round = 0;
        while (!stop.IsCancellationRequested)
        {
            if (_config.Enabled && _config.Watchers && PickCharacter() is { } who)
            {
                try
                {
                    await Watch(who, first, round, stop);
                    first = false; // only now is everything already there known as "seen"
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Watchers failed");
                }
                round++;
            }
            if (_config.Enabled)
                await CheckEsiChangelogAsync(stop);
            await Task.Delay(TimeSpan.FromMinutes(5), stop);
        }
    }

    private DateTime _changelogChecked = DateTime.MinValue;

    /// <summary>
    /// Once a day: has CCP published breaking ESI changes since the date this build pins?
    /// Logged (not spoken) so a broken tool can be traced to its cause quickly.
    /// </summary>
    private async Task CheckEsiChangelogAsync(CancellationToken stop)
    {
        if (DateTime.UtcNow - _changelogChecked < TimeSpan.FromHours(24)) return;
        _changelogChecked = DateTime.UtcNow;
        try
        {
            var log = await _me.Client.GetAsync<JsonElement>("/meta/changelog", stop);
            if (log.ValueKind != JsonValueKind.Object || !log.TryGetProperty("changelog", out var days)) return;
            var pinned = _me.Client.CompatibilityDate;
            var marker = Path.Combine(_options.Folder, "esi-changelog-seen.txt");
            var seen = File.Exists(marker) ? File.ReadAllText(marker).Trim() : pinned;
            var newest = seen;
            var breaking = new List<string>();
            foreach (var day in days.EnumerateObject().Where(d => string.CompareOrdinal(d.Name, seen) > 0))
            {
                if (string.CompareOrdinal(day.Name, newest) > 0) newest = day.Name;
                foreach (var e in day.Value.EnumerateArray())
                    if (e.TryGetProperty("is_breaking", out var b) && b.ValueKind == JsonValueKind.True
                        && e.TryGetProperty("compatibility_date", out var cd) && string.CompareOrdinal(cd.GetString(), pinned) > 0)
                        breaking.Add($"{e.GetProperty("method").GetString()} {e.GetProperty("path").GetString()}");
            }
            if (breaking.Count > 0)
            {
                _logger.LogWarning("ESI published breaking changes after our pinned date {Pinned}: {Routes}", pinned, string.Join("; ", breaking.Take(20)));
                Raise(0, "system", $"CCP published {breaking.Count} breaking ESI change(s) newer than this build ({string.Join(", ", breaking.Take(3))}{(breaking.Count > 3 ? ", …" : "")}). Tools keep working until an update moves to them.");
            }
            if (newest != seen)
            {
                Directory.CreateDirectory(_options.Folder);
                File.WriteAllText(marker, newest);
            }
        }
        catch (Exception ex) when (ex is EsiApiException or HttpRequestException or IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            _logger.LogDebug(ex, "ESI changelog check failed");
        }
    }

    private async Task Watch(StoredCharacter who, bool first, int round, CancellationToken stop)
    {
        // The flown ship's profile for the fight estimate (every 15 minutes)
        await RefreshShipProfileAsync(stop);

        // Long-term history: hourly snapshot + journal merge
        if (_history.LastSnapshot(who.CharacterId) is not { } lastSnap || lastSnap < DateTime.UtcNow.AddMinutes(-55))
            await HistoryStore.CaptureAsync(_history, _me, who, stop);

        string Name(long id) => _sde?.Types.GetValueOrDefault(id)?.Name ?? id.ToString();

        // Skill queue
        var queue = await _me.GetAsync<List<SkillQueueEntry>>(who, "skillqueue", stop) ?? [];
        var end = queue.Where(q => q.FinishDate is not null).Select(q => q.FinishDate).DefaultIfEmpty(null).Max();
        if (DateTime.UtcNow - _queueWarned > TimeSpan.FromHours(12))
        {
            if (queue.Count == 0)
            {
                Raise(1, "skills", "Skill queue is empty: no skills are training.", "Your skill queue is empty.");
                _queueWarned = DateTime.UtcNow;
            }
            else if (end is { } e && e < DateTime.UtcNow.AddHours(24) && e > DateTime.UtcNow)
            {
                Raise(1, "skills", $"Skill queue ends {e:yyyy-MM-dd HH:mm} UTC (in {(e - DateTime.UtcNow).TotalHours:0} h).",
                    $"Skill queue runs out in {(e - DateTime.UtcNow).TotalHours:0} hours.");
                _queueWarned = DateTime.UtcNow;
            }
        }

        // Industry jobs finished
        var jobs = await _me.GetAsync<List<IndustryJob>>(who, "industry/jobs", stop) ?? [];
        foreach (var j in jobs.Where(j => j.Status == "active" && j.EndDate <= DateTime.UtcNow))
            if (_seenJobs.Add(j.JobId) && !first)
                Raise(1, "industry", $"Industry job ready: {Name(j.ProductTypeId ?? j.BlueprintTypeId)} ({j.Runs} runs).",
                    $"Industry job complete. {Name(j.ProductTypeId ?? j.BlueprintTypeId)}.");

        // Important notifications (every other round: ESI caches them 10 minutes and rate-limits this route tightly)
        var notes = round % 2 == 0 ? await _me.GetAsync<List<AdvisorTools.NotificationRow>>(who, "notifications", stop) ?? [] : [];
        foreach (var n in notes.OrderBy(n => n.Timestamp))
            if (_seenNotifications.Add(n.NotificationId) && !first && n.Timestamp > DateTime.UtcNow.AddHours(-2))
            {
                var important = n.Type.Contains("War") || n.Type.Contains("Attack") || n.Type.Contains("Kill") || n.Type.Contains("Structure");
                if (important)
                    Raise(2, "notification", $"{n.Type} at {n.Timestamp:HH:mm} UTC.", $"Alert. {Humanize(n.Type)}.");
            }

        // Market orders undercut (every third round ≈ 15 minutes)
        if (round % 3 == 0)
        {
            var orders = await _me.GetAsync<List<CharOrder>>(who, "orders", stop) ?? [];
            foreach (var g in orders.GroupBy(o => (o.RegionId, o.TypeId)).Take(15))
            {
                var book = (await _me.Market.GetAllOrdersForTypeAsync(g.Key.RegionId, g.Key.TypeId, 2, stop)).Orders;
                foreach (var o in g)
                {
                    var isBuy = o.IsBuyOrder == true;
                    var rivals = book.Where(r => r.OrderId != o.OrderId && r.IsBuyOrder == isBuy && r.LocationId == o.LocationId).ToList();
                    var beaten = rivals.Count > 0 && (isBuy ? rivals.Max(r => r.Price) > o.Price : rivals.Min(r => r.Price) < o.Price);
                    if (beaten && _undercutOrders.Add(o.OrderId))
                        Raise(1, "market", $"{(isBuy ? "Outbid" : "Undercut")} on {Name(o.TypeId)} (your price {o.Price:N2}).",
                            $"{(isBuy ? "Outbid" : "Undercut")} on {Name(o.TypeId)}.");
                    else if (!beaten)
                        _undercutOrders.Remove(o.OrderId);
                }
            }
        }

        // Planetary extractors expiring within 2 hours (every 6th round ≈ 30 minutes)
        if (round % 6 == 0)
        {
            foreach (var p in await _me.GetAsync<List<EconomyTools.PlanetRow>>(who, "planets", stop) ?? [])
            {
                var detail = await _me.GetAsync<EconomyTools.PlanetDetail>(who, $"planets/{p.PlanetId}", stop);
                foreach (var pin in detail?.Pins ?? [])
                    if (pin.ExpiryTime is { } exp && exp > DateTime.UtcNow && exp < DateTime.UtcNow.AddHours(2))
                        Raise(1, "planets", $"Extractor on planet {p.PlanetId} stops at {exp:HH:mm} UTC.", "Planetary extractor expiring soon.",
                            key: $"pi:{pin.PinId}", cooldown: TimeSpan.FromHours(3));
            }
        }

        // Contract wishlist (every 6th round ≈ 30 minutes, when ESI refreshes public contracts; first 5 minutes after start)
        if (round % 6 == 1)
            await WatchContractsAsync(who, stop);
    }

    private static string Humanize(string type) => Regex.Replace(type, "(?<=[a-z])(?=[A-Z])", " ");
}
