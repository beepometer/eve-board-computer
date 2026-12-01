namespace EveBoardComputer.Services.Abyss;

/// <summary>Recent detailed diagnostics for predictions issued in this MCP session.</summary>
public sealed class AbyssPredictions
{
    private readonly object _gate = new();
    private readonly Dictionary<string, AbyssWarning[]> _recent = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];
    private const int Capacity = 4;

    internal void Remember(string predictionId, AbyssWarning[] warnings)
    {
        lock (_gate)
        {
            _order.Remove(predictionId);
            if (_order.Count >= Capacity)
            {
                _recent.Remove(_order[0]);
                _order.RemoveAt(0);
            }
            _order.Add(predictionId);
            _recent[predictionId] = warnings;
        }
    }

    internal AbyssWarning[]? Find(string predictionId)
    {
        lock (_gate)
            return _recent.GetValueOrDefault(predictionId);
    }
}
