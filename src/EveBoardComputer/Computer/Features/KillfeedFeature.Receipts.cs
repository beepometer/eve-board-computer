namespace EveBoardComputer.Computer;

public sealed partial class KillfeedFeature
{
    internal enum ArrivalSource { Unknown, R2z2, EveKillSse, EveKillPoll, KillmailStream }

    private sealed record Receipt(DateTime At, ArrivalSource Source)
    {
        internal bool Compared { get; set; }
    }

    internal sealed record ArrivalStats(int First, double? MedianLeadSeconds);

    private const int LeadSamples = 1024;
    private readonly Dictionary<long, Receipt> _killReceipts = [];
    private readonly Queue<long> _receiptOrder = new();
    private readonly int[] _firstArrivals = new int[5];
    private readonly Queue<double>[] _leadTimes = [new(), new(), new(), new(), new()];

    private bool FirstReceipt(long id, DateTime now, ArrivalSource source = ArrivalSource.Unknown)
    {
        while (_receiptOrder.TryPeek(out var old) && now - _killReceipts[old].At > ThreatField.Memory)
        {
            _receiptOrder.Dequeue();
            _killReceipts.Remove(old);
        }
        var receipt = new Receipt(now, source);
        if (_killReceipts.TryAdd(id, receipt))
        {
            _receiptOrder.Enqueue(id);
            if (source != ArrivalSource.Unknown) _firstArrivals[(int)source]++;
            return true;
        }

        var first = _killReceipts[id];
        if (!first.Compared && first.Source != ArrivalSource.Unknown && source != ArrivalSource.Unknown && first.Source != source)
        {
            first.Compared = true;
            // Compare with the first other live transport, once per killmail.
            var leads = _leadTimes[(int)first.Source];
            if (leads.Count == LeadSamples) leads.Dequeue();
            leads.Enqueue((now - first.At).TotalSeconds);
        }
        return false;
    }

    private ArrivalStats Arrivals(ArrivalSource source)
    {
        var leads = _leadTimes[(int)source].Order().ToArray();
        var middle = leads.Length / 2;
        double? median = leads.Length switch
        {
            0 => null,
            _ when leads.Length % 2 == 0 => (leads[middle - 1] + leads[middle]) / 2,
            _ => leads[middle]
        };
        return new(_firstArrivals[(int)source], median is { } value ? Math.Round(value, 1) : null);
    }
}
