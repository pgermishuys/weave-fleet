using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Mods;
using WeaveFleet.Application.Mods.Host;
using WeaveFleet.Application.Users;
using WeaveFleet.Domain.Entities;
using Xunit;

namespace WeaveFleet.Application.Tests.Mods;

/// <summary>A mod's <c>canvases</c> in <c>mod.json</c>: registered while the mod is loaded, read like a shipped canvas.json, and run in the mod.</summary>
public sealed class ModCanvasKindsTests : IDisposable
{
    private const string Declaration = """
        { "id": "flaky", "title": "Flaky tests", "icon": "bug", "description": "A list of flaky tests.",
          "input": { "type": "object", "properties": { "name": { "type": "string" } } }, "key": "/name",
          "state": { "schema": { "type": "object", "properties": { "name": { "type": "string" }, "tests": { "type": "array" } } },
                     "initial": { "name": "Flaky", "tests": [] } },
          "actions": [ { "name": "quarantine", "title": "Quarantine", "description": "Skips a test.", "icon": "ban", "asks": true } ],
          "view": { "frame": "./view.html" } }
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("mod-canvas-").FullName;
    private readonly CanvasKindRegistry _registry = new([]);
    private readonly ScriptedHost _host = new();
    private readonly ScriptedCanvases _canvases = new();
    private readonly ModCanvasKinds _kinds;

    public ModCanvasKindsTests()
    {
        File.WriteAllText(Path.Combine(_folder, "view.html"), "<!doctype html><title>x</title>");
        var services = new ServiceCollection()
            .AddSingleton<IModHost>(_host)
            .AddSingleton<ICanvasService>(_canvases)
            .AddSingleton<IBackgroundUserScope, NoScope>()
            .BuildServiceProvider();
        _kinds = new ModCanvasKinds(_registry, services, NullLogger<ModCanvasKinds>.Instance);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static ModRoute Route(string name, string? draft, string root, params string[] canvases)
        => new($"{name}@v1", name, draft, [], null, [.. canvases.Select(c => JsonDocument.Parse(c).RootElement.Clone())], root);

    private DeclaredCanvasKind Registered()
    {
        _kinds.RoutesChanged("u1", [Route("flaky-tests", null, _folder, Declaration)]);
        return (DeclaredCanvasKind)_registry.Find("mod:flaky-tests:flaky")!;
    }

    private static Canvas Canvas(string kind) => new()
    {
        Id = "cv_1", SessionId = "s1", Kind = kind, Title = "Flaky", StateJson = """{"name":"Flaky","tests":[]}""", Version = 3,
    };

    [Fact]
    public void A_loaded_mods_kind_is_registered_under_its_mods_name_and_leaves_with_it()
    {
        var kind = Registered();
        kind.Package.LocalId.ShouldBe("flaky");
        kind.Package.Owner!.Mod.ShouldBe("flaky-tests");
        kind.Package.Frame.ShouldBe("./view.html");
        _registry.DeclaredFor("s1").Select(k => k.Kind).ShouldContain("mod:flaky-tests:flaky");

        _kinds.RoutesChanged("u1", []);
        _registry.Find("mod:flaky-tests:flaky").ShouldBeNull();
    }

    [Fact]
    public void A_canvas_of_a_mod_that_is_not_loaded_is_still_listed_so_it_can_say_the_mod_is_off()
    {
        CanvasKinds.IsKnown("mod:gone:board").ShouldBeTrue();
        CanvasKinds.IsKnown("diagram").ShouldBeFalse();
        ModCanvasOwner.ModOf("mod:gone:board").ShouldBe("gone");
        ModCanvasOwner.ModOf("plan").ShouldBeNull();
    }

    [Fact]
    public void Two_mods_may_use_the_same_id_and_a_draft_is_only_the_sessions_own()
    {
        _kinds.RoutesChanged("u1", [Route("one", null, _folder, Declaration), Route("two", "s9", _folder, Declaration)]);
        _registry.Find("mod:one:flaky").ShouldNotBeNull();
        _registry.Find("mod:two:flaky").ShouldNotBeNull();
        _registry.DeclaredFor("s1").Select(k => k.Kind).ShouldBe(["mod:one:flaky"]);
        _registry.DeclaredFor("s9").Select(k => k.Kind).ShouldBe(["mod:one:flaky", "mod:two:flaky"]);
    }

    [Fact]
    public void A_declaration_Fleet_cant_read_is_left_out_and_the_rest_stay()
    {
        _kinds.RoutesChanged("u1", [Route("flaky-tests", null, _folder, """{ "id": "bad" }""", Declaration)]);
        _registry.DeclaredFor("s1").Select(k => k.Kind).ShouldBe(["mod:flaky-tests:flaky"]);
    }

    [Fact]
    public void The_kind_takes_a_patch_like_any_declared_kind_and_lists_its_actions()
    {
        var kind = Registered();
        kind.Actions.Select(a => (a.Name, a.Asks)).ShouldBe([("quarantine", true)]);
        CanvasText.RenderKind(kind.Package).ShouldContain("quarantine (asks the user first): Skips a test.");
        var written = kind.Apply("""{"name":"Flaky","tests":[]}""", [new PatchOp(JsonNode.Parse("""[{"op":"add","path":"/tests/-","value":"a"}]""")!.AsArray())]);
        written.IsSuccess.ShouldBeTrue();
        written.Value!.StateJson.ShouldContain("\"a\"");
    }

    [Fact]
    public void The_check_refuses_a_declaration_Fleets_reader_refuses_and_leaves_a_good_report_alone()
    {
        using var good = JsonDocument.Parse($$"""{ "ok": true, "errors": [], "canvases": [{{Declaration}}] }""");
        ModCanvasCheck.Refine(good.RootElement).GetProperty("ok").GetBoolean().ShouldBeTrue();

        using var bad = JsonDocument.Parse("""{ "ok": true, "errors": [], "canvases": [ { "id": "x", "title": "X", "icon": "i", "description": "d", "input": {}, "key": "name", "state": { "schema": {}, "initial": {} } } ] }""");
        var refined = ModCanvasCheck.Refine(bad.RootElement);
        refined.GetProperty("ok").GetBoolean().ShouldBeFalse();
        refined.GetProperty("errors")[0].GetProperty("message").GetString()!.ShouldContain("canvases[0]");
    }

    [Fact]
    public void A_frame_comes_from_the_mods_folder_and_nothing_outside_it()
    {
        var kind = Registered();
        CanvasKindRegistry.Default.SetModKinds("u-frames", [kind]);
        try
        {
            CanvasFrames.Read("mod:flaky-tests:flaky", "")!.ShouldNotBeEmpty();
            CanvasFrames.Read("mod:flaky-tests:flaky", "../x.html").ShouldBeNull();
            CanvasFrames.Read("mod:flaky-tests:flaky", "mod.json").ShouldBeNull();
            CanvasFrames.Read("mod:flaky-tests:flaky", "missing.html").ShouldBeNull();
        }
        finally
        {
            CanvasKindRegistry.Default.SetModKinds("u-frames", []);
        }

        CanvasFrames.Read("mod:flaky-tests:flaky", "").ShouldBeNull();
    }

    [Fact]
    public async Task An_action_runs_in_the_mod_and_its_patch_is_written_against_the_version_it_was_given()
    {
        var kind = Registered();
        _host.Answer = JsonDocument.Parse("""{ "summary": "Quarantined a", "patch": [{ "op": "add", "path": "/tests/-", "value": "a" }] }""").RootElement.Clone();

        var done = await kind.ActAsync(Canvas(kind.Kind), "s1", kind.Actions[0], JsonNode.Parse("""{"test":"a"}"""), CanvasActor.Agent, new CanvasActionContext(null!));

        done.IsSuccess.ShouldBeTrue();
        done.Value.Summary.ShouldContain("Quarantined a");
        _host.Seen!.Event.ShouldBe("canvas.act");
        _host.Seen!.Mod.ShouldBe("flaky-tests");
        _host.Seen.E.GetProperty("kind").GetString().ShouldBe("flaky");
        _host.Seen.E.GetProperty("action").GetString().ShouldBe("quarantine");
        _host.Seen.E.GetProperty("version").GetInt32().ShouldBe(3);
        _canvases.Written.ShouldBe([("cv_1", 3, CanvasActor.Agent)]);
    }

    [Theory]
    [InlineData("""{ "unhandled": true }""", "has no canvas.act hook")]
    [InlineData("""{ "refused": "Only on weekdays." }""", "flaky-tests: Only on weekdays.")]
    public async Task A_mod_that_doesnt_do_the_action_or_refuses_it_changes_nothing(string answer, string message)
    {
        var kind = Registered();
        _host.Answer = JsonDocument.Parse(answer).RootElement.Clone();
        var done = await kind.ActAsync(Canvas(kind.Kind), "s1", kind.Actions[0], null, CanvasActor.User, new CanvasActionContext(null!));
        done.IsSuccess.ShouldBeFalse();
        done.Error!.Message.ShouldContain(message);
        _canvases.Written.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_host_that_doesnt_answer_is_a_refusal_not_a_crash()
    {
        var kind = Registered();
        _host.Answer = null;
        var done = await kind.ActAsync(Canvas(kind.Kind), "s1", kind.Actions[0], null, CanvasActor.Agent, new CanvasActionContext(null!));
        done.Error!.Kind.ShouldBe(CanvasErrorKind.Refused);
    }

    private sealed class NoScope : IBackgroundUserScope
    {
        public IDisposable Begin(string userId) => new Nothing();

        private sealed class Nothing : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class ScriptedHost : IModHost
    {
        public JsonElement? Answer { get; set; }
        public ModDispatchRequest? Seen { get; private set; }

        public Task<ModDispatchResult> DispatchAsync(string userId, ModDispatchRequest request, CancellationToken ct = default)
        {
            Seen = request;
            return Task.FromResult(Answer is { } answer ? new ModDispatchResult(true, answer, []) : ModDispatchResult.NotDispatched);
        }

        public ModHostStatus GetStatus(string userId) => throw new NotSupportedException();
        public Task EnsureAsync(string userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JsonElement> CheckAsync(string userId, string folder, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReloadDraftAsync(string userId, string sessionId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ForgetSessionAsync(string userId, string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public IReadOnlyList<ModSiteHooks> SitesFor(string userId, string sessionId) => [];
        public ModLoadProblem? GetLoadProblem(string userId, string modId) => null;
    }

    private sealed class ScriptedCanvases : ICanvasService
    {
        public List<(string Id, int IfVersion, CanvasActor Actor)> Written { get; } = [];

        public Task<CanvasResult<CanvasOutcome>> WriteAsync(string sessionId, string canvasId, JsonNode? patch, int ifVersion, CanvasActor actor, CancellationToken ct = default)
        {
            Written.Add((canvasId, ifVersion, actor));
            var canvas = new Canvas { Id = canvasId, SessionId = sessionId, Kind = "k", Title = "Flaky", StateJson = "{}", Version = ifVersion + 1 };
            return Task.FromResult(CanvasResult.Ok(new CanvasOutcome(canvas, "added /tests/-", Created: false)));
        }

        public Task<IReadOnlyList<CanvasListItem>> ListAsync(string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Canvas?> GetAsync(string sessionId, string canvasId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CanvasResult<CanvasOutcome>> OpenAsync(string sessionId, string kind, string title, JsonNode? state, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CanvasResult<CanvasOutcome>> OpenDeclaredAsync(string sessionId, string kind, JsonNode? input, string? title, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CanvasResult<string>> ReadAsync(string sessionId, string canvasId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CanvasResult<Canvas>> FocusAsync(string sessionId, string canvasId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CanvasResult<Canvas>> CloseAsync(string sessionId, string canvasId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<CanvasResult<Canvas>> UpdatePageAsync(string sessionId, string canvasId, Func<PageState, PageState?> change, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
