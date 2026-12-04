using System.Security.Cryptography;
using System.Text;

namespace EveBoardComputer.Computer;

/// <summary>Authenticates executable quotes issued by either the desktop or the MCP process.</summary>
public sealed class HaulQuoteIds(ComputerOptions options)
{
    private readonly Lazy<byte[]> _key = new(() => new AssistantFile(options.Folder, "haul-quote-key.json").Locked(path =>
    {
        var saved = AssistantFile.Read<byte[]>(path);
        if (saved is { Length: 32 }) return saved;
        var key = RandomNumberGenerator.GetBytes(32);
        AssistantFile.Write(path, key);
        return key;
    }), LazyThreadSafetyMode.PublicationOnly);

    internal string Issue(HaulBoardRoute route, DateTimeOffset origin, DateTimeOffset destination)
    {
        var reference = route.QuoteId(origin, destination);
        return reference + ":" + Sign(reference);
    }

    internal bool Verify(HaulBoardRoute route, string id, DateTimeOffset evidenceAt, DateTimeOffset now)
    {
        if (route.QuoteTimes(id) is not { } times || times.EvidenceAt != evidenceAt
            || times.Origin > now || times.Destination > now || times.Signature is not { Length: 32 } signature)
            return false;

        var reference = route.QuoteId(times.Origin, times.Destination);
        if (!id.Equals(reference + ":" + signature, StringComparison.Ordinal)) return false;
        var expected = Sign(reference);
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature), Encoding.ASCII.GetBytes(expected));
    }

    private string Sign(string reference)
        => Convert.ToHexString(HMACSHA256.HashData(_key.Value, Encoding.UTF8.GetBytes(reference)).AsSpan(0, 16));
}
