namespace EveBoardComputer.Tools;

/// <summary>Short-lived handoffs for checked paths too large to include in a tool result.</summary>
internal static class CheckedRouteReferences
{
    private const int Capacity = 64;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<Guid, Entry> Routes = [];
    private static readonly object Gate = new();
    private sealed record Entry(ActionTools.CheckedRoute Route, Guid GrantId, DateTime Expires);

    internal static Guid GetOrAdd(ActionTools.CheckedRoute route, Guid grantId)
    {
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            foreach (var expired in Routes.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                Routes.Remove(expired);
            foreach (var (existingId, entry) in Routes)
                if (entry.GrantId == grantId && entry.Route.CharacterId == route.CharacterId
                    && entry.Route.DestinationId == route.DestinationId && entry.Route.Systems.SequenceEqual(route.Systems))
                    return existingId;

            if (Routes.Count >= Capacity)
                Routes.Remove(Routes.MinBy(pair => pair.Value.Expires).Key);

            var id = Guid.NewGuid();
            Routes.Add(id, new(route with { Systems = [.. route.Systems] }, grantId, now + Lifetime));
            return id;
        }
    }

    internal static ActionTools.CheckedRoute Resolve(Guid id, long characterId, Guid grantId, long destinationId)
    {
        lock (Gate)
        {
            if (!Routes.TryGetValue(id, out var entry) || entry.Expires <= DateTime.UtcNow)
                throw new ArgumentException("Checked route expired or unavailable. Check it again with eve_route_danger.");
            if (entry.GrantId != grantId || entry.Route.CharacterId != characterId || entry.Route.DestinationId != destinationId)
                throw new ArgumentException("Checked route does not match the waypoint request.");
            return entry.Route with { Systems = [.. entry.Route.Systems] };
        }
    }
}
