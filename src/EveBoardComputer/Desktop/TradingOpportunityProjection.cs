using System.Globalization;
using EveBoardComputer.Auth;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using Books = EveBoardComputer.Services.TradingOpportunities.Books;
using ContractMatch = EveBoardComputer.Computer.ContractWatchFeature.ContractMatch;

namespace EveBoardComputer.Desktop;

internal enum OpportunityMode { Hubs, Haul, Contracts }

internal sealed record OpportunityInput(string Items = "", int Origin = 0, int Destination = 1, string Budget = "100,000,000",
    string Cargo = "5,000", string Freight = "0", string Maximum = "", bool HubsEdited = false)
{
    internal static OpportunityInput For(OpportunityMode mode, PilotFix fix, long? pilotId)
    {
        if (mode == OpportunityMode.Contracts) return new(Destination: 0, Freight: "");
        var hubs = mode == OpportunityMode.Haul ? HaulTrip.DefaultHubs(fix, pilotId) : (0, 1);
        return new(Origin: hubs.Item1, Destination: hubs.Item2, Budget: 100_000_000m.ToString("N0"), Cargo: 5_000m.ToString("N0"));
    }

    internal static double Number(string text, string label, bool positive = false)
    {
        if (!double.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out var value)
            || !double.IsFinite(value) || value < 0 || value > 1e15 || positive && value == 0)
            throw new ArgumentException($"Enter {label}");
        return value;
    }

    internal static double? Optional(string text, string label) => string.IsNullOrWhiteSpace(text) ? null : Number(text, label);

    internal (double Budget, double Cargo, double Freight) HaulNumbers(HaulBoardRoute? saved) =>
        (Number(Budget, "budget", true), saved is null ? Number(Cargo, "cargo", true) : 0, Number(Freight, "freight"));
}

internal sealed record HaulTrip(TradeHub Origin, TradeHub Destination, TradingOpportunities.Haul Quote,
    long PilotId, string PilotName, string? PlanStatus = null, BoardResultDraft? SavedPlan = null)
{
    internal bool MatchesPilot(long? pilotId) => PilotId == pilotId;

    internal bool Fresh(DateTimeOffset now) => Quote is { Units: > 0, CubicMetres: > 0, Cost: > 0, Profit: not null,
        BuyDepth: not null, SellDepth: not null, Books.ObservedAt: not null }
        && Quote.Books.FreshUntil > now && Quote.Books.Problem is null;

    internal bool CanCheckRoute(long? pilotId, DateTimeOffset now) => MatchesPilot(pilotId) && Fresh(now);

    internal static (int Origin, int Destination) DefaultHubs(PilotFix fix, long? pilotId, CharLocation? location = null)
    {
        var system = location?.SolarSystemId ?? (pilotId is not null && fix.Who?.CharacterId == pilotId ? fix.SystemId : 0);
        var hub = Array.FindIndex(TradeHubs.All, candidate => location?.StationId == candidate.StationId
            || system != 0 && (fix.Sde?.StationSystem.GetValueOrDefault(candidate.StationId) == system
                || fix.Sde?.Systems.GetValueOrDefault(system)?.Name.Equals(candidate.Key, StringComparison.OrdinalIgnoreCase) == true));
        return hub > 0 ? (hub, 0) : (0, 1);
    }
}

internal static class SavedHaulProjection
{
    internal static bool CanRefresh(BoardResultView plan) => plan.State is "below_floor" or "stale";

    internal static BoardResultView[] ForPilot(IEnumerable<BoardResultView> plans, long pilotId) =>
        plans.Where(p => p.Result.Draft.PilotId == pilotId && p.Result.Draft.HaulRoute is not null)
            .OrderByDescending(p => p.Result.SavedAt).ToArray();

    internal static BoardResultView? Match(IEnumerable<BoardResultView> plans, long pilotId, HaulBoardRoute load, string? quoteId)
    {
        var matches = ForPilot(plans, pilotId).Where(p => p.Result.Draft.HaulRoute == load).ToArray();
        return matches.FirstOrDefault(p => p.Result.Draft.ObjectRef == quoteId) ?? matches.FirstOrDefault();
    }

    internal static HaulTrip? Review(BoardResultView plan, StoredCharacter? pilot, HaulTrip? live, string item, DateTimeOffset now)
    {
        var draft = plan.Result.Draft;
        if (pilot?.CharacterId != draft.PilotId || draft.HaulRoute is not { } load) return null;
        if (plan.State == "current" && live is not null && live.Quote.QuoteId == draft.ObjectRef && live.CanCheckRoute(pilot.CharacterId, now))
            return live with { SavedPlan = draft };
        return new(TradeHubs.Resolve(load.From), TradeHubs.Resolve(load.To),
            new(item, load.TypeId, null, load.Units, null, null, null,
                new(load.QuotedAt(draft.ObjectRef), null, "Quote stale"), QuoteId: draft.ObjectRef, HaulRoute: load),
            pilot.CharacterId, pilot.Name, plan.Label, draft);
    }
}

internal sealed record OpportunityCell(string Value, string Secondary = "", bool Quoted = true,
    string? Tone = null, string? Detail = null, string? SecondaryTone = null, bool SecondaryQuoted = false);

internal sealed record OpportunityRow(OpportunityCell[] Values, Books Books, int EvidenceColumn = 0,
    TradeHub? Origin = null, TradeHub? Destination = null, long? TypeId = null, string? Item = null,
    long? ContractId = null, DateTimeOffset? Expires = null, HaulTrip? Trip = null)
{
    internal long Key => ContractId ?? TypeId ?? 0;
    internal bool CanOpenContract(long? pilotId, DateTimeOffset now) => ContractId is not null && Expires > now && pilotId is not null;

    internal TradingCell[] Cells(DateTimeOffset now) => Values.Select((cell, i) =>
    {
        var stale = Books.FreshUntil <= now;
        var expired = Expires <= now;
        var hidden = cell.Quoted && (stale || expired);
        var value = hidden ? "—" : cell.Value;
        var bottom = hidden ? "" : cell.SecondaryQuoted && stale ? "—" : cell.Secondary;
        var tone = cell.SecondaryTone;
        if (i == EvidenceColumn)
        {
            var age = Books.ObservedAt is { } at ? EveTime.Age(at.UtcDateTime, now.UtcDateTime) : null;
            var state = expired ? "Expired" : Books.State(now);
            bottom = string.Join(" · ", new[] { bottom.Length > 0 ? bottom : null, state ?? (age is null ? null : "Book"), age }.OfType<string>());
            tone = state is null ? null : "warn";
        }
        var detail = hidden ? "—" : cell.Detail ?? value;
        if (bottom.Length > 0) detail += "\n" + bottom;
        return new TradingCell(value, detail, value == "—" ? "dim" : cell.Tone, bottom, tone,
            Wrap: i == 0 || ContractId is not null && i == 1);
    }).ToArray();
}

internal sealed record OpportunityResult(IReadOnlyList<OpportunityRow> Rows, string? Coverage = null);

internal static class TradingOpportunityProjection
{
    internal static string HubName(TradeHub hub) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(hub.Key);

    internal static OpportunityRow Gap(TradingOpportunities.Gap row) => new(
        [new(row.Item.Name, row.Item.Quantity > 1 ? $"{row.Item.Quantity:N0} units" : "", false),
            new(HubName(row.Origin), Amount(row.Ask, 2), false, Detail: row.Origin.Name, SecondaryQuoted: true),
            new(HubName(row.Destination), Amount(row.Bid, 2), false, Detail: row.Destination.Name, SecondaryQuoted: true),
            Money(row.Difference, profit: true, decimals: 2), new(row.UnitsPerDay?.ToString("#,0.#") ?? "—", Quoted: false,
                Detail: "Regional volume · 30 days")], row.Books, Origin: row.Origin, Destination: row.Destination,
        TypeId: row.Item.TypeId, Item: row.Item.Name);

    internal static OpportunityRow Haul(TradingOpportunities.Haul row, TradeHub from, TradeHub to, StoredCharacter? pilot) => new(
        [new(row.Item, Quoted: false), new(row.Units?.ToString("N0") ?? "—", row.CubicMetres is { } size ? $"{size:N1} m³" : ""),
            Money(row.Cost), Money(row.Net), Money(row.Profit, profit: true), Money(row.PerCubicMetre, profit: true)],
        row.Books, TypeId: row.TypeId, Item: row.Item, Trip: pilot is null ? null : new(from, to, row, pilot.CharacterId, pilot.Name));

    internal static OpportunityRow Contract(ContractFinder.Opportunity row) => new(
        [new(row.Contents, row.Flags, false, Detail: row.Detail, SecondaryTone: "warn"),
            new(row.Pickup, row.PickupFlag, false, SecondaryTone: "warn"), Money(row.Price, quoted: false, sub: row.Buyout ? "Buyout" : ""),
            Money(row.Parts, sub: row.Discount is { } discount ? discount < 0 ? $"{-discount:0.#}% above" : $"{discount:0.#}% off" : ""),
            Money(row.Resale, profit: true), new(EveTime.Stamp(row.Expires.UtcDateTime), Quoted: false)],
        row.Books, EvidenceColumn: 5, ContractId: row.Id, Expires: row.Expires);

    internal static OpportunityResult Match(ContractMatch match, DateTime now, string? note = null) => new(
        [Contract(new(match.ContractId, match.Name, match.Location, match.Price, null, null, null,
            match.Expires, "", string.Join("\n", match.Included.Select(i => $"{i.Quantity:N0}× {i.Name}")),
            new(match.Checked, null, "Unverified"), match.Buyout, match.Security < .5 ? match.PickupRisk : ""))],
        string.Join(" · ", new[] { match.SnapshotAt is { } at ? $"Snapshot {EveTime.Age(at, now)}" : null, note }.OfType<string>()));

    private static OpportunityCell Money(double? value, bool profit = false, bool quoted = true, int decimals = 0, string sub = "") =>
        new(Amount(value, decimals), sub, quoted, profit ? value switch { > 0 => "good", < 0 => "bad", _ => null } : null, value?.ToString("N2"));

    internal static string Amount(double? value, int decimals = 0) => value switch
    {
        null => "—",
        { } n when Math.Abs(n) >= 1e12 => $"{n / 1e12:0.##} T",
        { } n when Math.Abs(n) >= 1e9 => $"{n / 1e9:0.##} B",
        { } n when Math.Abs(n) >= 1e6 => $"{n / 1e6:0.##} M",
        { } n => n.ToString(decimals == 0 ? "N0" : "N2")
    };
}
