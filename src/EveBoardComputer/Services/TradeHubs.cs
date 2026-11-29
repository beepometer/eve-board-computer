namespace EveBoardComputer.Services;

/// <summary>A trade hub: its key ("jita"), station name, region and station.</summary>
public sealed record TradeHub(string Key, string Name, long RegionId, long StationId);

/// <summary>The five trade hubs prices and contracts are looked up at.</summary>
public static class TradeHubs
{
    public static readonly TradeHub[] All =
    [
        new("jita", "Jita IV-4 (Caldari Navy Assembly Plant)", 10000002, 60003760),
        new("amarr", "Amarr VIII (Oris) Emperor Family Academy", 10000043, 60008494),
        new("dodixie", "Dodixie IX-20 (Federation Navy Assembly Plant)", 10000032, 60011866),
        new("rens", "Rens VI-8 (Brutor Tribe Treasury)", 10000030, 60004588),
        new("hek", "Hek VIII-12 (Boundless Creation Factory)", 10000042, 60005686),
    ];

    /// <summary>A hub by key (default jita); an unknown key is the caller's mistake.</summary>
    public static TradeHub Resolve(string? hub)
        => All.FirstOrDefault(h => h.Key.Equals((hub ?? "jita").Trim(), StringComparison.OrdinalIgnoreCase))
           ?? throw new ArgumentException($"hub must be one of: {string.Join(", ", All.Select(h => h.Key))}.", nameof(hub));
}
