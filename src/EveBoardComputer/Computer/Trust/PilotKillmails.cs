using EveBoardComputer.Auth;
using EveBoardComputer.Esi;
using EveBoardComputer.Models;
using EveBoardComputer.Services;

namespace EveBoardComputer.Computer;

public sealed record PilotKillmailBatch(IReadOnlyList<Killmail> Mails, bool DetailsComplete, bool HasMore);

/// <summary>
/// The pilot's own recent kills and losses (ESI killmails), for the prediction ledger and the loss
/// autopsy. Replaced in replay tests. Needs the killmail scope; without it every call throws and the
/// ledger says so (fight claims stay unresolved rather than counting a missed loss as survival).
/// </summary>
public interface IPilotKillmails
{
    /// <summary>The newest killmails (up to <paramref name="max"/>) except those in <paramref name="known"/>.</summary>
    Task<PilotKillmailBatch> RecentAsync(StoredCharacter who, IReadOnlySet<long> known, int max, CancellationToken ct);
}

/// <summary>ESI: /characters/{id}/killmails/recent, then each new killmail by its hash (both cached by ESI).</summary>
public sealed class EsiPilotKillmails(CharacterDataService me, GameplayService gameplay) : IPilotKillmails
{
    public async Task<PilotKillmailBatch> RecentAsync(StoredCharacter who, IReadOnlySet<long> known, int max, CancellationToken ct)
    {
        var refs = await me.GetAsync<List<KillmailRef>>(who, "killmails/recent", ct)
            ?? throw new IOException("The recent killmail list was unavailable.");
        var unseen = refs.Where(r => !known.Contains(r.KillmailId)).Take(max + 1).ToList();
        var mails = new List<Killmail>();
        foreach (var r in unseen.Take(max))
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                if (await gameplay.GetKillmailAsync(r.KillmailId, r.KillmailHash, ct) is { } k)
                    mails.Add(k);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && mails.Count > 0)
            {
                break;
            }
            catch (Exception ex) when (ex is EsiApiException or HttpRequestException or System.Text.Json.JsonException or ArgumentException)
            {
                // Leave this detail unread so the next poll can retry it.
            }
        }
        return new PilotKillmailBatch(mails, mails.Count == Math.Min(max, unseen.Count), unseen.Count > max);
    }
}
