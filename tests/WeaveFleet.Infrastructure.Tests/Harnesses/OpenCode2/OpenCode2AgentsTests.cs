using System.Net;
using System.Text;
using System.Text.Json;
using WeaveFleet.Application.Sessions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Infrastructure.Harnesses.OpenCode2;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.OpenCode2;

/// <summary>
/// The agents, models and commands an OpenCode 2 folder offers, and a session keeping the agent and model its
/// prompts pick. Response shapes are from a real 2.0.8 server with a scripted model.
/// </summary>
public sealed class OpenCode2AgentsTests
{
    private const string Session = "ses_f4757bafdffeumBBeC3TnOloNn";
    private const string Folder = "/work/rocket";

    [Fact]
    public async Task The_catalog_loads_the_folder_before_listing_what_it_offers()
    {
        // V2 reads a folder's config lazily; listed before that, its agents come back without the user's own.
        var api = CatalogApi();
        await using var server = LoadingServer(api);

        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        api.Requests[0].Path.ShouldBe("/api/location");
        api.Requests.Skip(1).Select(r => r.Path).Order().ShouldBe(
            ["/api/agent", "/api/config", "/api/model", "/api/model/default", "/api/provider"]);
    }

    [Fact]
    public async Task The_catalog_waits_out_a_503_while_V2_is_still_settling_its_plugins()
    {
        // 2.2 answers 503 ServiceUnavailableError on /api/agent (and /api/model) until the folder's plugins have settled.
        var agent503s = 2;
        var api = CatalogApi(intercept: request => request.RequestUri!.AbsolutePath == "/api/agent" && Interlocked.Decrement(ref agent503s) >= 0
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"_tag":"ServiceUnavailableError","message":"Plugins are still loading"}""", Encoding.UTF8, "application/json"),
            }
            : null);
        await using var server = LoadingServer(api);
        server.Client.RetryDelay = TimeSpan.FromMilliseconds(1);

        var catalog = await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        catalog.Agents.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task The_catalog_waits_for_the_plugins_the_config_lists_before_reading_agents()
    {
        // 2.2.7 answers /api/agent at once with what is loaded: on a cold folder that is V2's own agents, and the
        // agents a plugin (Weave) adds come only once the plugin is in the plugin list.
        var pluginReads = 0;
        var api = CatalogApi(intercept: request => request.RequestUri!.AbsolutePath switch
        {
            "/api/config" => Json("""[{"type":"document","info":{"plugins":["@weaveio/weave-adapter-opencode2@0.2.0"]}}]"""),
            "/api/plugin" => Json(++pluginReads > 2
                ? """{"data":[{"id":"weave","source":{"type":"package","target":"@weaveio/weave-adapter-opencode2@0.2.0"}}]}"""
                : """{"data":[]}"""),
            "/api/agent" => Json(pluginReads > 2
                ? """{"data":[{"id":"build","name":"Build","mode":"primary","permissions":[]},{"id":"loom","name":"loom","mode":"primary","permissions":[]}]}"""
                : """{"data":[{"id":"build","name":"Build","mode":"primary","permissions":[]}]}"""),
            _ => null,
        });
        await using var server = LoadingServer(api);
        server.Client.PluginPollDelay = TimeSpan.FromMilliseconds(1);

        var catalog = await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        catalog.Agents.Select(a => a.Name).ShouldContain("loom");
    }

    [Fact]
    public async Task A_plugin_V2_never_lists_does_not_hold_the_catalog_up_for_long()
    {
        var api = CatalogApi(intercept: request => request.RequestUri!.AbsolutePath switch
        {
            "/api/config" => Json("""[{"type":"document","info":{"plugins":["broken-plugin@1.0.0"]}}]"""),
            "/api/plugin" => Json("""{"data":[]}"""),
            _ => null,
        });
        await using var server = LoadingServer(api);
        server.Client.PluginWait = TimeSpan.FromMilliseconds(50);
        server.Client.PluginPollDelay = TimeSpan.FromMilliseconds(1);

        var catalog = await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);
        catalog.Agents.ShouldNotBeEmpty();

        // The next read doesn't wait for it again.
        var pluginReads = api.Requests.Count(r => r.Path == "/api/plugin");
        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);
        api.Requests.Count(r => r.Path == "/api/plugin").ShouldBe(pluginReads);
    }

    [Fact]
    public async Task Every_catalog_request_names_the_folder()
    {
        var queries = new List<string>();
        var api = CatalogApi(request => queries.Add(request.RequestUri!.Query));
        await using var server = LoadingServer(api);

        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        queries.ShouldAllBe(query => query == "?location%5Bdirectory%5D=%2Fwork%2Frocket");
    }

    [Fact]
    public async Task A_new_folder_is_listed_once_V2_says_it_has_loaded_it()
    {
        // GET /api/location returns before V2 has read the folder's config; its catalog events say when it has.
        await using var server = Server(CatalogApi());

        var loading = server.LoadLocationAsync(Folder, CancellationToken.None);
        await Task.Delay(200);
        loading.IsCompleted.ShouldBeFalse();

        foreach (var evt in LocationLoaded(Folder))
            server.Route(evt);

        await loading.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Events_for_another_folder_do_not_count()
    {
        await using var server = Server(CatalogApi());

        var loading = server.LoadLocationAsync(Folder, CancellationToken.None);
        foreach (var evt in LocationLoaded("/work/comet"))
            server.Route(evt);
        await Task.Delay(200);

        loading.IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task A_folder_already_loaded_is_not_loaded_again()
    {
        var api = CatalogApi();
        await using var server = LoadingServer(api);

        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);
        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        api.Requests.Count(r => r.Path == "/api/location").ShouldBe(1);
    }

    [Fact]
    public async Task A_folder_V2_unloaded_is_waited_for_again()
    {
        // V2 unloads a folder that has been quiet for an hour. Read straight after, its agents come back empty
        // (checked on 2.0.15), so the next read loads it and waits as it did the first time.
        await using var server = Server(CatalogApi());
        var first = server.LoadLocationAsync(Folder, CancellationToken.None);
        foreach (var evt in LocationLoaded(Folder))
            server.Route(evt);
        await first.WaitAsync(TimeSpan.FromSeconds(5));

        server.Route(LocationShutDown(Folder));
        var again = server.LoadLocationAsync(Folder, CancellationToken.None);
        await Task.Delay(200);
        again.IsCompleted.ShouldBeFalse();

        foreach (var evt in LocationLoaded(Folder))
            server.Route(evt);
        await again.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Another_folder_unloading_leaves_this_one_loaded()
    {
        var api = CatalogApi();
        await using var server = LoadingServer(api);
        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        server.Route(LocationShutDown("/work/comet"));
        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        api.Requests.Count(r => r.Path == "/api/location").ShouldBe(1);
    }

    [Fact]
    public async Task A_folder_V2_is_slow_to_load_is_listed_as_it_is_after_a_while()
    {
        var api = CatalogApi();
        await using var server = new OpenCode2Server("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance)
        {
            LocationLoadTimeout = TimeSpan.FromMilliseconds(100),
        };

        var catalog = await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        catalog.Agents.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task A_folder_whose_agents_and_commands_come_naming_no_folder_is_loaded()
    {
        // 2.3.2 with the Weave adapter, in a git repository: the folder's provider and model events name it, and its
        // agent and command events, rebuilt by the plugin while V2 loads the folder, name none (captured 23 Nov 2026).
        var api = CatalogApi();
        await using var server = new OpenCode2Server("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance)
        {
            LocationLoadTimeout = TimeSpan.FromSeconds(30),
        };
        var load = server.LoadLocationAsync(Folder, CancellationToken.None);
        // V2 is asked to load it, then sends its events.
        while (!api.Requests.Any(r => r.Path == "/api/location"))
            await Task.Delay(10);

        server.Route(CatalogEvent("provider.updated", Folder));
        server.Route(CatalogEvent("model.updated", Folder));
        server.Route(CatalogEvent("agent.updated", directory: null));
        server.Route(CatalogEvent("command.updated", directory: null));

        await load.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_folder_V2_loaded_before_Fleet_asked_counts_its_agents_and_commands_naming_no_folder()
    {
        // V2 loads a folder on any request that names it (a new session's browser attach does), so in a session the
        // user prompts a few seconds after it's idle, the events naming no folder went by before the prompt asked.
        var api = CatalogApi();
        await using var server = new OpenCode2Server("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance)
        {
            LocationLoadTimeout = TimeSpan.FromSeconds(30),
        };
        server.Route(CatalogEvent("provider.updated", Folder));
        server.Route(CatalogEvent("model.updated", Folder));
        server.Route(CatalogEvent("agent.updated", directory: null));
        server.Route(CatalogEvent("command.updated", directory: null));

        await server.LoadLocationAsync(Folder, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task An_agent_event_naming_no_folder_leaves_a_folder_already_loaded_alone()
    {
        // Not a change to the folder's catalog either: only a folder's own events say its catalog changed.
        var api = CatalogApi();
        await using var server = LoadingServer(api);
        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        server.Route(CatalogEvent("agent.updated", directory: null));
        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        api.Requests.Count(r => r.Path == "/api/location").ShouldBe(1);
    }

    [Fact]
    public async Task A_folder_that_never_finished_loading_is_waited_for_once()
    {
        // Seen on 2.3: V2 sends a folder's provider and model events but never its agent and command ones, and it
        // works in that folder all the same. Each prompt read the catalog and settled the folder, so each waited out
        // the timeout twice (30 s) before it went.
        var api = CatalogApi();
        await using var server = new OpenCode2Server("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance)
        {
            LocationLoadTimeout = TimeSpan.FromSeconds(1),
        };
        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        await server.SettleLocationAsync(Folder, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        // Asked for once: the reads after the first went straight on, without loading and waiting again.
        api.Requests.Count(r => r.Path == "/api/location").ShouldBe(1);
    }

    [Fact]
    public async Task A_folder_that_timed_out_and_unloaded_is_waited_for_again()
    {
        var api = CatalogApi();
        await using var server = new OpenCode2Server("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance)
        {
            LocationLoadTimeout = TimeSpan.FromMilliseconds(100),
        };
        await server.LoadLocationAsync(Folder, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        server.Route(LocationShutDown(Folder));
        await server.LoadLocationAsync(Folder, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        api.Requests.Count(r => r.Path == "/api/location").ShouldBe(2);
    }

    [Fact]
    public async Task The_catalog_offers_the_folders_agents_and_the_models_of_providers_that_are_on()
    {
        await using var server = LoadingServer(CatalogApi());

        var catalog = await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        catalog.Agents.Select(a => a.Name).ShouldBe(["rocket", "build", "general", "title", "plan", "reviewer"]);
        catalog.Agents.Single(a => a.Name == "general").Mode.ShouldBe("subagent");
        catalog.Agents.Single(a => a.Name == "title").Hidden.ShouldBeTrue();
        catalog.Agents.Single(a => a.Name == "rocket").ModelId.ShouldBe("fake-model-2");

        // The switched-off provider and the switched-off model aren't offered.
        catalog.Providers.Select(p => p.Id).ShouldBe(["fakellm"]);
        var provider = catalog.Providers.Single();
        provider.Name.ShouldBe("Fake LLM");
        provider.Models.Select(m => (m.Id, m.Name)).ShouldBe([("fake-model", "Fake"), ("fake-model-2", "Fake Two")]);
        provider.Models[0].Variants.ShouldBe(["low", "medium", "high"]);
        provider.Models[1].Variants.ShouldBeNull();
    }

    [Fact]
    public async Task The_defaults_are_the_configured_agent_and_model()
    {
        await using var server = LoadingServer(CatalogApi());

        var catalog = await OpenCode2Catalog.ReadAsync(server, Folder, CancellationToken.None);

        // V2 lists its default agent first.
        catalog.DefaultAgent.ShouldBe("rocket");
        (catalog.DefaultModelProviderId, catalog.DefaultModelId).ShouldBe(("fakellm", "fake-model"));
    }

    [Fact]
    public void The_default_agent_is_the_first_V2_lists_that_can_run_a_session()
    {
        // V2 puts its default first; that's the config's default_agent, else one a plugin (Weave) picked, else build.
        var agents = new List<OpenCode2AgentInfo>
        {
            new() { Id = "title", Mode = "primary", Hidden = true },
            new() { Id = "general", Mode = "subagent" },
            new() { Id = "loom", Mode = "primary" },
            new() { Id = "build", Mode = "primary" },
        };

        OpenCode2Catalog.ToCatalog(agents, [], [], defaultModel: null).DefaultAgent.ShouldBe("loom");
        OpenCode2Catalog.ToCatalog([], [], [], defaultModel: null).DefaultAgent.ShouldBeNull();
    }

    [Fact]
    public async Task A_session_lists_the_commands_of_its_folder()
    {
        var api = CatalogApi();
        await using var server = LoadingServer(api);
        await using var session = NewSession(server);

        var commands = await session.GetCommandsAsync(CancellationToken.None);

        // The folder may have loaded (its events arrived) before the read asked for it.
        api.Requests.Select(r => r.Path).ShouldContain("/api/command");
        api.Requests.Select(r => r.Path).ShouldContain("/api/skill");
        commands.Select(c => (c.Name, c.Description)).ShouldBe(
        [
            ("init", "guided AGENTS.md setup"),
            ("hello", "Says hello"),
            // V2 lists skills apart from commands; a command of the same name ("hello") wins.
            ("fleet-walkthrough", "Walk the user through a change"),
        ]);
    }

    [Fact]
    public async Task A_folder_whose_skills_cant_be_read_still_lists_its_commands()
    {
        var api = CatalogApi(skills: null);
        await using var server = LoadingServer(api);
        await using var session = NewSession(server);

        var commands = await session.GetCommandsAsync(CancellationToken.None);

        commands.Select(c => c.Name).ShouldBe(["init", "hello"]);
    }

    [Fact]
    public async Task A_skill_runs_as_a_prompt_that_names_it_under_Fleets_id()
    {
        // V2 has no command for a skill (its command route answers 404): a prompt's skills make V2 add its content.
        var api = SkillsAndCommands();
        await using var server = Server(api);
        await using var session = NewSession(server);

        var messageId = await session.SendCommandAsync(
            new CommandOptions { Command = "fleet-walkthrough", Arguments = "the branch", MessageId = "msg_fleet" },
            CancellationToken.None);

        messageId.ShouldBe("msg_fleet");
        api.Posts().ShouldNotContain(r => r.Path.EndsWith("/command", StringComparison.Ordinal));
        var prompt = api.Posts().Single(r => r.Path.EndsWith("/prompt", StringComparison.Ordinal));
        prompt.Path.ShouldBe($"/api/session/{Session}/prompt");
        JsonDocument.Parse(prompt.Body!).RootElement.GetRawText().ShouldBe(
            """{"id":"msg_fleet","text":"/fleet-walkthrough the branch","skills":[{"id":"fleet-walkthrough","name":"fleet-walkthrough"}]}""");
    }

    [Fact]
    public async Task Skills_named_with_a_dollar_go_with_the_prompt_and_an_unknown_one_goes_as_a_note()
    {
        var api = SkillsAndCommands();
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync(
            "use $fleet-walkthrough then $nothing-here",
            new PromptOptions { MessageId = "msg_fleet", Skills = ["fleet-walkthrough", "nothing-here"] },
            CancellationToken.None);

        var posts = api.Posts().Where(r => r.Path.Contains("/synthetic") || r.Path.EndsWith("/prompt", StringComparison.Ordinal)).ToList();
        posts.Select(r => r.Path.Split('/')[^1]).ShouldBe(["synthetic", "prompt"]);
        JsonDocument.Parse(posts[0].Body!).RootElement.GetProperty("text").GetString().ShouldBe(SkillMentions.Note(["nothing-here"]));
        JsonDocument.Parse(posts[1].Body!).RootElement.GetRawText().ShouldBe(
            """{"id":"msg_fleet","text":"use $fleet-walkthrough then $nothing-here","skills":[{"id":"fleet-walkthrough","name":"fleet-walkthrough"}]}""");
    }

    [Fact]
    public async Task A_dollar_skill_is_a_skill_even_when_a_command_has_its_name()
    {
        var api = SkillsAndCommands();
        await using var server = Server(api);

        var (known, unknown) = await OpenCode2Catalog.FindSkillsAsync(server, Folder, ["hello", "fleet-walkthrough"], CancellationToken.None);

        // "hello" is a command and also a skill in the fixture: unlike /hello, $hello is the skill.
        known.Select(s => s.Name).ShouldBe(["hello", "fleet-walkthrough"]);
        unknown.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_command_named_like_a_skill_runs_as_the_command()
    {
        var api = SkillsAndCommands();
        await using var server = TakingCommandsIn(api, "msg_command");
        await using var session = NewSession(server);

        await session.SendCommandAsync(new CommandOptions { Command = "hello" }, CancellationToken.None);

        api.Posts().ShouldNotContain(r => r.Path.EndsWith("/prompt", StringComparison.Ordinal));
        api.Posts().Single(r => r.Path.EndsWith("/command", StringComparison.Ordinal)).Path.ShouldBe($"/api/session/{Session}/command");
    }

    [Fact]
    public async Task A_prompt_switches_the_session_to_the_agent_and_model_it_names_first()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync("hi", new PromptOptions { Agent = "rocket", ProviderId = "fakellm", ModelId = "fake-model-2", MessageId = "msg_1" }, CancellationToken.None);

        api.Requests.Select(r => r.Path).ShouldBe(
        [
            $"/api/session/{Session}/agent",
            $"/api/session/{Session}/model",
            $"/api/session/{Session}/prompt",
        ]);
        Body(api, 0).GetProperty("agent").GetString().ShouldBe("rocket");
        Body(api, 1).GetProperty("model").GetRawText().ShouldBe("""{"id":"fake-model-2","providerID":"fakellm"}""");
        Body(api, 2).GetProperty("text").GetString().ShouldBe("hi");
    }

    [Fact]
    public async Task The_session_keeps_its_choice_so_the_next_prompt_switches_nothing()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);
        var options = new PromptOptions { Agent = "rocket", ProviderId = "fakellm", ModelId = "fake-model-2" };

        await session.SendPromptAsync("hi", options, CancellationToken.None);
        await session.SendPromptAsync("again", options, CancellationToken.None);

        api.Requests.Count(r => r.Path.EndsWith("/agent", StringComparison.Ordinal)).ShouldBe(1);
        api.Requests.Count(r => r.Path.EndsWith("/model", StringComparison.Ordinal)).ShouldBe(1);
        api.Requests[^1].Path.ShouldBe($"/api/session/{Session}/prompt");
    }

    [Fact]
    public async Task A_resumed_session_starts_from_the_agent_and_model_V2_has_for_it()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server, new OpenCode2SessionInfo
        {
            Id = Session,
            Agent = "rocket",
            Model = new OpenCode2ModelRef { Id = "fake-model-2", ProviderId = "fakellm", Variant = "default" },
        });

        await session.SendPromptAsync("hi", new PromptOptions { Agent = "rocket", ProviderId = "fakellm", ModelId = "fake-model-2" }, CancellationToken.None);

        api.Requests.Select(r => r.Path).ShouldBe([$"/api/session/{Session}/prompt"]);
    }

    [Fact]
    public async Task A_switch_made_elsewhere_is_what_the_next_prompt_compares_with()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);
        session.OnEvent(Event("session.agent.selected", $$"""{"sessionID":"{{Session}}","agent":"plan","previous":"build"}"""));
        session.OnEvent(Event("session.model.selected", $$$"""{"sessionID":"{{{Session}}}","model":{"id":"fake-model","providerID":"fakellm","variant":"default"}}"""));

        await session.SendPromptAsync("hi", new PromptOptions { Agent = "plan" }, CancellationToken.None);

        api.Posts().Select(r => r.Path).ShouldBe([$"/api/session/{Session}/prompt"]);
    }

    [Fact]
    public async Task A_prompt_in_a_folder_V2_has_only_just_loaded_waits_for_the_folders_second_refresh()
    {
        // V2 refreshes a new folder's providers a moment after it first sends them; a request in between can reach the
        // provider's wrong address and fail with HTTP 404 (seen on the first turn of a quick chat).
        var time = new FakeTimeProvider();
        var api = Accepting();
        await using var server = new OpenCode2Server("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance) { Time = time };
        await using var session = NewSession(server);
        server.MarkLoadedAgo(Folder, TimeSpan.Zero);

        var sending = session.SendPromptAsync("hi", new PromptOptions { ProviderId = "fakellm", ModelId = "fake-model" }, CancellationToken.None);
        await Task.Delay(200);

        sending.IsCompleted.ShouldBeFalse();
        api.Posts().ShouldBeEmpty();

        await Task.Run(() => time.Advance(server.LocationSettleTime));
        await sending.WaitAsync(TimeSpan.FromSeconds(5));

        api.Posts().Select(r => r.Path).ShouldContain($"/api/session/{Session}/prompt");
    }

    [Fact]
    public async Task A_prompt_in_a_folder_loaded_a_while_ago_is_sent_at_once()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync("hi", new PromptOptions { ProviderId = "fakellm", ModelId = "fake-model" }, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        api.Posts().Select(r => r.Path).ShouldContain($"/api/session/{Session}/prompt");
    }

    [Fact]
    public async Task A_prompt_that_names_no_model_runs_on_its_agents_own_model()
    {
        // V2 keeps the model on the session and never takes it from a primary agent: left alone, a new session runs
        // on whatever V2 picks (the newest model it can reach), not the model Fleet shows as Default.
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync("hi", new PromptOptions { Agent = "rocket" }, CancellationToken.None);

        api.Posts().Select(r => r.Path).ShouldBe(
        [
            $"/api/session/{Session}/agent",
            $"/api/session/{Session}/model",
            $"/api/session/{Session}/prompt",
        ]);
        Body(api, 1).GetProperty("model").GetRawText().ShouldBe("""{"id":"fake-model-2","providerID":"fakellm"}""");
    }

    [Fact]
    public async Task A_prompt_that_names_neither_runs_on_the_default_agents_own_model()
    {
        // V2 lists its default agent (rocket here) first.
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync("hi", null, CancellationToken.None);

        api.Posts().Select(r => r.Path).ShouldBe([$"/api/session/{Session}/model", $"/api/session/{Session}/prompt"]);
        Body(api, 0).GetProperty("model").GetRawText().ShouldBe("""{"id":"fake-model-2","providerID":"fakellm"}""");
    }

    [Fact]
    public async Task An_agent_without_a_model_of_its_own_runs_on_the_folders_default()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server, new OpenCode2SessionInfo
        {
            Id = Session,
            Agent = "rocket",
            Model = new OpenCode2ModelRef { Id = "fake-model-2", ProviderId = "fakellm", Variant = "default" },
        });

        await session.SendPromptAsync("hi", new PromptOptions { Agent = "plan" }, CancellationToken.None);

        Body(api, 1).GetProperty("model").GetRawText().ShouldBe("""{"id":"fake-model","providerID":"fakellm"}""");
    }

    [Fact]
    public async Task A_model_the_prompt_names_wins_over_the_agents_own()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync("hi", new PromptOptions { Agent = "rocket", ProviderId = "fakellm", ModelId = "fake-model" }, CancellationToken.None);

        Body(api, 1).GetProperty("model").GetRawText().ShouldBe("""{"id":"fake-model","providerID":"fakellm"}""");
        api.Requests.ShouldNotContain(r => r.Path == "/api/agent");
    }

    [Fact]
    public async Task Effort_without_a_model_is_the_variant_of_the_agents_own()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync("hi", new PromptOptions { Agent = "rocket", Effort = "high" }, CancellationToken.None);

        Body(api, 1).GetProperty("model").GetRawText().ShouldBe("""{"id":"fake-model-2","providerID":"fakellm","variant":"high"}""");
    }

    [Fact]
    public async Task A_session_already_on_its_agents_model_switches_nothing()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync("hi", new PromptOptions { Agent = "rocket" }, CancellationToken.None);
        await session.SendPromptAsync("again", null, CancellationToken.None);

        api.Posts().Count(r => r.Path.EndsWith("/model", StringComparison.Ordinal)).ShouldBe(1);
        api.Posts()[^1].Path.ShouldBe($"/api/session/{Session}/prompt");
    }

    [Fact]
    public async Task A_prompt_still_goes_when_V2_cannot_say_the_agents_model()
    {
        var api = new StubHandler(request => request.RequestUri!.AbsolutePath == "/api/agent"
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
            : Json("""{"data":{"id":"msg_1"}}"""));
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync("hi", new PromptOptions { Agent = "rocket" }, CancellationToken.None);

        api.Posts().Select(r => r.Path).ShouldBe([$"/api/session/{Session}/agent", $"/api/session/{Session}/prompt"]);
    }

    [Theory]
    [InlineData("high", "high")]
    [InlineData(null, null)]
    [InlineData(PromptEffort.ModelDefault, null)]
    public async Task Effort_is_the_models_variant(string? effort, string? variant)
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);

        await session.SendPromptAsync("hi", new PromptOptions { ProviderId = "fakellm", ModelId = "fake-model", Effort = effort }, CancellationToken.None);

        var model = Body(api, 0).GetProperty("model");
        model.TryGetProperty("variant", out var sent).ShouldBe(variant is not null);
        if (variant is not null)
            sent.GetString().ShouldBe(variant);
    }

    [Fact]
    public void Effort_alone_changes_the_variant_of_the_default_model()
    {
        var fallback = new OpenCode2ModelRef { Id = "fake-model", ProviderId = "fakellm", Variant = "low" };

        OpenCode2HarnessSession.ChosenModel(fallback, null, null, "high").ShouldBe(fallback with { Variant = "high" });
        OpenCode2HarnessSession.ChosenModel(fallback, null, null, null).ShouldBe(fallback);
        OpenCode2HarnessSession.ChosenModel(null, null, null, "high").ShouldBeNull();
    }

    [Fact]
    public void A_model_without_a_variant_is_the_same_as_its_default_variant()
    {
        var chosen = new OpenCode2ModelRef { Id = "fake-model", ProviderId = "fakellm" };

        OpenCode2HarnessSession.SameModel(chosen, chosen with { Variant = "default" }).ShouldBeTrue();
        OpenCode2HarnessSession.SameModel(chosen, chosen with { Variant = "high" }).ShouldBeFalse();
        OpenCode2HarnessSession.SameModel(chosen, null).ShouldBeFalse();
    }

    [Fact]
    public async Task A_command_runs_with_its_arguments_as_the_text()
    {
        var api = Accepting();
        await using var server = TakingCommandsIn(api, "msg_command");
        await using var session = NewSession(server);

        await session.SendCommandAsync(new CommandOptions { Command = "hello", Arguments = "the world" }, CancellationToken.None);

        var request = api.Posts().Single(r => r.Path.EndsWith("/command", StringComparison.Ordinal));
        request.Path.ShouldBe($"/api/session/{Session}/command");
        JsonDocument.Parse(request.Body!).RootElement.GetRawText().ShouldBe("""{"name":"hello","text":"the world"}""");
    }

    [Fact]
    public async Task A_command_V2_does_not_have_says_so_in_words()
    {
        // A typo, or a command from a plugin that has since gone.
        var api = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            var path when path.EndsWith("/command", StringComparison.Ordinal) => new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"_tag":"CommandNotFound","message":"Command not found: reveiw"}"""),
            },
            "/api/agent" => Json(AgentsJson),
            "/api/model/default" => Json(DefaultModelJson),
            _ => new HttpResponseMessage(HttpStatusCode.NoContent),
        });
        await using var server = Server(api);
        await using var session = NewSession(server);

        var refused = await Should.ThrowAsync<InvalidOperationException>(() =>
            session.SendCommandAsync(new CommandOptions { Command = "reveiw", Arguments = "the changelog" }, CancellationToken.None));

        refused.Message.ShouldBe("OpenCode 2 has no /reveiw command.");
    }

    [Fact]
    public async Task A_command_without_arguments_sends_empty_text()
    {
        // V2 requires the text.
        var api = Accepting();
        await using var server = TakingCommandsIn(api, "msg_command");
        await using var session = NewSession(server);

        await session.SendCommandAsync(new CommandOptions { Command = "init" }, CancellationToken.None);

        var command = api.Posts().Single(r => r.Path.EndsWith("/command", StringComparison.Ordinal));
        JsonDocument.Parse(command.Body!).RootElement.GetProperty("text").GetString().ShouldBe("");
    }

    [Fact]
    public async Task A_command_says_which_user_message_V2_made_of_it()
    {
        // V2's command route neither takes an id nor returns one: the message's id is in V2's inbox.
        var api = Accepting();
        await using var server = TakingCommandsIn(api, "msg_0d1eda667001SQ0X1r7eLpxOMf");
        await using var session = NewSession(server);

        var messageId = await session.SendCommandAsync(
            new CommandOptions { Command = "tidy", Arguments = "src/auth", MessageId = "msg_fleet" },
            CancellationToken.None);

        messageId.ShouldBe("msg_0d1eda667001SQ0X1r7eLpxOMf");
    }

    [Fact]
    public async Task A_prompt_V2_takes_in_while_a_command_runs_is_not_the_commands()
    {
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);
        // Sent before the command; V2 takes it in while the command runs.
        await session.SendPromptAsync("hello", new PromptOptions { MessageId = "msg_prompt" }, CancellationToken.None);
        api.OnRequest = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/command", StringComparison.Ordinal))
            {
                server.Route(UserMessageTakenIn("msg_prompt"));
                server.Route(UserMessageTakenIn("msg_command"));
            }
        };

        var messageId = await session.SendCommandAsync(new CommandOptions { Command = "tidy" }, CancellationToken.None);

        messageId.ShouldBe("msg_command");
    }

    [Fact]
    public async Task A_command_that_puts_no_message_in_says_so()
    {
        // A command that runs as a subagent puts its prompt in a child session.
        var api = Accepting();
        await using var server = Server(api);
        await using var session = NewSession(server);
        session.CommandMessageWait = TimeSpan.FromMilliseconds(50);

        var messageId = await session.SendCommandAsync(new CommandOptions { Command = "review" }, CancellationToken.None);

        messageId.ShouldBeNull();
    }

    [Fact]
    public async Task An_off_the_record_question_is_answered_by_generate()
    {
        var api = new StubHandler(_ => Json("""{"data":{"text":"You asked for a greeting; it said hello."}}"""));
        await using var server = OpenCode2EventlessServer(api);
        await using var session = NewSession(server);

        var answer = await session.AskOffTheRecordAsync("Recap please", CancellationToken.None);

        answer.ShouldBe("You asked for a greeting; it said hello.");
        var request = api.Requests.Where(r => r.Path != "/api/event").ShouldHaveSingleItem();
        request.Path.ShouldBe($"/api/session/{Session}/generate");
        JsonDocument.Parse(request.Body!).RootElement.GetProperty("prompt").GetString().ShouldBe("Recap please");
    }

    [Fact]
    public async Task An_off_the_record_answer_carries_the_tokens_generate_reports()
    {
        // OpenCode 2.2.7 adds tokens and cost to a generate reply (shape from its openapi.json).
        var api = new StubHandler(_ => Json("""
            {"data":{"text":"Done.","tokens":{"input":1200,"output":80,"reasoning":20,"cache":{"read":900,"write":100}},"cost":0.0042}}
            """));
        await using var server = OpenCode2EventlessServer(api);
        await using var session = NewSession(server);

        var conversation = (await session.StartOffTheRecordAsync(CancellationToken.None)).ShouldNotBeNull();
        var answer = await conversation.AskAsync("Recap please", CancellationToken.None);

        answer.ShouldBe(new OffTheRecordAnswer("Done.", new OffTheRecordTokens(2300, 900)));
    }

    [Fact]
    public async Task A_follow_up_off_the_record_carries_the_question_and_answer_before_it()
    {
        var answers = new Queue<string>(["name: first", "name: second"]);
        var api = new StubHandler(request => request.RequestUri!.AbsolutePath.EndsWith("/generate", StringComparison.Ordinal)
            ? Json("{\"data\":{\"text\":\"" + answers.Dequeue() + "\"}}")
            : Json("{}"));
        await using var server = OpenCode2EventlessServer(api);
        await using var session = NewSession(server);

        var conversation = (await session.StartOffTheRecordAsync(CancellationToken.None)).ShouldNotBeNull();
        var first = await conversation.AskAsync("Draft it", CancellationToken.None);
        var second = await conversation.AskAsync("That file has errors.", CancellationToken.None);
        await conversation.DisposeAsync();

        // These replies carry no tokens (2.2.6), and generate keeps nothing: there's no fork to delete.
        (first, second).ShouldBe((new OffTheRecordAnswer("name: first", null), new OffTheRecordAnswer("name: second", null)));
        var requests = api.Requests.Where(r => r.Path != "/api/event").ToList();
        requests.Select(r => r.Path).ShouldBe([$"/api/session/{Session}/generate", $"/api/session/{Session}/generate"]);
        JsonDocument.Parse(requests[0].Body!).RootElement.GetProperty("prompt").GetString().ShouldBe("Draft it");
        JsonDocument.Parse(requests[1].Body!).RootElement.GetProperty("prompt").GetString()
            .ShouldBe("Draft it\n\nYour answer was:\n\nname: first\n\nThat file has errors.");
    }

    [Fact]
    public async Task A_throwaway_session_made_for_questions_off_the_record_is_deleted_once_when_the_conversation_ends()
    {
        var deleted = 0;
        var conversation = new OpenCode2OffTheRecordConversation(
            (_, ct) => Task.FromCanceled<string?>(new CancellationToken(canceled: true)),
            TimeSpan.FromSeconds(5),
            () => { deleted++; return Task.CompletedTask; });

        await Should.ThrowAsync<OperationCanceledException>(() => conversation.AskAsync("Draft it", CancellationToken.None));
        await conversation.DisposeAsync();
        await conversation.DisposeAsync();

        deleted.ShouldBe(1);
    }

    [Fact]
    public void OpenCode_2_offers_agents_models_commands_subagents_recaps_and_profiles()
    {
        var capabilities = new OpenCode2Harness().Capabilities;

        capabilities.SupportsAgents.ShouldBeTrue();
        capabilities.SupportsModelSelection.ShouldBeTrue();
        capabilities.SupportsCommands.ShouldBeTrue();
        capabilities.SupportsDelegation.ShouldBeTrue();
        capabilities.SupportsOffTheRecordPrompt.ShouldBeTrue();
        // Fork copies the conversation with V2's own fork.
        capabilities.SupportsForking.ShouldBeTrue();
        capabilities.SupportsProfiles.ShouldBeTrue();
    }

    /// <summary>The folder's config sets <c>default_agent</c> to rocket, so V2 lists it first.</summary>
    private const string AgentsJson = """
        {"location":{"directory":"/work/rocket"},"data":[
          {"id":"rocket","name":"rocket","mode":"primary","hidden":false,"model":{"id":"fake-model-2","providerID":"fakellm"},"permissions":[]},
          {"id":"build","name":"Build","mode":"primary","hidden":false,"permissions":[]},
          {"id":"general","name":"General","mode":"subagent","hidden":false,"permissions":[]},
          {"id":"title","name":"Title","mode":"primary","hidden":true,"permissions":[]},
          {"id":"plan","name":"Plan","mode":"primary","hidden":false,"permissions":[]},
          {"id":"reviewer","name":"reviewer","mode":"primary","hidden":false,"permissions":[]}]}
        """;

    private const string CommandsJson
        = """{"location":{"directory":"/work/rocket"},"data":[{"name":"init","description":"guided AGENTS.md setup"},{"name":""},{"name":"hello","description":"Says hello"}]}""";

    private const string SkillsJson = """
        {"location":{"directory":"/work/rocket"},"data":[
          {"id":"hello","name":"hello","description":"A skill a command shadows","path":"/skills/hello/SKILL.md","content":"x"},
          {"id":"fleet-walkthrough","name":"fleet-walkthrough","description":"Walk the user through a change","path":"/skills/fleet-walkthrough/SKILL.md","content":"x"},
          {"id":"","name":""}]}
        """;

    /// <summary>V2 listing commands and skills, and taking a session's prompts and commands.</summary>
    private static StubHandler SkillsAndCommands() => new(request => request.RequestUri!.AbsolutePath switch
    {
        "/api/command" => Json(CommandsJson),
        "/api/skill" => Json(SkillsJson),
        var path when path.EndsWith("/prompt", StringComparison.Ordinal)
            => Json("""{"data":{"id":"msg_fleet","sessionID":"ses_1","time":{"created":1},"type":"user","payload":{"text":"hi"},"delivery":"steer"}}"""),
        "/api/agent" => Json(AgentsJson),
        "/api/model/default" => Json(DefaultModelJson),
        _ => new HttpResponseMessage(HttpStatusCode.NoContent),
    });

    private static StubHandler CatalogApi(
        Action<HttpRequestMessage>? seen = null,
        string? skills = SkillsJson,
        Func<HttpRequestMessage, HttpResponseMessage?>? intercept = null) => new(request =>
    {
        seen?.Invoke(request);
        return intercept?.Invoke(request) ?? request.RequestUri!.AbsolutePath switch
        {
            "/api/location" => Json("""{"directory":"/work/rocket","project":{"id":"p","directory":"/work/rocket","canonical":"/work/rocket"}}"""),
            "/api/agent" => Json(AgentsJson),
            "/api/model" => Json("""
                {"location":{"directory":"/work/rocket"},"data":[
                  {"id":"big-pickle","modelID":"big-pickle","providerID":"opencode","name":"Big Pickle","enabled":true,"variants":[]},
                  {"id":"fake-model","modelID":"fake-model","providerID":"fakellm","name":"Fake","enabled":true,"variants":[{"id":"low"},{"id":"medium"},{"id":"high"}]},
                  {"id":"fake-model-2","modelID":"fake-model-2","providerID":"fakellm","name":"Fake Two","enabled":true,"variants":[]},
                  {"id":"fake-old","modelID":"fake-old","providerID":"fakellm","name":"Fake Old","enabled":false,"variants":[]}]}
                """),
            "/api/model/default" => Json(DefaultModelJson),
            "/api/provider" => Json("""
                {"location":{"directory":"/work/rocket"},"data":[
                  {"id":"opencode","name":"OpenCode Zen","activation":"disabled","package":"p"},
                  {"id":"fakellm","name":"Fake LLM","activation":"enabled","package":"p"}]}
                """),
            "/api/command" => Json(CommandsJson),
            "/api/skill" when skills is not null => Json(skills),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    });

    private static readonly string[] CatalogEvents = ["provider.updated", "model.updated", "agent.updated", "command.updated"];

    /// <summary>The catalog events V2 sends for a folder once it has read its config.</summary>
    private static IEnumerable<OpenCode2Event> LocationLoaded(string directory)
        => CatalogEvents.Select(type => new OpenCode2Event
        {
            Id = $"evt_{type}",
            Type = type,
            Location = new OpenCode2EventLocation { Directory = directory },
            Data = JsonDocument.Parse("{}").RootElement.Clone(),
        });

    private static OpenCode2Event CatalogEvent(string type, string? directory) => new()
    {
        Id = $"evt_{type}",
        Type = type,
        Location = directory is null ? null : new OpenCode2EventLocation { Directory = directory },
        Data = JsonDocument.Parse("{}").RootElement.Clone(),
    };

    private static OpenCode2Event LocationShutDown(string directory) => new()
    {
        Id = "evt_shutdown",
        Type = "location.shutdown",
        Location = new OpenCode2EventLocation { Directory = directory },
        Data = JsonDocument.Parse("{}").RootElement.Clone(),
    };

    /// <summary>A server whose V2 loads a folder when asked to, and then says so in its catalog events.</summary>
    private static OpenCode2Server LoadingServer(StubHandler api)
    {
        var server = Server(api);
        api.OnRequest = request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/location")
                _ = Task.Run(() => { foreach (var evt in LocationLoaded(Folder)) server.Route(evt); });
        };
        return server;
    }

    /// <summary>V2 taking a session's prompts and switches, and listing the folder's agents and default model.</summary>
    private static StubHandler Accepting() => new(request => request.RequestUri!.AbsolutePath switch
    {
        var path when path.EndsWith("/prompt", StringComparison.Ordinal)
            => Json("""{"data":{"id":"msg_1","sessionID":"ses_1","time":{"created":1},"type":"user","payload":{"text":"hi"},"delivery":"steer"}}"""),
        "/api/agent" => Json(AgentsJson),
        "/api/model/default" => Json(DefaultModelJson),
        _ => new HttpResponseMessage(HttpStatusCode.NoContent),
    });

    private const string DefaultModelJson
        = """{"location":{"directory":"/work/rocket"},"data":{"id":"fake-model","modelID":"fake-model","providerID":"fakellm","name":"Fake","variants":[]}}""";

    private static JsonElement Body(StubHandler api, int index) => JsonDocument.Parse(api.Posts()[index].Body!).RootElement;

    /// <summary>A server whose V2 takes a command it runs into the session's inbox as a user message, under <paramref name="messageId"/>.</summary>
    private static OpenCode2Server TakingCommandsIn(StubHandler api, string messageId)
    {
        var server = Server(api);
        api.OnRequest = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/command", StringComparison.Ordinal))
                server.Route(UserMessageTakenIn(messageId));
        };
        return server;
    }

    private static OpenCode2Event UserMessageTakenIn(string messageId) => Event("session.inbox.enqueued", $$"""
        {"inboxID":"{{messageId}}","sessionID":"{{Session}}","item":{"type":"user","payload":{"text":"Tidy up the code"},"delivery":"steer"} }
        """);

    private static OpenCode2Server Server(StubHandler api)
        => new("local-user", OpenCode2Fixtures.ClientServing("", api), "token", process: null, NullLogger.Instance);

    /// <summary>A server whose event client answers <paramref name="api"/> too: generate runs on it, having no timeout.</summary>
    private static OpenCode2Server OpenCode2EventlessServer(StubHandler api)
        => new(
            "local-user",
            new OpenCode2HttpClient(
                new HttpClient(api) { BaseAddress = new Uri("http://127.0.0.1:1/") },
                new HttpClient(api) { BaseAddress = new Uri("http://127.0.0.1:1/") },
                NullLogger<OpenCode2HttpClient>.Instance),
            "token",
            process: null,
            NullLogger.Instance);

    /// <summary>A session in <see cref="Folder"/>, which its server has loaded.</summary>
    private static OpenCode2HarnessSession NewSession(OpenCode2Server server, OpenCode2SessionInfo? info = null)
        => new(
            "opencode2-test",
            info ?? new OpenCode2SessionInfo { Id = Session },
            new OpenCode2SessionContext("fleet-session-1", "local-user", Folder, null, null),
            server.WithFolderLoaded(Folder),
            _ => Task.FromResult(server),
            analytics: null,
            NullLogger.Instance);

    private static OpenCode2Event Event(string type, string data) => new()
    {
        Id = "evt_1",
        Created = 1_789_804_433_751,
        Type = type,
        Data = JsonDocument.Parse(data).RootElement.Clone(),
    };

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };
}
