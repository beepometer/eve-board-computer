using System.Text.Json;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

/// <summary>CCP's July 2017 Strategic Cruiser transition for loose and fitted subsystems.</summary>
internal static class FitSubsystemRework
{
    private const int StrategicCruiserGroup = 963;
    private const int CoreGroup = 958;
    private const int Electronics = 0;
    private const int Engineering = 2;
    // Layout rows contain the old five, then new Core, Defensive, Offensive, Propulsion and cargo refund.
    private const int CoreColumn = 5;
    private static readonly long[] NewGroups = [CoreGroup, 954, 956, 957];
    private static readonly string[] NewSlots = ["Core", "Defensive", "Offensive", "Propulsion"];

    private sealed record LegacyItem(long Id, string Name, long Hull, int Slot);
    private sealed record Data(LegacyItem[] Items, Dictionary<long, long[][]> Layouts);
    private sealed record Observation(int Index, LegacyItem Item);

    private static readonly Lazy<(Dictionary<long, LegacyItem> ById, Dictionary<string, LegacyItem> ByName,
        Dictionary<long, long[][]> Layouts)> Tables = new(() =>
    {
        using var stream = typeof(FitSubsystemRework).Assembly.GetManifestResourceStream("fit-subsystems-2017.json")!;
        var data = JsonSerializer.Deserialize<Data>(stream, JsonSerializerOptions.Web)!;
        var names = new Dictionary<string, LegacyItem>();
        foreach (var item in data.Items)
        {
            names.Add(FitItemResolver.Normalize(item.Name), item);
            names.Add(FitItemResolver.Normalize("OLD " + item.Name), item);
        }
        return (data.Items.ToDictionary(item => item.Id), names, data.Layouts);
    });

    internal static void Apply(long hull, SdeLite sde, List<FitInput.Line> lines, List<FitItemResolution> resolutions)
    {
        if (sde.Types.GetValueOrDefault(hull)?.GroupId != StrategicCruiserGroup
            || !Tables.Value.Layouts.TryGetValue(hull, out var layouts))
            return;

        var legacy = new List<Observation>();
        var current = new List<(int Index, int Slot, long Id)>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Stack || line.Quantity != 1 || line.Item is not { } fitted || line.Input is not { } input)
                continue;
            var old = long.TryParse(input, out var rawId) ? Tables.Value.ById.GetValueOrDefault(rawId)
                : Tables.Value.ByName.GetValueOrDefault(FitItemResolver.Normalize(input));
            if (old?.Hull == hull)
                legacy.Add(new(i, old));
            else if (sde.Types.TryGetValue(fitted.Id, out var type) && Array.IndexOf(NewGroups, type.GroupId) is >= 0 and var slot)
                current.Add((i, slot, fitted.Id));
        }

        var cores = legacy.Where(o => o.Item.Slot is Electronics or Engineering)
            .OrderByDescending(o => o.Item.Slot).ThenBy(o => o.Item.Id).ToArray();
        if (cores.Length == 0)
            return;

        FitItemResolver.Match? Published(long id)
            => sde.Types.TryGetValue(id, out var type) && type.Published ? new(id, type.Name) : null;

        void ReportCore(FitItemResolver.Match chosen)
            => resolutions.Add(new("2017 subsystem rework", chosen.Name,
                $"2017 subsystem rework: Core = {chosen.Name}", false));

        var explicitCore = current.FirstOrDefault(o => o.Slot == 0);
        if (explicitCore.Id > 0)
        {
            foreach (var old in cores)
                lines[old.Index] = lines[old.Index] with { Stack = true };
            ReportCore(lines[explicitCore.Index].Item!);
            return;
        }
        if (cores.Length == 1)
            return;

        var candidates = layouts.Where(row => legacy.All(o => row[o.Item.Slot] == o.Item.Id)
            && current.All(o => Math.Abs(row[CoreColumn + o.Slot]) == o.Id)).ToArray();
        if (legacy.Count == CoreColumn && current.Count == 0 && candidates is [var exact])
        {
            var fitted = exact[CoreColumn..].Select(id => Published(Math.Abs(id))).ToArray();
            if (fitted.Any(item => item is null))
                return;

            var core = fitted[0]!;
            var coreLine = cores.FirstOrDefault(o => lines[o.Index].Item!.Id == core.Id) ?? cores[0];
            var refundLine = cores.Single(o => o != coreLine);
            lines[coreLine.Index] = lines[coreLine.Index] with { Item = core };
            ReportCore(core);
            foreach (var other in legacy.Where(o => o.Item.Slot is not (Electronics or Engineering)))
            {
                var slot = other.Item.Slot < Engineering ? other.Item.Slot : other.Item.Slot - 1;
                var item = fitted[slot]!;
                var fallback = exact[CoreColumn + slot] < 0;
                if (fallback || lines[other.Index].Item!.Id != item.Id)
                    resolutions.Add(new("2017 subsystem rework", item.Name,
                        $"2017 subsystem rework: {NewSlots[slot]} = {item.Name}{(fallback ? " (loose conversion)" : "")}", false));
                lines[other.Index] = lines[other.Index] with { Item = item };
            }
            var refund = fitted[^1]!;
            lines[refundLine.Index] = lines[refundLine.Index] with { Item = refund, Stack = true };
            resolutions.Add(new("2017 subsystem rework", refund.Name,
                $"2017 subsystem rework: cargo refund = {refund.Name}", false));
            return;
        }

        // Respect any Core implied by the remaining known slots. For a tie, prefer a
        // documented Engineering conversion, then Electronics, then the lowest candidate ID.
        var implied = candidates.Select(row => row[CoreColumn]).Distinct().Order().ToArray();
        var preferred = cores.Select(o => lines[o.Index].Item!.Id).ToArray();
        var chosenId = preferred.FirstOrDefault(implied.Contains);
        if (chosenId == 0)
            chosenId = implied.Length > 0 ? implied[0] : preferred[0];
        if (Published(chosenId) is not { } chosen)
            return;

        var chosenLine = cores.FirstOrDefault(o => lines[o.Index].Item!.Id == chosenId) ?? cores[0];
        lines[chosenLine.Index] = lines[chosenLine.Index] with { Item = chosen };
        foreach (var old in cores.Where(o => o != chosenLine))
            lines[old.Index] = lines[old.Index] with { Stack = true };
        ReportCore(chosen);
    }
}
