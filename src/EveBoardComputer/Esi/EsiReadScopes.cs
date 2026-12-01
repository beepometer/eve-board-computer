using System.Text.RegularExpressions;
using EveBoardComputer.Auth;

namespace EveBoardComputer.Esi;

/// <summary>Scopes for the authenticated GET routes used by character tools, including eve_me_esi.</summary>
internal static partial class EsiReadScopes
{
    internal const string Location = "esi-location.read_location.v1";
    internal const string Skills = "esi-skills.read_skills.v1";
    internal const string Structure = "esi-universe.read_structures.v1";
    internal const string Wallet = "esi-wallet.read_character_wallet.v1";

    internal static void Require(StoredCharacter pilot, string path)
    {
        if (Missing(pilot, path) is { } message)
            throw new NotLoggedInException(message);
    }

    internal static string? Missing(StoredCharacter pilot, string path)
        => Required(path) is { } scope && !pilot.Scopes.Contains(scope)
            ? $"{pilot.Name}'s login lacks {scope}. Use eve_auth_login with character '{pilot.Name}' and scope 'read'."
            : null;

    [GeneratedRegex(@"/[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}(?=/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex UuidSegment();

    // ESI OpenAPI, compatibility date 2026-11-19. Public and unlisted routes have no local scope check.
    private static string? Required(string path) => UuidSegment().Replace(EsiClient.Template(path), "/{}") switch
    {
        "/characters/{}/access-lists" or "/characters/{}/access-lists/{}" => "esi-access.read_lists.v1",
        "/characters/{}/agents_research" => "esi-characters.read_agents_research.v1",
        "/characters/{}/assets" => "esi-assets.read_assets.v1",
        "/characters/{}/attributes" or "/characters/{}/skills" => Skills,
        "/characters/{}/blueprints" => "esi-characters.read_blueprints.v1",
        "/characters/{}/calendar" or
        "/characters/{}/calendar/{}" or
        "/characters/{}/calendar/{}/attendees" => "esi-calendar.read_calendar_events.v1",
        "/characters/{}/clones" => "esi-clones.read_clones.v1",
        "/characters/{}/contacts" or "/characters/{}/contacts/labels" => "esi-characters.read_contacts.v1",
        "/characters/{}/contracts" or
        "/characters/{}/contracts/{}/bids" or
        "/characters/{}/contracts/{}/items" => "esi-contracts.read_character_contracts.v1",
        "/characters/{}/cosmetics/skinr" or
        "/characters/{}/cosmetics/skinr/components" or
        "/characters/{}/paragon-hub/skinr" => "esi.cosmetic.char:read",
        "/characters/{}/fatigue" => "esi-characters.read_fatigue.v1",
        "/characters/{}/fittings" => "esi-fittings.read_fittings.v1",
        "/characters/{}/fleet" or "/fleets/{}" or "/fleets/{}/members" or "/fleets/{}/wings" => SsoOptions.FleetReadScope,
        "/characters/{}/freelance-jobs" or "/characters/{}/freelance-jobs/{}/participation" => "esi-characters.read_freelance_jobs.v1",
        "/characters/{}/fw/stats" => "esi-characters.read_fw_stats.v1",
        "/characters/{}/implants" => "esi-clones.read_implants.v1",
        "/characters/{}/industry/jobs" => "esi-industry.read_character_jobs.v1",
        "/characters/{}/killmails/recent" => "esi-killmails.read_killmails.v1",
        "/characters/{}/location" => Location,
        "/characters/{}/loyalty/points" => "esi-characters.read_loyalty.v1",
        "/characters/{}/mail" or
        "/characters/{}/mail/labels" or
        "/characters/{}/mail/lists" or
        "/characters/{}/mail/{}" => "esi-mail.read_mail.v1",
        "/characters/{}/medals" => "esi-characters.read_medals.v1",
        "/characters/{}/mercenary-tactical-operations" or
        "/characters/{}/mercenary-tactical-operations/{}" => "esi-activities.read_character.v1",
        "/characters/{}/military-campaigns/objectives" or
        "/characters/{}/military-campaigns/objectives/{}" => "esi.activity.char:read",
        "/characters/{}/mining" => "esi-industry.read_character_mining.v1",
        "/characters/{}/notifications" or "/characters/{}/notifications/contacts" => "esi-characters.read_notifications.v1",
        "/characters/{}/online" => "esi-location.read_online.v1",
        "/characters/{}/orders" or "/characters/{}/orders/history" => "esi-markets.read_character_orders.v1",
        "/characters/{}/planets" or "/characters/{}/planets/{}" => "esi-planets.manage_planets.v1",
        "/characters/{}/roles" => "esi-characters.read_corporation_roles.v1",
        "/characters/{}/search" => "esi-search.search_structures.v1",
        "/characters/{}/ship" => "esi-location.read_ship_type.v1",
        "/characters/{}/skillqueue" => "esi-skills.read_skillqueue.v1",
        "/characters/{}/standings" => "esi-characters.read_standings.v1",
        "/characters/{}/structures/mercenary-dens" or "/characters/{}/structures/mercenary-dens/{}" => "esi-structures.read_character.v1",
        "/characters/{}/titles" => "esi-characters.read_titles.v1",
        "/characters/{}/wallet" or
        "/characters/{}/wallet/journal" or
        "/characters/{}/wallet/transactions" => Wallet,
        "/corporations/{}/assets" => "esi-assets.read_corporation_assets.v1",
        "/corporations/{}/blueprints" => "esi-corporations.read_blueprints.v1",
        "/corporations/{}/contacts" or "/corporations/{}/contacts/labels" => "esi-corporations.read_contacts.v1",
        "/corporations/{}/containers/logs" => "esi-corporations.read_container_logs.v1",
        "/corporations/{}/contracts" or
        "/corporations/{}/contracts/{}/bids" or
        "/corporations/{}/contracts/{}/items" => "esi-contracts.read_corporation_contracts.v1",
        "/corporations/{}/customs_offices" => "esi-planets.read_customs_offices.v1",
        "/corporations/{}/divisions" => "esi-corporations.read_divisions.v1",
        "/corporations/{}/facilities" => "esi-corporations.read_facilities.v1",
        "/corporations/{}/freelance-jobs" or "/corporations/{}/freelance-jobs/{}/participants" => "esi-corporations.read_freelance_jobs.v1",
        "/corporations/{}/fw/stats" => "esi-corporations.read_fw_stats.v1",
        "/corporations/{}/industry/jobs" => "esi-industry.read_corporation_jobs.v1",
        "/corporations/{}/killmails/recent" => "esi-killmails.read_corporation_killmails.v1",
        "/corporations/{}/medals" or "/corporations/{}/medals/issued" => "esi-corporations.read_medals.v1",
        "/corporations/{}/members" or "/corporations/{}/roles" or "/corporations/{}/roles/history" => "esi-corporations.read_corporation_membership.v1",
        "/corporations/{}/members/limit" or "/corporations/{}/membertracking" => "esi-corporations.track_members.v1",
        "/corporations/{}/members/titles" or "/corporations/{}/titles" => "esi-corporations.read_titles.v1",
        "/corporations/{}/orders" or "/corporations/{}/orders/history" => "esi-markets.read_corporation_orders.v1",
        "/corporations/{}/projects" or
        "/corporations/{}/projects/{}" or
        "/corporations/{}/projects/{}/contribution/{}" or
        "/corporations/{}/projects/{}/contributors" => "esi-corporations.read_projects.v1",
        "/corporations/{}/shareholders" or
        "/corporations/{}/wallets" or
        "/corporations/{}/wallets/{}/journal" or
        "/corporations/{}/wallets/{}/transactions" => "esi-wallet.read_corporation_wallets.v1",
        "/corporations/{}/standings" => "esi-corporations.read_standings.v1",
        "/corporations/{}/starbases" or "/corporations/{}/starbases/{}" => "esi-corporations.read_starbases.v1",
        "/corporations/{}/structures" => "esi-corporations.read_structures.v1",
        "/corporations/{}/structures/skyhooks" or
        "/corporations/{}/structures/skyhooks/{}" or
        "/corporations/{}/structures/sovereignty-hubs" or
        "/corporations/{}/structures/sovereignty-hubs/{}" => "esi-structures.read_corporation.v1",
        "/universe/structures/{}" => Structure,
        _ => null
    };
}
