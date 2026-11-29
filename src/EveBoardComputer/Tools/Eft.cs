using System.Text;
using System.Text.RegularExpressions;

namespace EveBoardComputer.Tools;

/// <summary>
/// Formats fits as EFT text — the format the game's "Import from clipboard",
/// Pyfa and every fitting tool understand. Section order: low, mid, high,
/// rigs, subsystems, then drones/fighters, then cargo.
/// </summary>
internal static partial class Eft
{
    public sealed record FitItem(long TypeId, string Flag, long Quantity);

    private const int ChargeCategory = 8;

    public static string Format(string shipTypeName, string fitName, IEnumerable<FitItem> items,
        IReadOnlyDictionary<long, Services.CharacterDataService.TypeMeta> types)
    {
        var list = items.ToList();
        string Name(long id) => types.TryGetValue(id, out var t) ? t.Name : $"Unknown type {id}";
        bool IsCharge(long id) => types.TryGetValue(id, out var t) && t.CategoryId == ChargeCategory;

        var sb = new StringBuilder();
        sb.Append('[').Append(shipTypeName).Append(", ").Append(fitName).Append("]\n");

        foreach (var prefix in new[] { "LoSlot", "MedSlot", "HiSlot", "RigSlot", "SubSystemSlot" })
        {
            var slots = list.Where(i => i.Flag.StartsWith(prefix, StringComparison.Ordinal))
                .GroupBy(i => i.Flag)
                .OrderBy(g => SlotIndex(g.Key))
                .ToList();
            foreach (var slot in slots)
            {
                var module = slot.FirstOrDefault(i => !IsCharge(i.TypeId));
                var charge = slot.FirstOrDefault(i => IsCharge(i.TypeId));
                if (module is null)
                    continue;
                sb.Append(Name(module.TypeId));
                if (charge is not null)
                    sb.Append(", ").Append(Name(charge.TypeId));
                sb.Append('\n');
            }
            sb.Append('\n');
        }

        void Bay(Func<FitItem, bool> filter)
        {
            var bay = list.Where(filter).GroupBy(i => i.TypeId).ToList();
            if (bay.Count == 0)
                return;
            foreach (var g in bay)
                sb.Append(Name(g.Key)).Append(" x").Append(g.Sum(i => Math.Max(1, i.Quantity))).Append('\n');
            sb.Append('\n');
        }

        Bay(i => i.Flag is "DroneBay" or "FighterBay");
        Bay(i => i.Flag == "Cargo");
        return sb.ToString().TrimEnd() + "\n";
    }

    /// <summary>Flags that place an item "in" the ship's fit (slots and bays).</summary>
    public static bool IsFitFlag(string flag)
        => flag.StartsWith("LoSlot", StringComparison.Ordinal) || flag.StartsWith("MedSlot", StringComparison.Ordinal)
           || flag.StartsWith("HiSlot", StringComparison.Ordinal) || flag.StartsWith("RigSlot", StringComparison.Ordinal)
           || flag.StartsWith("SubSystemSlot", StringComparison.Ordinal)
           || flag is "DroneBay" or "FighterBay" or "Cargo";

    private static int SlotIndex(string flag)
    {
        var m = Digits().Match(flag);
        return m.Success ? int.Parse(m.Value) : 0;
    }

    [GeneratedRegex(@"\d+$")]
    private static partial Regex Digits();
}
