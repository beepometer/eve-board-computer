using EveBoardComputer.Computer;
using EveBoardComputer.Desktop;
using EveBoardComputer.WebUi;

namespace EveBoardComputer.Tests.Computer;

public sealed partial class RerouteTests
{
    private const string DialogRule = "route.autopilot_waiting";
    private const string DialogTitle = "Autopilot waiting";
    private const string DialogText = "Confirm in EVE.";
    private const string DialogSpeech = "Autopilot waiting. Confirm in EVE.";
    private const string TriglavianQuestion =
        "Danger! This star system has been invaded by Triglavian forces. Enter at your own risk!";

    [Theory]
    [InlineData("Autopilot jumping to 12")]
    [InlineData("Autopilot warping to 12")]
    [InlineData("Autopilot engaged")]
    [InlineData("Autopilot disabled")]
    [InlineData("Jumping from 11 to 12")]
    [InlineData("Docked at Test Station")]
    public async Task AutopilotDialogCuesOnceUntilProgress(string progress)
    {
        using var flight = new Flight();
        var board = flight.Engine.Get<BoardComputer>();
        board.UseDemoData();
        await flight.Set(Station, End);
        flight.Engine.Get<SettingsStore>().Update(config => config.Voice = true);
        await flight.Log("Autopilot warping to 12", "Autopilot approaching target");
        flight.Engine.Time.Advance(TimeSpan.FromSeconds(42));
        flight.RefreshPosition();
        await Question(flight);

        var alert = Assert.Single(flight.Engine.Alerts.All, a => a.RuleId == DialogRule);
        Assert.Equal("route", alert.Kind);
        Assert.Equal(new WebUiEndpoints.Cue(DialogTitle, DialogText), WebUiEndpoints.StatusForPage(board).Cue);
        Assert.Equal((DialogTitle, DialogText), DesktopNotifications.Text(alert, board.UtcNow));
        Assert.Equal(TriglavianQuestion, WebUiEndpoints.Event(alert).Source);
        Assert.Equal(TriglavianQuestion, TimerEventProjection.Build(alert).Text);
        Assert.True(board.CanInterrupt(alert));

        flight.Engine.Time.Advance(TimeSpan.FromMinutes(11));
        flight.RefreshPosition();
        await flight.Log("Speed changed to 187 m/s");
        await Question(flight);
        flight.Route.Step();
        Assert.False(WebUiEndpoints.StatusForPage(board).Route?.AutopilotOff);
        Assert.Equal(DialogTitle, WebUiEndpoints.StatusForPage(board).Cue?.Title);
        Assert.Single(flight.Engine.Alerts.All, a => a.RuleId == DialogRule);
        var speech = Assert.Single(flight.Engine.Speech.All, item => item.Text == DialogSpeech);

        await flight.Log(progress);
        Assert.NotEqual(DialogTitle, WebUiEndpoints.StatusForPage(board).Cue?.Title);
        Assert.False(board.CanInterrupt(alert));
        Assert.True(alert.Delivery?.Resolved.IsCancellationRequested);
        Assert.False(speech.IsCurrent?.Invoke());
    }

    [Fact]
    public async Task AutopilotDialogExpiresWithoutRepeatingAndCanCueOnTheNextApproach()
    {
        using var flight = new Flight();
        var board = flight.Engine.Get<BoardComputer>();
        board.UseDemoData();
        await flight.Set(Station, End);
        await flight.Log("Autopilot engaged");
        await Question(flight);
        Assert.Equal(DialogTitle, WebUiEndpoints.StatusForPage(board).Cue?.Title);

        flight.Engine.Time.Advance(TimeSpan.FromMinutes(15));
        flight.RefreshPosition();
        Assert.NotEqual(DialogTitle, WebUiEndpoints.StatusForPage(board).Cue?.Title);
        await Question(flight);
        Assert.Single(flight.Engine.Alerts.All, a => a.RuleId == DialogRule);

        await flight.Log("Autopilot warping to 12");
        await Question(flight);
        Assert.Equal(2, flight.Engine.Alerts.All.Count(a => a.RuleId == DialogRule));
        Assert.Equal(DialogTitle, WebUiEndpoints.StatusForPage(board).Cue?.Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutopilotDialogRequiresEngagedAutopilotAndWatchedRoute(bool watching)
    {
        using var flight = new Flight();
        if (watching) await flight.Set(Station, End);
        await flight.Log(watching ? "Autopilot disabled" : "Autopilot engaged");
        await Question(flight);
        Assert.DoesNotContain(flight.Engine.Alerts.All, alert => alert.RuleId == DialogRule);
    }

    [Fact]
    public async Task AutopilotDialogCanBeTurnedOffInEvents()
    {
        using var flight = new Flight();
        await flight.Set(Station, End);
        Assert.Contains(EventRule.Kinds, entry => entry.Kind == DialogRule);
        flight.Engine.Get<SettingsStore>().Update(config => config.Events[DialogRule] = new() { Enabled = false });
        await flight.Log("Autopilot engaged");
        await Question(flight);
        Assert.DoesNotContain(flight.Engine.Alerts.All, alert => alert.RuleId == DialogRule);
    }

    [Fact]
    public async Task AutopilotDialogKeepsTheCampCueInFront()
    {
        using var flight = new Flight();
        var board = flight.Engine.Get<BoardComputer>();
        board.UseDemoData();
        board.Settings.Update(config => { config.Voice = true; config.AutoReroute = false; });
        await flight.Cover();
        await flight.Set(Station, End);
        await flight.Log("Autopilot engaged");
        await flight.CampAt(Next, ReverseCommittedGate);
        flight.Route.Step();
        var camp = Assert.IsType<Alert>(board.LiveAlert);
        Assert.Equal("Camp ahead", camp.Delivery?.Title);

        await Question(flight);
        var waiting = Assert.Single(flight.Engine.Alerts.All, alert => alert.RuleId == DialogRule);
        var phone = WebUiEndpoints.StatusForPage(board);
        Assert.Equal("Camp ahead", phone.Cue?.Title);
        Assert.DoesNotContain(phone.OtherCues ?? [], cue => cue.Title == DialogTitle);
        Assert.Same(camp, board.LiveAlert);
        Assert.False(board.CanInterrupt(waiting));
    }

    private static async Task Question(Flight flight)
    {
        var log = Assert.Single(Directory.GetFiles(flight.Engine.GameLogs));
        await File.AppendAllLinesAsync(log, [$"[ {flight.Engine.Time.GetUtcNow():yyyy.MM.dd HH:mm:ss} ] (question) {TriglavianQuestion}"]);
        await flight.Engine.GameLog.StepAsync(true, default);
    }
}
