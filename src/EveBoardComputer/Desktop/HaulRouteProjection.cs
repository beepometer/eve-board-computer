using EveBoardComputer.Computer;
using EveBoardComputer.Services;

namespace EveBoardComputer.Desktop;

internal sealed record HaulRouteProjection(string Item, string Hubs, string Load, string Risk, string Profit, string ProfitTone,
    BoardLine Status, (string Label, string Value)? Detour, string? SavedQuote, string? Conclusion, RouteGate? Evidence)
{
    internal static HaulRouteProjection Build(HaulTrip trip, RouteSelection? route, DateTime now)
    {
        var quote = trip.Quote;
        var fresh = trip.Fresh(now);
        var baseline = route?.Preview.For(route.Preference);
        var jumpDelta = baseline?.DetourExtraJumps;
        var detail = jumpDelta is { } extra ? RouteService.DetourLength(extra)
            : baseline is { Complete: true, Worst.At: not null } ? "No detour" : null;
        var detour = baseline is { Detour: null, DetourExtraJumps: not null } ? "Detour · Unverified" : "Detour";
        var evidence = route?.Option.Worst is { } worst ? RouteGate.Build(worst, now) : null;
        var status = fresh
            ? new BoardLine($"Executable depth · {quote.BuyDepth:N0} buy / {quote.SellDepth:N0} sell    ·    Sales tax · {trip.PilotName}")
            : new BoardLine(trip.PlanStatus ?? "Quote stale", Tone: "warn");
        return new(quote.Item, $"{trip.Origin.Name}  →  {trip.Destination.Name}",
            fresh ? $"{quote.Units:N0} units  ·  {quote.CubicMetres:N1} m³" : "—",
            Price(quote.Cost), Price(quote.Profit), fresh ? quote.Profit switch { > 0 => "good", < 0 => "bad", _ => "ink" } : "dim",
            status, detail is null ? null : (detour, detail),
            trip.SavedPlan is { } saved ? $"Saved quote · {EveTime.Stamp(saved.EvidenceAt.UtcDateTime)} UTC" : null,
            trip.SavedPlan?.Conclusion, evidence);

        string Price(double? value) => fresh ? $"{TradingOpportunityProjection.Amount(value)} ISK" : "—";
    }
}
