using System.Text.Json;

namespace EveBoardComputer.Services.Abyss;

/// <summary>Recent assessments and detailed diagnostics issued in this MCP session.</summary>
public sealed class AbyssPredictions
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Id, string Request), Prediction> _recent = [];
    private readonly List<(string Id, string Request)> _order = [];
    private const int Capacity = 4;

    private sealed record Prediction(AbyssWarning[] Warnings, JsonElement Assessment);

    internal void Remember(string predictionId, string requestKey, AbyssWarning[] warnings, JsonElement assessment)
    {
        lock (_gate)
        {
            var key = (predictionId, requestKey);
            _order.Remove(key);
            if (_order.Count >= Capacity)
            {
                _recent.Remove(_order[0]);
                _order.RemoveAt(0);
            }
            _order.Add(key);
            _recent[key] = new(warnings, assessment);
        }
    }

    internal JsonElement? FindAssessment(string predictionId, string requestKey)
    {
        lock (_gate)
            return _recent.GetValueOrDefault((predictionId, requestKey))?.Assessment;
    }

    internal AbyssWarning[]? Find(string predictionId)
    {
        lock (_gate)
            return _recent.GetValueOrDefault(_order.FindLast(key => key.Id == predictionId))?.Warnings;
    }
}
