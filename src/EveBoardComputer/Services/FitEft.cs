using System.Text.RegularExpressions;
using EveBoardComputer.Sde;
using EveBoardComputer.Tools;

namespace EveBoardComputer.Services;

internal sealed record FitInput(FitItemResolver.Match? Hull, string HullName, string? Name,
    List<FitInput.Line> Lines, List<string> Unknown, List<FitItemResolution> Resolutions)
{
    internal sealed record Line(int Section, string? EmptySlot, FitItemResolver.Match? Item = null,
        FitItemResolver.Match? Charge = null, long Quantity = 1, bool Stack = false, bool Offline = false, string? Input = null);

    internal static string? Warning(IReadOnlyCollection<string> unknown, string consequence)
        => unknown.Count == 0 ? null : $"{unknown.Count} not recognised; {consequence}";

    internal static IReadOnlyCollection<FitItemResolution>? Notes(IReadOnlyCollection<FitItemResolution> resolutions)
        => resolutions.Count == 0 ? null : resolutions;
}

/// <summary>Shared EFT reader for simulation, saving and appraisal.</summary>
internal static partial class FitEft
{
    internal static bool HasHeader(string text)
        => Header().IsMatch(text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.TrimStart('\uFEFF') ?? "");

    internal static FitInput Parse(string eft, SdeLite sde, bool requirePositiveQuantity = false)
    {
        var lines = eft.Split('\n').Select(line => line.Trim().TrimStart('\uFEFF')).ToList();
        var headerIndex = lines.FindIndex(line => Header().IsMatch(line));
        if (headerIndex < 0)
            throw new ArgumentException("EFT text needs a header like [Ship, Fit name].");

        var resolver = FitItemResolver.For(sde);
        var unknown = new List<string>();
        var resolutions = new List<FitItemResolution>();
        void Record(string input, FitItemResolver.Match? item)
        {
            if (item is null) unknown.Add(input);
            else if (item.Describe(input) is { } note) resolutions.Add(note);
        }

        var header = lines[headerIndex][1..^1].Split(',', 2, StringSplitOptions.TrimEntries);
        var hull = resolver.ResolveHull(header[0]);
        Record(header[0], hull);

        var items = new List<FitInput.Line>();
        var mutationReferences = new HashSet<string>(StringComparer.Ordinal);
        var inMutationDetails = false;
        var section = 0;
        var sawItem = false;
        foreach (var line in lines.Skip(headerIndex + 1))
        {
            if (line.Length == 0)
            {
                inMutationDetails = false;
                if (sawItem) { section++; sawItem = false; }
                continue;
            }
            if (MutationDetail().Match(line) is { Success: true } detail && mutationReferences.Contains(detail.Groups[1].Value))
                inMutationDetails = true;
            if (inMutationDetails) continue;

            sawItem = true;
            if (Eft.EmptySlotFamily(line) is { } slot)
            {
                items.Add(new(section, slot));
                continue;
            }

            var text = line;
            var mutation = MutationSuffix().Match(text);
            if (mutation.Success)
            {
                mutationReferences.Add(mutation.Groups[1].Value);
                text = text[..mutation.Index].TrimEnd();
            }

            var offline = text.EndsWith("/offline", StringComparison.OrdinalIgnoreCase);
            if (offline) text = text[..^"/offline".Length].TrimEnd();
            var wholeItem = resolver.Resolve(text, mutation.Success);
            var qty = wholeItem is null ? Quantity().Match(text) : Match.Empty;
            long quantity = 1;
            var stack = false;
            if (requirePositiveQuantity && qty.Success &&
                (!long.TryParse(qty.Groups["amount"].Value.Replace(",", ""), out var count) || count <= 0))
                throw new ArgumentException($"Invalid quantity in '{line}'.", "items");
            if (qty.Success && long.TryParse(qty.Groups["amount"].Value.Replace(",", ""), out var amount))
            {
                text = qty.Groups["item"].Value.Trim();
                wholeItem = resolver.Resolve(text, mutation.Success);
                quantity = Math.Max(1, amount);
                stack = true;
            }

            var name = text;
            var module = wholeItem;
            FitItemResolver.Match? charge = null;
            var chargeAt = text.LastIndexOf(',');
            var parenthesized = chargeAt < 0 && text.EndsWith(')');
            if (parenthesized) chargeAt = text.LastIndexOf(" (", StringComparison.Ordinal);
            string? loadedName = null;
            if (module is null && chargeAt > 0)
            {
                var candidateName = text[..chargeAt].TrimEnd();
                var candidate = resolver.Resolve(candidateName, mutation.Success);
                var chargeText = parenthesized ? text[(chargeAt + 2)..^1].Trim() : text[(chargeAt + 1)..].Trim();
                var loaded = resolver.Resolve(chargeText);
                if (loaded is not null && resolver.Category(loaded.Id) is { } chargeCategory && chargeCategory != 8)
                    loaded = null;
                if (!parenthesized || loaded is not null || candidate is not null)
                    (name, module, loadedName, charge) = (candidateName, candidate, chargeText, loaded);
            }
            Record(mutation.Success ? line : name, module);
            if (loadedName is not null) Record(loadedName, charge);
            // A leading count on an old guide's fitted module describes a rack, while EFT
            // uses a trailing quantity for loose items.
            if (qty.Groups["prefix"].Success && module is not null && resolver.Category(module.Id) is 7 or 32 or 66)
            {
                if (quantity > 8) throw new ArgumentException($"A rack can have at most 8 copies of '{name}'.");
                stack = false;
            }
            items.Add(new(section, null, module, charge, quantity, stack, offline, name));
        }
        if (hull is not null)
            FitSubsystemRework.Apply(hull.Id, sde, items, resolutions);
        return new(hull, header[0], header.Length > 1 ? header[1] : null, items, unknown, resolutions);
    }

    [GeneratedRegex(@"^\uFEFF?\[(?!Empty\b)(?!\d+\])[^,\]][^\]]*\]$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Header();

    [GeneratedRegex(@"\s*\[(\d+)\]$")]
    private static partial Regex MutationSuffix();

    [GeneratedRegex(@"^\[(\d+)\]")]
    private static partial Regex MutationDetail();

    [GeneratedRegex(@"^(?:(?<prefix>(?<amount>[+-]?\d[\d,]*)\s*[x×])\s+(?<item>.+)|(?<item>.+?)\s*[x×]\s*(?<amount>[+-]?\d[\d,]*))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Quantity();
}
