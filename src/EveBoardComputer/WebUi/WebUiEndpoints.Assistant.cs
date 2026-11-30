using EveBoardComputer.Computer;
using EveBoardComputer.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EveBoardComputer.WebUi;

internal static partial class WebUiEndpoints
{
    internal static void MapAssistantEndpoints(this WebApplication app, BoardComputer computer)
    {
        app.MapGet("/api/assistant/board", IResult (long characterId, string? kind, string? objectRef) =>
        {
            if (characterId <= 0) return Results.BadRequest();
            if (!computer.KnowsPilot(characterId)) return Results.NotFound();
            var board = computer.Feature<AssistantBoard>();
            if (board is null) return Results.StatusCode(503);
            var rows = kind == AssistantBoard.FightDebrief && objectRef is not null
                && computer.Feature<TrustFeature>()?.Review(objectRef) is { } fight && fight.PilotId == characterId
                ? board.FightResults(fight) : board.Results(characterId, kind, objectRef);
            return Results.Json(rows, Json);
        });

        app.MapGet("/api/assistant/receipts", IResult (long characterId, string? kind, string? objectId) =>
        {
            if (characterId <= 0) return Results.BadRequest();
            if (!computer.KnowsPilot(characterId)) return Results.NotFound();
            return Results.Json(computer.Receipts?.For(characterId, kind, objectId) ?? [], Json);
        });

        app.MapGet("/api/assistant/ask/relist/{characterId:long}/{orderId:long}", IResult (long characterId, long orderId) =>
            characterId > 0 && orderId > 0 && computer.KnowsPilot(characterId)
                ? Results.Json(AssistantQuestions.Order(characterId, orderId), Json) : Results.NotFound());

        app.MapGet("/api/assistant/ask/haul", IResult (long characterId, string quoteId) =>
        {
            if (characterId <= 0 || !computer.KnowsPilot(characterId)) return Results.NotFound();
            try
            {
                return Results.Json(AssistantQuestions.Haul(characterId, quoteId, HaulBoardRoute.Parse(quoteId)), Json);
            }
            catch (ArgumentException) { return Results.BadRequest(); }
        });
    }
}
