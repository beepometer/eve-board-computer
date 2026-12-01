using System.Collections.Concurrent;
using EveBoardComputer.Auth;
using EveBoardComputer.Services;
using Microsoft.Extensions.Logging;

namespace EveBoardComputer.Computer;

public sealed partial class WatchersFeature
{
    private readonly ConcurrentDictionary<Guid, TradingPoll> _tradingPolls = new();

    private sealed record TradingPoll(DateTime Attempted, DateTime? LastSuccess, TradingOrderService.PilotOrders Own,
        bool Compared, bool Complete, DateTimeOffset? BookUntil, TradingInboxOrder[] Items, HashSet<Guid>? OwnershipGrants = null);

    internal sealed record TradingInboxOrder(long PilotId, string Pilot, long OrderId, string Item, string Station,
        string Status, decimal Price, decimal? RivalPrice, DateTimeOffset At, DateTimeOffset ExpiresAt,
        DateTimeOffset EvidenceAt, DateTimeOffset? BookAt, DateTimeOffset? BookUntil, string Coverage)
    {
        internal TradingInboxOrder AtTime(DateTimeOffset now) => BookUntil <= now
            ? this with { Coverage = "stale", RivalPrice = null } : this;
    }

    internal sealed record TradingInboxPilot(long PilotId, string Pilot, DateTime? LastSuccess, string State,
        TradingInboxOrder[] Items);

    internal TradingInboxPilot[] TradingChecks()
    {
        if (_settings.Current is not { Enabled: true, Watchers: true }) return [];
        var now = new DateTimeOffset(Now);
        var polls = _position.TradingPilots().Select(pilot => (pilot, poll: _tradingPolls.GetValueOrDefault(pilot.GrantId))).ToArray();
        var ready = polls.All(p => p.poll?.Own.Orders is not null &&
            now.UtcDateTime - p.poll.LastSuccess <= Cadence.OrdersEvery + Cadence.WatchRound(false));
        var linked = _trading.OwnershipRoster;
        return polls.Select(p =>
        {
            var (pilot, poll) = p;
            if (poll is null) return new TradingInboxPilot(pilot.CharacterId, pilot.Name, null, "pending", []);
            var owned = linked.All(c => poll.OwnershipGrants?.Contains(c.GrantId) == true);
            var privateStale = poll.Own.Orders is null || now.UtcDateTime - poll.LastSuccess > Cadence.OrdersEvery + Cadence.WatchRound(false);
            var state = poll.LastSuccess is null ? "unavailable"
                : privateStale || poll.BookUntil <= now ? "stale"
                : ready && owned && poll.Complete ? "ready" : "partial";
            var items = poll.Items.Where(o => o.ExpiresAt > now && o.EvidenceAt > now.AddHours(-1))
                .Where(_ => owned)
                .Select(o => privateStale || !ready || !poll.Compared ? o with { Coverage = "stale", RivalPrice = null } : o.AtTime(now)).ToArray();
            return new TradingInboxPilot(pilot.CharacterId, pilot.Name, poll.LastSuccess, state, items);
        }).ToArray();
    }

    internal TradingInboxOrder[] OrderExceptions() => TradingChecks().SelectMany(check => check.Items).ToArray();

    private async Task PollTradingAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            if (_settings.Current is { Enabled: true, Watchers: true })
            {
                var roster = _position.TradingPilots();
                var grants = roster.Select(c => c.GrantId).ToHashSet();
                foreach (var grant in _tradingPolls.Keys.Where(g => !grants.Contains(g))) _tradingPolls.TryRemove(grant, out _);
                var who = roster.MinBy(c => _tradingPolls.GetValueOrDefault(c.GrantId)?.Attempted ?? DateTime.MinValue);
                if (who is not null && Cadence.JobDue(_tradingPolls.GetValueOrDefault(who.GrantId)?.Attempted ?? default, Now, Cadence.OrdersEvery))
                {
                    try { await CheckTradingAsync(who, roster, stop); }
                    catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                    {
                        _logger.LogDebug(ex, "Order check for {Pilot} failed", who.CharacterId);
                    }
                }
            }
            await Task.Delay(Cadence.PilotPollSpacing, _time, stop);
        }
    }

    internal async Task CheckTradingAsync(StoredCharacter who, IReadOnlyList<StoredCharacter> roster, CancellationToken stop)
    {
        var started = Now;
        var previous = _tradingPolls.GetValueOrDefault(who.GrantId);
        var own = await _trading.ObserveOrdersAsync(who, stop);
        var active = own.Orders?.Select(o => o.OrderId).ToHashSet();
        var pending = previous?.Items.Where(o => active is null || active.Contains(o.OrderId)).ToArray() ?? [];
        _tradingPolls[who.GrantId] = new(started, own.Orders is not null ? Now : previous?.LastSuccess,
            own, false, false, null, pending, previous?.OwnershipGrants);
        var polls = roster.Select(c => _tradingPolls.GetValueOrDefault(c.GrantId)).ToArray();
        if (polls.Any(p => p?.Own.Orders is null || Now - p.LastSuccess > Cadence.OrdersEvery + Cadence.WatchRound(false))) return;

        // The private lists are staggered. A recovered or newly initialized roster also gives any
        // pilots that were waiting for the other lists a comparison without another private read.
        var watched = roster.Select(c => c.CharacterId).ToHashSet();
        var other = await Task.WhenAll(_trading.OwnershipRoster.Where(c => !watched.Contains(c.CharacterId))
            .Select(c => _trading.ReadOrdersAsync(c, stop)));
        var all = polls.Select(p => p!.Own).Concat(other).ToArray();
        var grants = all.Where(p => p.Orders is not null).Select(p => p.Pilot.GrantId).ToHashSet();
        var compare = polls.OfType<TradingPoll>().Where(p => !p.Compared)
            .Select(p => p.Own.Pilot).ToArray();
        var report = await _trading.ReviewOrdersAsync(compare, all, stop, includePricing: false);
        var now = new DateTimeOffset(Now);
        var byPilot = report.Orders.ToLookup(o => o.PilotId);
        foreach (var pilot in compare)
        {
            var poll = _tradingPolls[pilot.GrantId];
            var rows = byPilot[pilot.CharacterId];
            var (items, fresh) = ReconcileOrders(poll.Items, rows, now);
            _tradingPolls[pilot.GrantId] = poll with
            {
                Compared = true, Complete = rows.All(row => row is { Coverage: TradingBookCoverage.Complete, OwnershipComplete: true }),
                BookUntil = rows.Min(row => row.BookUntil), Items = items, OwnershipGrants = grants
            };
            foreach (var order in fresh)
                _alerts.Raise(1, "market", $"{order.Pilot} · {order.Item} · {order.Status}",
                    facts: new AlertFacts(order.Status == "Outbid" ? "market.outbid" : "market.undercut",
                        Subject: order.Item, Payload: new { pilot_id = order.PilotId, order_id = order.OrderId },
                        CharacterId: order.PilotId));
        }
    }

    internal static (TradingInboxOrder[] Items, TradingInboxOrder[] Fresh) ReconcileOrders(
        IEnumerable<TradingInboxOrder> previous, IEnumerable<TradingOrderReview> reviewed, DateTimeOffset now)
    {
        var before = previous.Where(o => o.ExpiresAt > now && o.EvidenceAt > now.AddHours(-1)).ToDictionary(o => o.OrderId);
        var items = new List<TradingInboxOrder>();
        var fresh = new List<TradingInboxOrder>();
        foreach (var row in reviewed.Where(o => o.ExpiresAt > now && o.OwnershipComplete))
        {
            before.TryGetValue(row.OrderId, out var existing);
            if (row.Beaten)
            {
                var order = new TradingInboxOrder(row.PilotId, row.Pilot, row.OrderId, row.Item, row.Station,
                    row.Buy ? "Outbid" : "Undercut", row.Price, row.RivalPrice, existing?.At ?? now, row.ExpiresAt,
                    now, row.BookAt, row.BookUntil, row.Coverage == TradingBookCoverage.Complete ? "ready" : "partial");
                items.Add(order);
                if (existing is null) fresh.Add(order);
            }
            else if (existing is not null && row.Price == existing.Price && row.Coverage != TradingBookCoverage.Complete)
                items.Add(existing with { Coverage = row.Coverage == TradingBookCoverage.Partial ? "partial" : "stale", RivalPrice = null });
        }
        return (items.ToArray(), fresh.ToArray());
    }
}
