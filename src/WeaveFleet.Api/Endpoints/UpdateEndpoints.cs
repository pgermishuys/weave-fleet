using WeaveFleet.Api.Auth;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Diagnostics;
using WeaveFleet.Application.Updates;
using WeaveFleet.Infrastructure.Updates;

namespace WeaveFleet.Api.Endpoints;

#pragma warning disable IL2026 // RDG intercepts MapX calls in Web SDK projects making them trim-safe

public static class UpdateEndpoints
{
    public static IEndpointRouteBuilder MapUpdateEndpoints(this IEndpointRouteBuilder app, FleetOptions fleetOptions)
    {
        var group = app.MapGroup("/api/update").WithTags("Update");
        group.AddEndpointFilter<AgentRequests.WritesAreTheUsers>();

        // GET /api/update/status — current update state
        group.MapGet("/status", (UpdateStateHolder stateHolder, UpdateRestartService restart, UpdateRuleStore rules) =>
        {
            var state = stateHolder.State;
            var capability = restart.Capability();
            return Results.Ok(new UpdateStatusResponse(
                FleetInstrumentation.ServiceVersion.Split('+')[0],
                state.Status.ToString().ToLowerInvariant(),
                state.LatestVersion,
                state.CheckedAt?.ToString("O"),
                state.Error,
                state.DownloadBytesReceived,
                state.DownloadBytesTotal,
                capability.CanRestart,
                capability.Reason,
                restart.RolledBack(),
                UpdateChannels.Effective(rules.Channel, fleetOptions.Update.Channel)));
        })
        .WithName("GetUpdateStatus");

        // GET /api/update/releases — the recent releases' notes, for What's new
        group.MapGet("/releases", async (ReleaseNotesStore releaseNotes, CancellationToken ct) =>
        {
            var notes = await releaseNotes.GetAsync(ct);
            // On Dev the newest build of main comes first, with the PR list it carries.
            var releases = releaseNotes.OnDevChannel && notes.Dev is { } dev ? [dev, .. notes.Releases] : notes.Releases;
            return Results.Ok(new ReleaseNotesResponse(
                releases.Select(r => new ReleaseNoteResponse(r.Version, r.PublishedAt, r.Body, r.Url)).ToList(),
                notes.FetchedAt?.ToString("O"),
                notes.Error));
        })
        .WithName("GetReleaseNotes");

        // POST /api/update/check — trigger an update check manually
        group.MapPost("/check", async (
            UpdateCheckService checkService,
            CancellationToken ct) =>
        {
            await checkService.CheckForUpdateAsync(ct);
            return Results.Accepted();
        })
        .WithName("TriggerUpdateCheck");

        // POST /api/update/download — trigger download when state is Available
        group.MapPost("/download", (
            UpdateStateHolder stateHolder,
            UpdateDownloadService downloadService,
            CancellationToken ct) =>
        {
            var state = stateHolder.State;
            if (state.Status != UpdateStatus.Available)
                return Results.BadRequest(new ApiErrorResponse("No update is available to download."));

            // Fire-and-forget: download runs in background, client polls /status for progress.
            _ = downloadService.DownloadUpdateAsync(state, ct);
            return Results.Accepted();
        })
        .WithName("TriggerUpdateDownload");

        // Restarting Fleet and starting a rollout are the owner's alone: an agent (the group filter above) or a paired
        // phone must never be able to take Fleet down. Only local mode has an owner token; a hosted Fleet updates itself.
        if (fleetOptions.Auth.Enabled || !fleetOptions.Auth.TokenAuthEnabled)
            return app;

        // POST /api/update/apply — restart into the staged update, now. 409 when nothing is staged, a turn is running,
        // or this Fleet has no way back up; the launcher applies the update and starts the new version.
        group.MapPost("/apply", async (UpdateRestartService restart, string? trigger) =>
        {
            // The rollout says it is the one asking; anything else is a click.
            var result = await restart.BeginAsync(trigger == "rollout" ? "rollout" : "manual");
            return result.Outcome == RestartOutcome.Accepted
                ? Results.Json(new RestartingResponse(result.To), ApiJsonContext.Default.RestartingResponse, statusCode: StatusCodes.Status202Accepted)
                : Results.Conflict(new ApiErrorResponse(result.Message ?? "Fleet can't restart now."));
        })
        .RequireAuthorization(FleetClaims.MachineOwnerPolicy)
        .WithName("ApplyUpdate");

        // PUT /api/update/rule — when this Fleet restarts itself into an update; null goes back to asking.
        group.MapPut("/rule", (SetUpdateRuleRequest request, UpdateRuleStore rules) =>
        {
            if (request.Rule is not null && !UpdateRules.IsKnown(request.Rule))
                return Results.BadRequest(new ApiErrorResponse("The rule is ask, idle or overnight."));

            rules.SetRule(request.Rule);
            return Results.NoContent();
        })
        .RequireAuthorization(FleetClaims.MachineOwnerPolicy)
        .WithName("SetUpdateRule");

        // PUT /api/update/channel — which releases this Fleet follows: stable (tagged) or dev (every change merged to main).
        group.MapPut("/channel", (SetUpdateChannelRequest request, UpdateRuleStore rules) =>
        {
            if (!UpdateChannels.IsKnown(request.Channel))
                return Results.BadRequest(new ApiErrorResponse("The channel is stable or dev."));

            rules.SetChannel(request.Channel);
            return Results.NoContent();
        })
        .RequireAuthorization(FleetClaims.MachineOwnerPolicy)
        .WithName("SetUpdateChannel");

        // POST /api/update/rollout — restart the other machines into their staged update, one at a time.
        group.MapPost("/rollout", async (RolloutRequest? request, UpdateRolloutService rollout) =>
        {
            var run = await rollout.StartAsync(request?.MachineIds);
            return run is null
                ? Results.Conflict(new ApiErrorResponse("A rollout is already running."))
                : Results.Json(run, ApiJsonContext.Default.RolloutRun, statusCode: StatusCodes.Status202Accepted);
        })
        .RequireAuthorization(FleetClaims.MachineOwnerPolicy)
        .WithName("StartUpdateRollout");

        // GET /api/update/rollout — the running rollout, or the last one; 204 before the first.
        group.MapGet("/rollout", (UpdateRolloutService rollout) =>
            rollout.Current is { } run ? Results.Json(run, ApiJsonContext.Default.RolloutRun) : Results.NoContent())
        .RequireAuthorization(FleetClaims.MachineOwnerPolicy)
        .WithName("GetUpdateRollout");

        // DELETE /api/update/rollout — stop after the machine in hand.
        group.MapDelete("/rollout", (UpdateRolloutService rollout) =>
        {
            rollout.Cancel();
            return Results.Accepted();
        })
        .RequireAuthorization(FleetClaims.MachineOwnerPolicy)
        .WithName("CancelUpdateRollout");

        return app;
    }
}

public sealed record SetUpdateRuleRequest(string? Rule);

public sealed record SetUpdateChannelRequest(string? Channel);

#pragma warning restore IL2026
