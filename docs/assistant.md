# Assistant walkthroughs

These examples use Demo Pilot and sample prices. The tool calls show what your Assistant can check with your own character and current market data.

### Cut the cost of my Confessor

> My Confessor costs too much to lose. Make it cheaper but nearly as good.

- `eve_fit_stats(fit="current", skills="mine")` · Demo Pilot’s fitted Confessor and stats in all three modes.
- `eve_fit_stats(fit=<budget fit>, skills="mine")` · Simulated the four T2 swaps with the same skills.
- `eve_price_check(view="quote", hub="amarr", items=<current fit>)` · 402M ISK to replace.
- `eve_fit_check(eft=<budget fit>, hub="amarr")` · 96.1M ISK to replace. Demo Pilot can fly it now.

**Keep the Confessor.** Spend 3.56M ISK on Heat Sink II, 200mm Steel Plates II, Small Armor Repairer II and 1MN Afterburner II. Keep 50 of your 492 nanite paste aboard. Sharpshooter DPS goes from 449 to 439, Defense EHP from 11.1k to 10.9k, and cap is stable at 39%. Rep drops from 94 to 76 EHP/s and Propulsion speed from 943 to 835 m/s. Amarr buy orders quote 149.8M ISK before tax for the four takeoffs.

For other owned ships, `eve_me_ships(view="eligibility")` checks hull and module requirements. Use `view="inventory"` with `itemId` and `detail="eft"` to export a fit.

### Compare VNI fits

> How does my Confessor compare with recent Vexor Navy Issue fits?

- `eve_computer(action="status")` · Demo Pilot in Amarr.
- `eve_fit_stats(fit="current", skills="mine")` · 11k EHP in Defense and 337 paper DPS with Conflag.
- `eve_duel(ship="Vexor Navy Issue")` · Three recent VNI loss fits, each with a scram.
- For a recorded encounter, use `eve_computer(action="debrief")` to find its ID, then `eve_computer(action="fight", id=<encounter ID>)`. Use `eve_logs_gamelog(view="summary")` for session totals.

The three sampled fits have 26–30k EHP against the Confessor’s damage mix. One has a neutralizer. The tank-time estimates use constant repair rates. In Amarr, aggressing without a legal PvP flag brings CONCORD.

### Haul from Amarr to Jita

> I've got 100M and 5,000 m³ of cargo. What's worth hauling from Amarr to Jita right now? If it's worth the trip, set my destination.

- `eve_me_market_fees(location_id=60003760)` · 7.5% sales tax at Jita 4-4.
- `eve_haul_planner(from="amarr", to="jita", budget=100000000, cargo=5000)` · Four SARO Enforcement Boosters, 4 m³ (30 Nov 2026).
- `eve_get_market_orders(regionId=10000002, typeId=98137, locationId=60003760, orderType="buy")` · Jita bid at 13.89M ISK for up to 14.
- `eve_route_danger(view="risk", character="Demo Pilot", origin="Amarr", destination="60003760", flag="shortest")` · 11 jumps via Ahbazon (0.4), with zero reported PvP kills there in three hours.
- After you approve that path and its low-sec jumps, `eve_set_destination(character="Demo Pilot", destination="60003760", checkedRoute=<summary.checked_route>, allowInsecureRoute=true)` sets the checked path. For a long path, pass `summary.checked_route_ref` as `checkedRouteRef`.

**Take the four boosters in your Council Diplomatic Shuttle.** They fit in its 10 m³ hold. Spend 36.136M ISK in Amarr VIII and instant-sell at Jita 4-4 for 15.257M ISK profit after sales tax.

## Tool catalogue

- The default MCP profile lists flight tools and actions. Use `eve_lookup` for sourced answers, with `detail="wiki_results"` to find EVE University articles or `detail="wiki_text"` to read the top article's extract. Use `eve_tool_index` to find other tools and get their call syntax.
- Use `eve_build_cost` to estimate a blueprint's materials and job cost, or `eve_get_sovereignty` to check who holds a system.
- Ask `eve_wormhole_shortcut` for a route through Thera or Turnur. It gives the entry signature and the signature to scan inside the hub for your exit, when available.
- Ask `eve_mission_plan` to compare incoming damage and tank time wave by wave for your fit. The planner keeps spawn ranges like “2–3” from the mission guide.
- `eve_contract_deals` looks for public contracts near you and within three jumps of each selected hub, and shows the age of the snapshot it searched.

Set `EVEBC_MCP_CATALOGUE=native` in the MCP server environment at startup to list every enabled tool directly. Both profiles accept comma-separated canonical names in `EVEBC_MCP_ALLOW` and `EVEBC_MCP_DENY` to restrict discovery and calls. Use native if your client applies per-read-tool rules by name.
