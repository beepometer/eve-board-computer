using EveBoardComputer.Computer;
using EveBoardComputer.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal static void MapFightDetails(this WebApplication app, BoardComputer computer)
    {
        app.MapGet("/api/inbox/fights/{id}", IResult (string id) =>
            computer.Feature<TrustFeature>()?.Review(id) is { } review
                ? Results.Json(ReviewForPage(review), Json) : Results.NotFound());
    }

    internal static object ReviewForPage(FightReview review)
    {
        var ask = AssistantQuestions.Fight(review);
        return new { Review = review, Prompt = ask.Instruction, AskLabel = ask.Label, Share = ShareReport.Fight(review) };
    }
}
