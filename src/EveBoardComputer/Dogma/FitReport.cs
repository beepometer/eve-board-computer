using System.Text.Json.Serialization;

namespace EveBoardComputer.Dogma;

// The numbers FitStats works out for one fit. The JSON names are eve_fit_stats' output ("stats"),
// so a tool can return the report as it is; code reads the typed properties.

/// <summary>An engine-evaluated fit: fitting, tank, capacitor, damage, navigation, targeting.</summary>
public sealed record FitReport(
    [property: JsonPropertyName("ship")] string Ship,
    [property: JsonPropertyName("fitting")] FittingReport Fitting,
    [property: JsonPropertyName("tank")] TankReport Tank,
    [property: JsonPropertyName("capacitor")] CapacitorReport Capacitor,
    [property: JsonPropertyName("damage")] DamageReport Damage,
    [property: JsonPropertyName("navigation")] NavigationReport Navigation,
    [property: JsonPropertyName("targeting")] TargetingReport Targeting);

/// <summary>Values per damage type (resists in %, or damage per second).</summary>
public sealed record DamageSplit(
    [property: JsonPropertyName("em")] double Em,
    [property: JsonPropertyName("thermal")] double Thermal,
    [property: JsonPropertyName("kinetic")] double Kinetic,
    [property: JsonPropertyName("explosive")] double Explosive)
{
    /// <summary>em, thermal, kinetic, explosive.</summary>
    public double[] ToArray() => [Em, Thermal, Kinetic, Explosive];

    /// <summary>The shares of the total (null when there is nothing).</summary>
    public double[]? Shares()
    {
        var v = ToArray();
        var sum = v.Sum();
        return sum > 0 ? v.Select(x => x / sum).ToArray() : null;
    }
}

public sealed record FittingReport(
    [property: JsonPropertyName("cpu")] string Cpu,
    [property: JsonPropertyName("powergrid")] string Powergrid,
    [property: JsonPropertyName("calibration")] string Calibration,
    [property: JsonPropertyName("cpu_ok")] bool CpuOk,
    [property: JsonPropertyName("powergrid_ok")] bool PowergridOk,
    [property: JsonPropertyName("slots")] SlotsReport Slots);

public sealed record SlotsReport(
    [property: JsonPropertyName("high")] string High,
    [property: JsonPropertyName("mid")] string Mid,
    [property: JsonPropertyName("low")] string Low,
    [property: JsonPropertyName("rig")] string Rig,
    [property: JsonPropertyName("turrets")] string Turrets,
    [property: JsonPropertyName("launchers")] string Launchers);

/// <param name="ActiveRepEhpPerSecond">Sustained active tank, including reloads for charged ancillary modules.</param>
/// <param name="ArmorRepHpPerSecond">Sustained raw armor repair, including reloads for paste-loaded repairers.</param>
/// <param name="ShieldBoostHpPerSecond">Sustained raw shield boosting, including reloads for charged ancillary boosters.</param>
public sealed record TankReport(
    [property: JsonPropertyName("ehp")] double Ehp,
    [property: JsonPropertyName("hp")] double Hp,
    [property: JsonPropertyName("profile")] string Profile,
    [property: JsonPropertyName("layers")] List<LayerReport> Layers,
    [property: JsonPropertyName("reactive_hardener")] DamageSplit? ReactiveHardener,
    [property: JsonPropertyName("active_rep_ehp_per_s")] double ActiveRepEhpPerSecond,
    [property: JsonPropertyName("armor_rep_hp_per_s")] double? ArmorRepHpPerSecond,
    [property: JsonPropertyName("shield_boost_hp_per_s")] double? ShieldBoostHpPerSecond,
    [property: JsonPropertyName("passive_shield_regen_ehp_per_s")] double PassiveShieldRegenEhpPerSecond)
{
    /// <summary>Active tank while ancillary modules have charges loaded.</summary>
    [JsonPropertyName("burst_rep_ehp_per_s")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? BurstRepEhpPerSecond { get; init; }

    /// <summary>Raw armor repair while paste is loaded.</summary>
    [JsonPropertyName("armor_burst_rep_hp_per_s")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ArmorBurstRepHpPerSecond { get; init; }

    /// <summary>Raw shield boosting while charges are loaded.</summary>
    [JsonPropertyName("shield_burst_boost_hp_per_s")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ShieldBurstBoostHpPerSecond { get; init; }

    /// <summary>The layer "shield", "armor" or "hull".</summary>
    public LayerReport Layer(string name) => Layers.First(l => l.Layer == name);
}

public sealed record LayerReport(
    [property: JsonPropertyName("layer")] string Layer,
    [property: JsonPropertyName("hp")] double Hp,
    [property: JsonPropertyName("resists_pct")] DamageSplit ResistsPct,
    [property: JsonPropertyName("ehp")] double Ehp);

public sealed record CapacitorReport(
    [property: JsonPropertyName("capacity")] double Capacity,
    [property: JsonPropertyName("recharge_s")] double RechargeSeconds,
    [property: JsonPropertyName("peak_regen_per_s")] double PeakRegenPerSecond,
    [property: JsonPropertyName("usage_per_s")] double UsagePerSecond,
    [property: JsonPropertyName("booster_per_s")] double? BoosterPerSecond,
    [property: JsonPropertyName("stable")] bool Stable,
    [property: JsonPropertyName("stable_at_pct")] double StableAtPct,
    [property: JsonPropertyName("lasts")] string? Lasts);

public sealed record DamageReport(
    [property: JsonPropertyName("dps")] double Dps,
    [property: JsonPropertyName("weapon_dps")] double WeaponDps,
    [property: JsonPropertyName("drone_dps")] double? DroneDps,
    [property: JsonPropertyName("volley")] double Volley,
    [property: JsonPropertyName("weapon_volley")] double? WeaponVolley,
    [property: JsonPropertyName("by_type_dps")] DamageSplit ByTypeDps,
    [property: JsonPropertyName("weapons")] List<WeaponReport> Weapons,
    [property: JsonPropertyName("drones_launched")] List<string>? DronesLaunched)
{
    [JsonIgnore] internal IReadOnlyList<DroneWeaponReport> DroneWeapons { get; init; } = [];
}

internal sealed record DroneWeaponReport(string Name, int Count, double[] Volley, double Cycle,
    WeaponApplication Application, double TravelSpeed, double OrbitSpeed, double OrbitM, double VelocityTime = 0);

public sealed record WeaponReport(
    [property: JsonPropertyName("weapon")] string Weapon,
    [property: JsonPropertyName("charge")] string Charge,
    [property: JsonPropertyName("dps")] double Dps,
    [property: JsonPropertyName("volley")] double Volley,
    [property: JsonPropertyName("range")] string Range)
{
    /// <summary>How the weapon applies damage (for the duel's range model); not part of eve_fit_stats' output.</summary>
    [JsonIgnore] internal double[] DamageByType { get; init; } = [];
    [JsonIgnore] internal double CycleSeconds { get; init; }
    [JsonIgnore] internal WeaponSpool Spool { get; init; }
    [JsonIgnore] internal double ChainRangeM { get; init; }
    [JsonIgnore] internal int ChainTargets { get; init; }
    [JsonIgnore] internal string Slot { get; init; } = "";
    [JsonIgnore] public WeaponApplication? Application { get; init; }
}

/// <summary>
/// A weapon's application numbers: turrets by optimal, falloff and tracking (rad/s, rated at the
/// turret's optimal signature radius, 40 km for every turret today), missiles by flight range, explosion radius and velocity and the
/// damage reduction factor.
/// </summary>
public sealed record WeaponApplication(bool Missile, double OptimalM, double FalloffM, double Tracking, double OptimalSigRadiusM,
    double FlightRangeM, double ExplosionRadiusM, double ExplosionVelocity, double Drf);

public sealed record NavigationReport(
    [property: JsonPropertyName("max_velocity")] double MaxVelocity,
    [property: JsonPropertyName("velocity_with_prop")] double? VelocityWithProp,
    [property: JsonPropertyName("prop_module")] string? PropModule,
    [property: JsonPropertyName("align_time_s")] double AlignTimeSeconds,
    [property: JsonPropertyName("warps_in_s")] double WarpsInSeconds,
    [property: JsonPropertyName("align_with_prop_s")] double? AlignWithPropSeconds,
    [property: JsonPropertyName("mass_kg")] double MassKg,
    [property: JsonPropertyName("signature_m")] double SignatureM,
    [property: JsonPropertyName("signature_with_prop_m")] double? SignatureWithPropM,
    [property: JsonPropertyName("warp_speed_au_s")] double WarpSpeedAuPerSecond)
{
    /// <summary>Top speed with the prop module running, else without one.</summary>
    public double Speed() => VelocityWithProp ?? MaxVelocity;

    /// <summary>Align time with the prop module running (it adds mass), else without one.</summary>
    public double Align() => AlignWithPropSeconds ?? AlignTimeSeconds;
}

public sealed record TargetingReport(
    [property: JsonPropertyName("lock_range_km")] double LockRangeKm,
    [property: JsonPropertyName("scan_resolution_mm")] double ScanResolutionMm,
    [property: JsonPropertyName("max_targets")] double MaxTargets);
