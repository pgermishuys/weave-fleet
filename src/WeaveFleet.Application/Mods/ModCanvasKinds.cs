using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Mods.Host;
using WeaveFleet.Application.Users;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Application.Mods;

/// <summary>
/// Puts the canvas kinds the user's loaded mods declare (<c>mod.json</c>, <c>canvases</c>) into <see cref="CanvasKindRegistry"/>, and
/// takes them out when a mod is turned off, dropped or replaced. A kind's id is <c>mod:{mod}:{id}</c>. A declaration that
/// <see cref="CanvasPackage.Parse"/> refuses is left out and logged (the mod check refuses it first, <see cref="ModCanvasCheck"/>).
/// </summary>
public sealed partial class ModCanvasKinds(CanvasKindRegistry registry, IServiceProvider services, ILogger<ModCanvasKinds> logger)
{
    /// <summary>Called by the user's host whenever what it has loaded changes.</summary>
    public void RoutesChanged(string userId, IReadOnlyList<ModRoute> routes)
    {
        var kinds = new List<DeclaredCanvasKind>();
        var runner = new Runner(userId, services);
        foreach (var route in routes.Where(r => r.Canvases is { Count: > 0 } && r.Root is not null))
        {
            foreach (var declaration in route.Canvases!)
            {
                try
                {
                    var package = CanvasPackage.Parse(declaration.GetRawText());
                    kinds.Add(new DeclaredCanvasKind(
                        package with { Id = ModCanvasOwner.KindId(route.Name, package.Id), Owner = new ModCanvasOwner(route.Name, route.DraftSessionId, route.Root!) },
                        runner));
                }
                catch (Exception e) when (e is InvalidDataException or JsonException or InvalidOperationException)
                {
                    LogRefused(route.Name, e.Message);
                }
            }
        }

        registry.SetModKinds(userId, kinds);
    }

    /// <summary>The mod's <c>canvas.act</c> hook does the action; what it returns changes the canvas through the same versioned write as anyone's.</summary>
    private sealed class Runner(string userId, IServiceProvider services) : IModCanvasRunner
    {
        public async Task<CanvasResult<CanvasActionOutcome>> ActAsync(
            DeclaredCanvasKind kind, Canvas canvas, string sessionId, CanvasAction action, JsonNode? input, CanvasActor actor)
        {
            var owner = kind.Package.Owner!;
            var e = new JsonObject
            {
                ["canvasId"] = canvas.Id,
                ["kind"] = kind.Package.LocalId,
                ["action"] = action.Name,
                ["input"] = input?.DeepClone(),
                ["state"] = JsonNode.Parse(canvas.StateJson),
                ["version"] = canvas.Version,
                ["actor"] = actor == CanvasActor.Agent ? "agent" : "user",
            };

            ModDispatchResult answer;
            try
            {
                using var element = JsonDocument.Parse(e.ToJsonString());
                answer = await services.GetRequiredService<IModHost>()
                    .DispatchAsync(userId, new ModDispatchRequest("canvas.act", sessionId, element.RootElement.Clone(), Mod: owner.Mod))
                    .ConfigureAwait(false);
            }
            catch (ModHostNotReadyException ex)
            {
                return CanvasResult.Fail<CanvasActionOutcome>(CanvasErrorKind.Refused, $"The {owner.Mod} mod can't run now: {ex.Message}");
            }

            if (!answer.Dispatched || answer.Result is not { ValueKind: JsonValueKind.Object } result)
                return CanvasResult.Fail<CanvasActionOutcome>(CanvasErrorKind.Refused, $"The {owner.Mod} mod didn't answer {action.Name}. Nothing changed.");
            if (result.TryGetProperty("unhandled", out var unhandled) && unhandled.ValueKind == JsonValueKind.True)
                return CanvasResult.Fail<CanvasActionOutcome>(CanvasErrorKind.Refused, $"The {owner.Mod} mod has no canvas.act hook that does {action.Name}. Nothing changed.");
            if (result.TryGetProperty("refused", out var refused) && refused.ValueKind == JsonValueKind.String)
                return CanvasResult.Fail<CanvasActionOutcome>(CanvasErrorKind.Refused, $"{owner.Mod}: {refused.GetString()}");

            var summary = result.TryGetProperty("summary", out var text) && text.ValueKind == JsonValueKind.String && text.GetString() is { Length: > 0 } line
                ? line
                : $"{action.Title} done.";
            if (!result.TryGetProperty("patch", out var patch) || patch.ValueKind != JsonValueKind.Array)
                return CanvasResult.Ok(new CanvasActionOutcome(summary));

            using var asUser = services.GetRequiredService<IBackgroundUserScope>().Begin(userId);
            var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                // Written against the version the hook was given: if the canvas moved while the mod worked, nothing is overwritten.
                var written = await scope.ServiceProvider.GetRequiredService<ICanvasService>()
                    .WriteAsync(sessionId, canvas.Id, JsonNode.Parse(patch.GetRawText()), canvas.Version, actor).ConfigureAwait(false);
                return written.IsSuccess
                    ? CanvasResult.Ok(new CanvasActionOutcome($"{summary} ({written.Value.Summary}; now version {written.Value.Canvas.Version})"))
                    : CanvasResult.Fail<CanvasActionOutcome>(written.Error);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The {Mod} mod declares a canvas kind Fleet can't read, so it isn't offered: {Reason}")]
    private partial void LogRefused(string mod, string reason);
}

/// <summary>Adds what only Fleet's own reader can say about <c>mod.json</c>'s <c>canvases</c> to the static check's report.</summary>
public static class ModCanvasCheck
{
    /// <summary>The report with an error per declaration <see cref="CanvasPackage.Parse"/> refuses (and <c>ok</c> false), or as it was.</summary>
    public static JsonElement Refine(JsonElement report)
    {
        if (report.ValueKind != JsonValueKind.Object || !report.TryGetProperty("canvases", out var canvases) || canvases.ValueKind != JsonValueKind.Array)
            return report;

        var problems = new List<string>();
        foreach (var (declaration, i) in canvases.EnumerateArray().Select((d, i) => (d, i)))
        {
            try
            {
                CanvasPackage.Parse(declaration.GetRawText());
            }
            catch (Exception e) when (e is InvalidDataException or JsonException or InvalidOperationException or FormatException)
            {
                problems.Add($"canvases[{i}]: {e.Message.Replace("canvas.json", "the declaration", StringComparison.Ordinal)}");
            }
        }

        if (problems.Count == 0 || JsonNode.Parse(report.GetRawText()) is not JsonObject node)
            return report;

        var errors = node["errors"] as JsonArray ?? [];
        node["errors"] = null;
        foreach (var problem in problems)
            errors.Add((JsonNode)new JsonObject { ["code"] = "canvas", ["message"] = problem });
        node["errors"] = errors;
        node["ok"] = false;
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
