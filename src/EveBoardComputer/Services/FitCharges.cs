using EveBoardComputer.Dogma;
using EveBoardComputer.Sde;

namespace EveBoardComputer.Services;

internal static class FitCharges
{
    internal static readonly int[] ChargeGroups = [604, 605, 606, 609, 610];

    internal sealed record MissingCharge(string Module, string Slot);

    // Optional scripts are captured too. An unscripted module still operates, so it needs no warning.
    internal static bool UsesCharges(FitEngine engine, DogmaItem module)
        => engine.HasEffect(module, "turretFitted") || engine.HasEffect(module, "launcherFitted")
            || engine.HasEffect(module, "powerBooster") || engine.HasEffect(module, "fueledArmorRepair")
            || engine.HasEffect(module, "fueledShieldBoosting");

    internal static bool Compatible(FitEngine engine, DogmaItem module, DogmaItem charge)
    {
        var size = engine.Get(module, 128);
        var capacity = engine.Get(module, 38);
        return charge.CategoryId == 8 && ChargeGroups.Any(a => engine.Get(module, a) == charge.GroupId)
            && (size <= 0 || size == engine.Get(charge, 128))
            && (capacity <= 0 || engine.Get(charge, 161) <= capacity + 1e-9);
    }

    internal static MissingCharge[] Missing(FitEngine engine, FitParser.ParsedFit fit, IReadOnlyDictionary<long, long> cargo)
    {
        var candidates = cargo.Where(stack => stack.Value > 0)
            .Select(stack => engine.Make(stack.Key, ItemKind.Charge)).Where(c => c.CategoryId == 8).ToArray();
        var slots = fit.Modules.ToDictionary(m => m.Flag);
        return engine.Modules.Where(m => m.State >= ModuleState.Online && UsesCharges(engine, m)
            && !(m.Charge is { } loaded && slots[m.Flag].LoadedQuantity is not <= 0 && Compatible(engine, m, loaded))
            && !candidates.Any(c => Compatible(engine, m, c)))
            .Select(m => new MissingCharge(m.Name, m.Flag)).ToArray();
    }

    internal static MissingCharge[] Missing(SdeLite sde, DogmaData dogma, FitParser.ParsedFit fit)
    {
        var engine = new FitEngine(dogma, sde, fit.ShipTypeId);
        foreach (var m in fit.Modules)
            engine.AddModule(m.TypeId, m.Flag, m.State, m.ChargeTypeId);
        return Missing(engine, fit, fit.Cargo);
    }
}
