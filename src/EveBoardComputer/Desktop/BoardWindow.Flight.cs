using EveBoardComputer.Computer;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed partial class BoardWindow
{
    private ScansPage? _scans;
    private TimersPage? _timers;

    internal void AnalyzeClipboard()
    {
        if (_scans is null) Navigate("Scans");
        _scans?.AnalyzeClipboard();
    }

    internal void OpenEvent(Alert alert)
    {
        if (_timers is null) Navigate("Timers");
        _timers?.OpenEvent(alert);
    }

    internal void OpenSampleState(string name)
    {
        switch (name)
        {
            case "fights-partial":
                Navigate("Fights", null, "fight-partial");
                break;
            case "timers-contract":
            case "timers-contract-partial":
                _timers!.OpenContract(BoardSample.Contract(_data.Now, name.EndsWith("-partial")));
                break;
            case "timers-contract-expired":
                _timers!.OpenContract(BoardSample.Contract(_data.Now) with { Expires = _data.Now.AddMinutes(-3) });
                break;
            case "trading-ship-orders":
                Navigate("Order exceptions");
                break;
            case "timers-order":
            case "timers-order-alt":
                OpenEvent(new Alert(_data.Now, 1, "market", "", RuleId: "market.undercut",
                    Payload: System.Text.Json.JsonSerializer.SerializeToElement(name.EndsWith("-alt")
                        ? new { pilot_id = 2, order_id = 6 } : new { pilot_id = 1, order_id = 1 })));
                break;
            case "timers-event":
                OpenEvent(_data.Computer.Recent(1)[0]);
                break;
            case "fights-killmail":
                OpenEvent(BoardSample.LossEvent(_data.Now));
                break;
        }
    }

    private void FlightFeedback(string? message)
    {
        Feedback(message);
        if (_destination == "Timers") RefreshRail();
        _notice.Foreground = message is "Copied" or "Question copied to clipboard" or "Request sent" ? Good : Warn;
    }

}
