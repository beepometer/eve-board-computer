using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Server;

namespace EveBoardComputer.Tools;

internal enum ToolTier { Flight, Core, Extended }

internal sealed class ToolCatalogue
{
    internal sealed record Entry(string Name, ToolTier Tier, string Category, string Description, ToolSafety Safety, McpServerTool Tool)
    {
        internal bool DeferredRead => Tier != ToolTier.Flight && Safety == ToolSafety.ReadOnly;
    }

    private sealed record Listing(string Name, ToolTier Tier, string Category, string Description);

    private static readonly Listing[] Listings =
    [
        new("eve_computer", ToolTier.Flight, "board", "Read board status, alerts, watched routes, encounters, trust or linked pilots."),
        new("eve_danger", ToolTier.Flight, "navigation", "Compare system kills with the usual level for this UTC hour."),
        new("eve_dscan", ToolTier.Flight, "intel", "Assess threats, ranges, ship classes and structures on a directional scan."),
        new("eve_exploration", ToolTier.Flight, "navigation", "Look up wormholes or identify a cosmic signature."),
        new("eve_fleet", ToolTier.Flight, "fleet", "Read fleet identity, role and permitted roster."),
        new("eve_hot_systems", ToolTier.Flight, "navigation", "Rank nearby or global activity, or check jumps and kills for system IDs."),
        new("eve_intel_pilots", ToolTier.Flight, "intel", "Assess a Local roster using affiliations, standings and kill evidence."),
        new("eve_lookup", ToolTier.Flight, "reference", "Check player questions against patch history, wiki, items, missions, exploration and fitting rules."),
        new("eve_route_danger", ToolTier.Flight, "navigation", "Plan a gate path or assess gate risk and obtain a checked route."),
        new("eve_session", ToolTier.Flight, "pilot", "Read live pilot state, recent sessions and the undock briefing."),
        new("eve_set_destination", ToolTier.Flight, "navigation", "Set a checked route or add a waypoint in the EVE client."),
        new("eve_watch_propose", ToolTier.Flight, "board", "Propose a trip-bound alert for the pilot to arm."),

        new("eve_auth_login", ToolTier.Core, "pilot", "Link a pilot or add scopes through browser SSO."),
        new("eve_auth_status", ToolTier.Core, "pilot", "Check linked pilots, scopes and login recovery."),
        new("eve_board_save", ToolTier.Core, "board", "Save an evidence-backed fight debrief or quoted haul plan."),
        new("eve_briefing", ToolTier.Core, "pilot", "Read a daily briefing or the pilot's status, clones and queue."),
        new("eve_build_cost", ToolTier.Core, "industry", "Estimate materials, job cost, time and margin for a blueprint product."),
        new("eve_contract_deals", ToolTier.Core, "market", "Appraise observed public contracts near a pilot or hub."),
        new("eve_duel", ToolTier.Core, "fitting", "Estimate a matchup against fits sampled from past losses."),
        new("eve_find_agents", ToolTier.Core, "activities", "Find usable nearby agents and standing gaps to the next level."),
        new("eve_fit_check", ToolTier.Core, "fitting", "Audit EFT cost, compatible charges and pilot skill blockers."),
        new("eve_fit_stats", ToolTier.Core, "fitting", "Simulate damage, tank, capacitor, mobility and fitting limits."),
        new("eve_fw_status", ToolTier.Core, "activities", "Read faction warfare occupancy, contests and recent stats."),
        new("eve_get_market_summary", ToolTier.Core, "market", "Summarize regional bid and ask prices, spread and depth."),
        new("eve_haul_planner", ToolTier.Core, "market", "Find cargo- and budget-limited hauls or refresh a load quote."),
        new("eve_lp_store", ToolTier.Core, "market", "Rank LP offers or browse a corporation's redemption costs."),
        new("eve_me_assets", ToolTier.Core, "pilot", "Find or appraise a pilot's assets by location."),
        new("eve_me_fittings", ToolTier.Core, "fitting", "List saved in-game fits or read their EFT."),
        new("eve_me_industry", ToolTier.Core, "industry", "Read a pilot's jobs, mining, colonies or blueprints."),
        new("eve_me_killmails", ToolTier.Core, "intel", "Summarize the pilot's recent kills and losses."),
        new("eve_me_market_fees", ToolTier.Core, "market", "Estimate broker rate, relist discount and sales tax."),
        new("eve_me_notifications", ToolTier.Core, "pilot", "Summarize recent notifications and show important entries."),
        new("eve_me_orders", ToolTier.Core, "market", "Review open orders, relist costs or closed-order fills."),
        new("eve_me_ships", ToolTier.Core, "fitting", "Inspect owned ships, fittings and skill eligibility."),
        new("eve_me_skills", ToolTier.Core, "training", "Read trained and active skills, queue and training status."),
        new("eve_me_wallet", ToolTier.Core, "pilot", "Read wallet balance, journal and transactions."),
        new("eve_mission_info", ToolTier.Core, "activities", "Look up CCP mission variants, requirements, rewards and damage guidance."),
        new("eve_mission_plan", ToolTier.Core, "activities", "Plan a mission fit and approach using mission and wave evidence."),
        new("eve_open_window", ToolTier.Core, "pilot", "Open a market, info or contract window in EVE."),
        new("eve_opportunities", ToolTier.Core, "activities", "Rank active campaign objectives and freelance jobs."),
        new("eve_price_check", ToolTier.Core, "market", "Quote executable lot prices or compare hub unit prices."),
        new("eve_price_trend", ToolTier.Core, "market", "Compare live hub prices with their historical range and averages."),
        new("eve_reprocess", ToolTier.Core, "industry", "Compare raw and refined sale values, or rank ores by ISK per m³."),
        new("eve_resolve", ToolTier.Core, "reference", "Resolve exact EVE names to IDs or IDs to names."),
        new("eve_route_multi", ToolTier.Core, "navigation", "Optimize a gate route through up to 20 stops."),
        new("eve_save_fitting", ToolTier.Core, "fitting", "Save an EFT to the pilot's in-game fittings."),
        new("eve_search", ToolTier.Core, "reference", "Search EVE names by category using a linked pilot."),
        new("eve_skill_plan", ToolTier.Core, "training", "Plan skill prerequisites and training time for a linked or fresh pilot."),
        new("eve_wiki", ToolTier.Core, "reference", "Search EVE University and optionally read the top match."),
        new("eve_wormhole_shortcut", ToolTier.Core, "navigation", "Find expiring EVE-Scout shortcuts that fit the ship."),

        new("eve_abyss_check", ToolTier.Extended, "abyss", "Alpha: Simulate a fit against Abyssal rooms for a tier, weather and fleet size."),
        new("eve_abyss_last_run", ToolTier.Extended, "abyss", "Alpha: Read a pilot's last observed Abyssal run."),
        new("eve_abyss_room_detail", ToolTier.Extended, "abyss", "Alpha: Inspect a room or case from a cached Abyssal prediction."),
        new("eve_auth_logout", ToolTier.Extended, "pilot", "Forget a pilot's stored login."),
        new("eve_calendar_respond", ToolTier.Extended, "pilot", "Respond to an EVE calendar invitation."),
        new("eve_computer_write", ToolTier.Extended, "board", "Configure the board, speak, change a watch or accept a trust proposal."),
        new("eve_entity", ToolTier.Extended, "reference", "Look up public pilot, corporation, alliance or faction profiles and origins."),
        new("eve_epic_arcs", ToolTier.Extended, "activities", "List epic arcs, starting agents, restart intervals and distances."),
        new("eve_fleet_write", ToolTier.Extended, "fleet", "Invite or kick fleet members, or change the fleet MOTD."),
        new("eve_get_character_affiliations", ToolTier.Extended, "reference", "Look up corporation and alliance membership for character IDs."),
        new("eve_get_incursions", ToolTier.Extended, "activities", "List active incursions, systems, influence and boss status."),
        new("eve_get_insurance_prices", ToolTier.Extended, "market", "Look up ship insurance premiums and payouts."),
        new("eve_get_killmail", ToolTier.Extended, "intel", "Read a public killmail by ID and hash."),
        new("eve_get_market_history", ToolTier.Extended, "market", "Read daily regional ESI prices and volume for an item."),
        new("eve_get_market_orders", ToolTier.Extended, "market", "List a regional ESI order page by item, side or origin."),
        new("eve_get_market_prices", ToolTier.Extended, "market", "Read CCP average and adjusted prices by type ID."),
        new("eve_get_server_status", ToolTier.Extended, "reference", "Check Tranquility's player count, version and start time."),
        new("eve_get_sovereignty", ToolTier.Extended, "reference", "Read alliance holdings or a system's sovereignty and hub status."),
        new("eve_get_types_in_region", ToolTier.Extended, "market", "List item types with active regional orders."),
        new("eve_history", ToolTier.Extended, "pilot", "Read stored net-worth and skill-point trends, wallet flows or system presence."),
        new("eve_industry_sites", ToolTier.Extended, "industry", "Look up public facilities or system cost indices."),
        new("eve_item_catalog", ToolTier.Extended, "reference", "Look up item types, groups, categories and dogma definitions."),
        new("eve_logs_chat", ToolTier.Extended, "logs", "Read a local chat file or the latest session for a channel."),
        new("eve_logs_gamelog", ToolTier.Extended, "logs", "Summarize game log sessions or read filtered lines."),
        new("eve_logs_list", ToolTier.Extended, "logs", "List recent game, chat, market export and fleet files."),
        new("eve_logs_market_export", ToolTier.Extended, "logs", "Read prices, spread, volume and orders from a client export."),
        new("eve_map", ToolTier.Extended, "navigation", "Look up regions, constellations, systems, stations and celestial objects."),
        new("eve_me_activities", ToolTier.Extended, "activities", "Read a pilot's LP, standings and faction warfare activity."),
        new("eve_me_esi", ToolTier.Extended, "pilot", "Read raw authenticated character or corporation ESI data, including calendar events."),
        new("eve_me_trading", ToolTier.Extended, "market", "Read realized FIFO trading P&L, fees and cost-basis gaps."),
        new("eve_news", ToolTier.Extended, "reference", "List official CCP news and patch notes."),
        new("eve_redlist", ToolTier.Extended, "intel", "View or change the board's local red list."),
        new("eve_remap_plan", ToolTier.Extended, "training", "Optimize a linked pilot's attribute remap for a training plan."),
        new("eve_send_mail", ToolTier.Extended, "pilot", "Send in-game mail as the pilot."),
        new("eve_set_contact", ToolTier.Extended, "pilot", "Change EVE contacts, standings or watch-list membership."),
        new("eve_ship_mastery", ToolTier.Extended, "training", "Check a hull's certificate mastery and remaining training."),
        new("eve_static_data_status", ToolTier.Extended, "reference", "Check installed static data or inspect a build's changes."),
        new("eve_war", ToolTier.Extended, "reference", "List recent wars or read a war's parties, allies and killmails.")
    ];

    private readonly Dictionary<string, Entry> _enabled;
    internal IReadOnlyList<Entry> Entries { get; }

    public ToolCatalogue(IServiceProvider services, IConfiguration config, bool abyssEnabled)
    {
        var methods = ToolSafetyAttribute.ToolMethods;
        if (!methods.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(Listings.Select(listing => listing.Name)))
            throw new InvalidOperationException("MCP catalogue entries must match the canonical tools.");

        var allowed = ReadNames(config, "EVEBC_MCP_ALLOW");
        var denied = ReadNames(config, "EVEBC_MCP_DENY");
        Entries = Array.AsReadOnly(Listings
            .Where(listing => abyssEnabled || listing.Category != "abyss")
            .Where(listing => (allowed is null || allowed.Contains(listing.Name)) && denied?.Contains(listing.Name) != true)
            .Select(listing =>
            {
                var method = methods[listing.Name];
                var options = new McpServerToolCreateOptions { Services = services };
                // The canonical tools are static, with their dependencies supplied by the SDK.
                var tool = McpServerTool.Create(method, options: options);
                var safety = ToolSafetyAttribute.For(method)
                    ?? throw new InvalidOperationException($"Missing tool safety for {listing.Name}.");
                safety.ApplyTo(tool.ProtocolTool);
                return new Entry(listing.Name, listing.Tier, listing.Category, listing.Description, safety.Safety, tool);
            }).ToArray());
        _enabled = Entries.ToDictionary(entry => entry.Name, StringComparer.Ordinal);
    }

    internal Entry? Find(string? name) => name is null ? null : _enabled.GetValueOrDefault(name);

    private static HashSet<string>? ReadNames(IConfiguration config, string key)
    {
        if (config[key] is not { } value)
            return null;
        var names = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        foreach (string name in names)
            if (!ToolSafetyAttribute.ToolMethods.ContainsKey(name))
                throw new InvalidOperationException($"Unknown MCP tool '{name}' in {key}.");
        return names;
    }
}
