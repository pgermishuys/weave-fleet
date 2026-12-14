using System.Text;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// The short text the agent reads back from canvas tools.
/// </summary>
public static class CanvasText
{
    /// <summary>The whole canvas as compact text, for <c>fleet_canvas_read</c>.</summary>
    public static string RenderFull(Canvas canvas)
    {
        var text = new StringBuilder();
        text.Append(canvas.Kind).Append(' ').Append(canvas.Id).Append(' ').Append(Quote(canvas.Title))
            .Append(" v").Append(canvas.Version);

        if (CanvasKindRegistry.Default.Find(canvas.Kind) is { } kind)
            text.Append(kind.RenderBody(canvas));
        return text.ToString();
    }

    /// <summary>The lines <c>fleet_canvas_read</c> adds for what the agent can do with <c>fleet_canvas_act</c>; empty when nothing.</summary>
    public static string RenderActions(IReadOnlyList<CanvasAction> actions)
        => actions.Count == 0
            ? ""
            : "\nactions " + string.Join(", ", actions.Select(action => action.Name + (action.Asks ? " (asks the user first)" : "")));

    /// <summary>One line for <c>fleet_canvas_list</c>.</summary>
    public static string RenderListLine(Canvas canvas)
        => $"{canvas.Id} {canvas.Kind} {Quote(canvas.Title)} v{canvas.Version}";

    /// <summary>A short summary of applied ops for tool cards, e.g. "http://localhost:5173/".</summary>
    public static string Summarize(IReadOnlyList<CanvasOp> ops)
    {
        SetPageOp? page = null;
        ShowPageOp? shownPage = null;
        var patches = 0;
        foreach (var op in ops)
        {
            switch (op)
            {
                case SetPageOp set: page = set; break;
                case ShowPageOp show: shownPage = show; break;
                case PatchOp patch: patches += patch.Patch.Count; break;
            }
        }

        var parts = new List<string>();
        if (page is not null)
            parts.Add(page.Url);
        if (shownPage is not null)
            parts.Add(PageSize(shownPage.Page.Files, shownPage.Page.Bytes));

        if (patches > 0)
            parts.Add(Plural(patches, "change"));

        return parts.Count == 0 ? "no changes" : string.Join(", ", parts);
    }

    /// <summary>
    /// What changed since the agent last read a declared canvas, newest last, at most <see cref="MaxSinceLines"/> lines:
    /// <c>version 3, by the user: replace /steps/1/done: true</c>. Empty when nothing changed.
    /// </summary>
    public static string RenderSince(IReadOnlyList<CanvasRevision> revisions)
    {
        if (revisions.Count == 0)
            return "";

        var shown = revisions.Count > MaxSinceLines ? revisions.Skip(revisions.Count - MaxSinceLines).ToList() : [.. revisions];
        var text = new StringBuilder("\nSince you last read:");
        if (shown.Count < revisions.Count)
            text.Append("\n(").Append(revisions.Count - shown.Count).Append(" earlier changes left out)");
        foreach (var revision in shown)
        {
            text.Append("\nversion ").Append(revision.Version)
                .Append(", by ").Append(revision.Actor == CanvasRevision.UserActor ? "the user" : "you")
                .Append(": ").Append(RenderOps(revision.OpsJson));
        }

        return text.ToString();
    }

    /// <summary>The most revisions "Since you last read" lists.</summary>
    public const int MaxSinceLines = 20;

    private static string RenderOps(string opsJson)
    {
        try
        {
            var lines = new List<string>();
            if (System.Text.Json.Nodes.JsonNode.Parse(opsJson) is System.Text.Json.Nodes.JsonArray ops)
            {
                foreach (var op in ops.OfType<System.Text.Json.Nodes.JsonObject>())
                {
                    if (op["patch"] is not System.Text.Json.Nodes.JsonArray patch)
                        continue;
                    foreach (var step in patch.OfType<System.Text.Json.Nodes.JsonObject>())
                    {
                        var line = $"{step["op"]?.GetValue<string>()} {step["path"]?.GetValue<string>()}";
                        if (step["value"] is { } value)
                            line += ": " + Clip(value.ToJsonString());
                        else if (step["from"] is { } from)
                            line += " from " + from.GetValue<string>();
                        lines.Add(line);
                    }
                }
            }

            return lines.Count == 0 ? "changed" : string.Join("; ", lines);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return "changed";
        }
    }

    private static string Clip(string value) => value.Length <= 80 ? value : value[..79] + "…";

    /// <summary>A declared kind as <c>fleet_canvas_kinds</c> tells the agent about it.</summary>
    public static string RenderKind(CanvasPackage package)
        => $"{package.Id} v{package.Version} {Quote(package.Title)}\n{package.Description}\n"
           + $"key {package.Key} (opening the same key again returns the open canvas)\n"
           + $"input {package.Input.ToJsonString()}\n"
           + $"state {package.StateSchema.ToJsonString()}"
           + (package.Actions is { Count: > 0 } actions
               ? "\nactions (fleet_canvas_act): " + string.Join("; ", actions.Select(a => $"{a.Name}{(a.Asks ? " (asks the user first)" : "")}: {a.Description}"))
               : "");

    /// <summary><c>4 files, 38 KB</c></summary>
    public static string PageSize(int files, long bytes)
    {
        var size = bytes < 1024 ? $"{bytes} bytes"
            : bytes < 1024 * 1024 ? $"{(bytes + 1023) / 1024} KB"
            : $"{bytes / (1024.0 * 1024):0.#} MB";
        return $"{Plural(files, "file")}, {size}";
    }

    /// <summary><c>"Session event flow" (cv_01J…)</c></summary>
    public static string CanvasName(Canvas canvas) => $"{Quote(canvas.Title)} ({canvas.Id})";

    private static string Plural(int count, string noun)
        => count == 1 ? $"{count} {noun}" : $"{count} {noun}s";

    internal static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
