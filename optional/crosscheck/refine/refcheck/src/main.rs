// SPDX-License-Identifier: AGPL-3.0-or-later
// This program links refine (AGPL-3.0), so it is AGPL too; it is a separate test tool, not part of EVE Board Computer.
//! Fit stats from DarkFenX's refine engine (AGPL), for cross-checking EVE Board Computer.
//! Usage: refcheck <sde_dir> <fits.json> > out.json
#![feature(default_field_values)]
use rc::*;
use rc::{AttrId, EveAttrId, ItemCommon};
use rc::stats::{StatCapSim, StatCapSimStagger, StatCritOptions, StatDmgEntry, StatDmgItemKinds, StatEhpLayer, StatTimeOptions};
use serde::Deserialize;
use serde_json::json;

#[derive(Deserialize)]
struct Mod { type_id: i32, rack: String, charge: Option<i32>, state: Option<String> }
#[derive(Deserialize)]
struct Drone { type_id: i32, count: u32 }
#[derive(Deserialize)]
struct FitIn { name: String, ship: i32, stance: Option<i32>, modules: Vec<Mod>, rigs: Vec<i32>, drones: Vec<Drone>, skills: Vec<i32>,
    #[serde(default)] overload: bool, #[serde(default)] boosters: Vec<i32>, #[serde(default)] sw_effects: Vec<i32>, #[serde(default)] dps_profile: Option<[f64; 4]> }

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let edh = redh::SdeFsEdh::new(&args[1]).into();
    let src = Src::new(&edh, None).expect("source");
    let fits: Vec<FitIn> = serde_json::from_str(&std::fs::read_to_string(&args[2]).unwrap()).unwrap();
    let mut out = Vec::new();
    for f in fits {
        let mut sol = SolOwned::new(&src);
        let profile = f.dps_profile.map(|p| DpsProfile {
            em: PValue::from_f64_clamped(p[0]), thermal: PValue::from_f64_clamped(p[1]),
            kinetic: PValue::from_f64_clamped(p[2]), explosive: PValue::from_f64_clamped(p[3]), .. });
        if let Some(p) = profile { sol.set_default_incoming_dps(p); }
        for e in &f.sw_effects { sol.add_sw_effect(ItemTypeId::from_i32(*e)); }
        let mut fit = sol.add_fit();
        fit.set_character(ItemTypeId::from_i32(1373));
        fit.set_ship(ItemTypeId::from_i32(f.ship), None, None);
        if let Some(s) = f.stance { fit.set_stance(ItemTypeId::from_i32(s)); }
        for s in &f.skills { let _ = fit.add_skill(ItemTypeId::from_i32(*s), SkillLevel::from_i32_clamped(5)); }
        for m in f.modules.iter().filter(|m| m.type_id != 4403) {
            let rack = match m.rack.as_str() { "high" => ModRack::High, "mid" => ModRack::Mid, _ => ModRack::Low };
            let state = match m.state.as_deref() { Some("online") => ModuleState::Online, Some("offline") => ModuleState::Offline, _ if f.overload => ModuleState::Overload, _ => ModuleState::Active };
            if let Ok(mut module) = fit.add_module(rack, AddMode::Equip, ItemTypeId::from_i32(m.type_id), state) {
                if let Some(c) = m.charge { module.set_charge_type_id(ItemTypeId::from_i32(c)); }
            }
        }
        for b in &f.boosters { fit.add_booster(ItemTypeId::from_i32(*b)); }
        for r in &f.rigs { fit.add_rig(ItemTypeId::from_i32(*r)); }
        for d in &f.drones { for _ in 0..d.count { fit.add_drone(ItemTypeId::from_i32(d.type_id), MinionState::Engaging, None, None); } }

        // Reactive Armor Hardeners (4403) go in last, so their adapted resonances can be printed to stderr
        for m in f.modules.iter().filter(|m| m.type_id == 4403) {
            if let Ok(mut module) = fit.add_module(ModRack::Low, AddMode::Equip, ItemTypeId::from_i32(m.type_id), ModuleState::Active) {
                let v: Vec<f64> = [267, 270, 269, 268].iter().map(|a| module.get_attr(&AttrId::Eve(EveAttrId::from_i32(*a))).map(|x| x.modified.into_f64()).unwrap_or(-1.0)).collect();
                eprintln!("RAH {} em/th/kin/exp resonance {:?}", f.name, v);
            }
        }
        let mut st = fit.stats();
        let dmg = st.get_stat_dmg(StatDmgItemKinds::new(true), StatTimeOptions::default(), StatCritOptions::Exclude);
        let sum = |e: &StatDmgEntry| e.em.into_f64() + e.thermal.into_f64() + e.kinetic.into_f64() + e.explosive.into_f64();
        let hp = st.get_stat_hp().ok();
        let ehp = st.get_stat_ehp(profile).ok();
        let res = st.get_stat_resists().ok();
        let layer_ehp = |l: Option<StatEhpLayer>| l.map(|l| l.buffer.into_f64()).unwrap_or(0.0);
        let cap = st.get_stat_cap_sim(UnitInterval::from_f64_clamped(1.0), None, &StatCapSimStagger::new(false), None).ok();
        let cpu = st.get_stat_cpu();
        let pg = st.get_stat_powergrid();
        out.push(json!({
            "name": f.name,
            "dps": sum(&dmg.dps), "volley": sum(&dmg.volley),
            "ehp_total": ehp.map(|e| layer_ehp(e.shield) + layer_ehp(e.armor) + layer_ehp(e.hull)),
            "hp": hp.map(|h| json!({"shield": h.shield.buffer.into_f64(), "armor": h.armor.buffer.into_f64(), "hull": h.hull.buffer.into_f64()})),
            "resists": res.map(|r| json!({
                "shield": {"em": r.shield.em.into_f64(), "thermal": r.shield.thermal.into_f64(), "kinetic": r.shield.kinetic.into_f64(), "explosive": r.shield.explosive.into_f64()},
                "armor": {"em": r.armor.em.into_f64(), "thermal": r.armor.thermal.into_f64(), "kinetic": r.armor.kinetic.into_f64(), "explosive": r.armor.explosive.into_f64()},
                "hull": {"em": r.hull.em.into_f64(), "thermal": r.hull.thermal.into_f64(), "kinetic": r.hull.kinetic.into_f64(), "explosive": r.hull.explosive.into_f64()}})),
            "max_speed": st.get_stat_speed().ok().map(|v| v.into_f64()),
            "align_time": st.get_stat_align_time().ok().map(|v| v.into_f64()),
            "signature": st.get_stat_sig_radius().ok().map(|v| v.into_f64()),
            "lock_range_km": st.get_stat_lock_range().ok().map(|v| v.into_f64() / 1000.0),
            "scan_res": st.get_stat_scan_res().ok().map(|v| v.into_f64()),
            "cap_capacity": st.get_stat_cap_amount().ok().map(|v| v.into_f64()),
            "cap_stable": cap.as_ref().map(|c| matches!(c, StatCapSim::Stable(_))),
            "cap_state": cap.as_ref().map(|c| match c { StatCapSim::Stable(p) => p.into_f64() * 100.0, StatCapSim::Time(t) => t.into_f64() }),
            "cpu_used": cpu.used.into_f64(), "pg_used": pg.used.into_f64(),
        }));
    }
    println!("{}", serde_json::to_string_pretty(&out).unwrap());
}
