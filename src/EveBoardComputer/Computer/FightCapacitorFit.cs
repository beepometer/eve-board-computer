using EveBoardComputer.Dogma;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

internal sealed record FightCapacitorFit(double Capacity, double RechargeSeconds, double RepairPerSecond,
    double PropulsionPerSecond, FightCapacitorFit.Weapon[] Weapons, FightCapacitorFit.Booster[] Boosters,
    IReadOnlyDictionary<long, long> Cargo)
{
    internal sealed record Weapon(string Name, double Usage, double CycleSeconds);
    internal sealed record Round(long TypeId, double Gj, int Clip);
    internal sealed record Booster(double CycleSeconds, double ReloadSeconds, Round? Loaded, int LoadedCount, Round[] Reloads);

    internal static FightCapacitorFit Read(FitEngine engine, FitParser.ParsedFit fit)
    {
        const int CapCapacity = 482, CapRecharge = 55, CapNeed = 6, Duration = 73, RateOfFire = 51,
            CapacitorBonus = 67, ModuleCapacity = 38, ChargeVolume = 161, ReloadTime = 1795;
        var cargo = fit.Cargo.Where(s => s.Value > 0)
            .Select(s => engine.Make(s.Key, ItemKind.Charge)).Where(c => c.CategoryId == 8).ToArray();
        var slots = fit.Modules.ToDictionary(m => m.Flag);
        var weapons = new List<Weapon>();
        var boosters = new List<Booster>();
        double repair = 0, prop = 0;
        foreach (var module in engine.Modules.Where(m => m.State >= ModuleState.Active))
        {
            double G(int attribute) => engine.Get(module, attribute);
            bool Has(string effect) => engine.HasEffect(module, effect);
            var weapon = Has("turretFitted") || Has("launcherFitted") || Has("ChainLightning");
            var cycle = G(weapon ? RateOfFire : Duration) / 1000;
            if (cycle <= 0) continue;
            if (Has("powerBooster"))
            {
                var loaded = module.Charge is { } c && ReadRound(c) is { } round ? round : null;
                var reloads = cargo.Select(ReadRound).OfType<Round>().OrderByDescending(r => r.Gj).ToArray();
                var count = loaded is null ? 0 : (int)Math.Clamp(slots[module.Flag].LoadedQuantity ?? loaded.Clip, 0, loaded.Clip);
                if (count > 0 || reloads.Length != 0)
                    boosters.Add(new(cycle, G(ReloadTime) is > 0 and var reload ? reload / 1000 : 10, loaded, count, reloads));
                continue;
            }

            var usage = G(CapNeed) / cycle;
            if (usage <= 0) continue;
            if (weapon) weapons.Add(new(module.Name, usage, cycle));
            else if (Has("armorRepair") || Has("fueledArmorRepair") || Has("shieldBoosting") || Has("fueledShieldBoosting"))
                repair += usage;
            else if (Has("moduleBonusMicrowarpdrive") || Has("moduleBonusAfterburner"))
                prop += usage;

            Round? ReadRound(DogmaItem charge)
            {
                var volume = engine.Get(charge, ChargeVolume);
                var gj = engine.Get(charge, CapacitorBonus);
                var clip = volume > 0 ? (int)Math.Floor(G(ModuleCapacity) / volume + 1e-9) : 0;
                return clip > 0 && gj > 0 && FitCharges.Compatible(engine, module, charge) ? new(charge.TypeId, gj, clip) : null;
            }
        }
        var weaponGroups = weapons.GroupBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new Weapon(g.Key, g.Sum(w => w.Usage), g.Max(w => w.CycleSeconds))).ToArray();
        var boosterCargo = boosters.SelectMany(b => b.Reloads).Select(r => r.TypeId).Distinct()
            .ToDictionary(id => id, id => fit.Cargo[id]);
        return new(engine.Get(engine.Ship, CapCapacity), engine.Get(engine.Ship, CapRecharge) / 1000,
            repair, prop, weaponGroups, boosters.ToArray(), boosterCargo);
    }
}
