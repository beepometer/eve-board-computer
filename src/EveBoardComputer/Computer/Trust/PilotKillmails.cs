using EveBoardComputer.Auth;
using EveBoardComputer.Models;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

/// <summary>
/// The pilot's own recent kills and losses (ESI killmails), for the prediction ledger and the loss
/// autopsy. Replaced in replay tests. Needs the killmail scope; without it every call throws and the
/// ledger says so (fight claims stay unresolved rather than counting a missed loss as survival).
/// </summary>
public interface IPilotKillmails
{
    /// <summary>The newest killmails (up to <paramref name="max"/>) except those in <paramref name="known"/>.</summary>
    Task<IReadOnlyList<Killmail>> RecentAsync(StoredCharacter who, IReadOnlySet<long> known, int max, CancellationToken ct);
}

/// <summary>ESI: /characters/{id}/killmails/recent, then each new killmail by its hash (both cached by ESI).</summary>
public sealed class EsiPilotKillmails(CharacterDataService me, GameplayService gameplay) : IPilotKillmails
{
    public async Task<IReadOnlyList<Killmail>> RecentAsync(StoredCharacter who, IReadOnlySet<long> known, int max, CancellationToken ct)
    {
        var refs = await me.GetAsync<List<KillmailRef>>(who, "killmails/recent", ct) ?? [];
        var mails = new List<Killmail>();
        foreach (var r in refs.Where(r => !known.Contains(r.KillmailId)).Take(max))
            if (await gameplay.GetKillmailAsync(r.KillmailId, r.KillmailHash, ct) is { } k)
                mails.Add(k);
        return mails;
    }
}
