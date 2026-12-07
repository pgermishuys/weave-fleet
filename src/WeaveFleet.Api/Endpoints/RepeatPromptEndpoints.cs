using System.Globalization;
using WeaveFleet.Application.Prompts;

namespace WeaveFleet.Api.Endpoints;

#pragma warning disable IL2026 // RDG intercepts MapX calls in Web SDK projects making them trim-safe

/// <summary>
/// The repeat-prompt hint: after a send, the composer asks whether the user has sent a prompt like it before, so it
/// can offer to keep it as a starter. Fleet's own messages are compared in plain code; nothing reaches an agent.
/// </summary>
public static class RepeatPromptEndpoints
{
    public static IEndpointRouteBuilder MapRepeatPromptEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/prompts/repeats").WithTags("Prompts");

        group.MapPost("/check", async (RepeatPromptCheckRequest req, RepeatPromptDetector detector, HttpContext http) =>
        {
            if (http.RefuseAgent("the prompt hint") is { } refused)
                return refused;
            if (string.IsNullOrWhiteSpace(req.SessionId))
                return Results.BadRequest(new ErrorResponse("sessionId is required."));

            var match = await detector.CheckAsync(req.SessionId, req.Text ?? string.Empty, http.RequestAborted);
            return Results.Ok(new RepeatPromptCheckResponse(match is null ? null : new RepeatPromptMatchDto(
                match.Sessions,
                match.Since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                match.Text,
                match.Variables)));
        })
        .Produces<RepeatPromptCheckResponse>(StatusCodes.Status200OK)
        .WithName("CheckRepeatPrompt");

        // "Not this one": prompts like it aren't suggested again. Only its shingle hashes are kept.
        group.MapPost("/mute", async (RepeatPromptMuteRequest req, RepeatPromptDetector detector, HttpContext http) =>
        {
            if (http.RefuseAgent("the prompt hint") is { } refused)
                return refused;

            await detector.MuteAsync(req.Text ?? string.Empty, http.RequestAborted);
            return Results.NoContent();
        })
        .WithName("MuteRepeatPrompt");

        return app;
    }
}

internal sealed record RepeatPromptCheckRequest(string SessionId, string? Text);

internal sealed record RepeatPromptMuteRequest(string? Text);

/// <summary>A prompt like ones sent in <paramref name="Sessions"/> other sessions since <paramref name="Since"/> (yyyy-MM-dd).</summary>
internal sealed record RepeatPromptMatchDto(int Sessions, string Since, string Text, IReadOnlyList<string> Variables);

internal sealed record RepeatPromptCheckResponse(RepeatPromptMatchDto? Match);

#pragma warning restore IL2026
