using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Infrastructure.Harnesses.OpenCode2;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.OpenCode2;

/// <summary>
/// A V2 that stops answering while a prompt is on its way. Only the prompt's own request timing out leaves it
/// unconfirmed (V2 still takes a prompt whose request the client gave up on); a step before it timing out means the
/// prompt never went, so the send fails and the user gets their text back, rather than seeing it vanish on a refresh.
/// </summary>
public sealed class OpenCode2PromptTimeoutTests
{
    private const string Session = "ses_f4757bafdffeumBBeC3TnOloNn";
    private const string Folder = "/work/rocket";

    [Fact]
    public async Task A_V2_that_stalls_before_the_prompt_goes_fails_the_send_and_is_never_sent_the_prompt()
    {
        // The session names no model, so Fleet reads the folder's default first; V2 doesn't answer that.
        var api = new StallingHandler(path => path == "/api/model/default");
        await using var server = Server(api);
        await using var session = NewSession(server);

        var thrown = await Should.ThrowAsync<Exception>(() => session.SendPromptAsync(
            "hello", new PromptOptions { MessageId = "msg_fleet" }, CancellationToken.None));

        thrown.ShouldNotBeOfType<PromptUnconfirmedException>();
        api.Paths.ShouldNotContain($"/api/session/{Session}/prompt");
    }

    [Fact]
    public async Task A_V2_that_stalls_on_the_prompt_itself_leaves_it_unconfirmed()
    {
        var api = new StallingHandler(path => path.EndsWith("/prompt", StringComparison.Ordinal));
        await using var server = Server(api);
        await using var session = NewSession(server, withModel: true);

        await Should.ThrowAsync<PromptUnconfirmedException>(() => session.SendPromptAsync(
            "hello", new PromptOptions { MessageId = "msg_fleet", ProviderId = "fakellm", ModelId = "fake-model" }, CancellationToken.None));

        api.Paths.ShouldContain($"/api/session/{Session}/prompt");
    }

    private static OpenCode2Server Server(HttpMessageHandler api)
        => new(
            "local-user",
            new OpenCode2HttpClient(
                // Fleet's request timeout, made short.
                new HttpClient(api) { BaseAddress = new Uri("http://127.0.0.1:1/"), Timeout = TimeSpan.FromMilliseconds(300) },
                // The event stream connects (and ends), so Fleet counts the server as listening.
                new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("", Encoding.UTF8, "text/event-stream"),
                })) { BaseAddress = new Uri("http://127.0.0.1:1/") },
                NullLogger<OpenCode2HttpClient>.Instance),
            "token",
            process: null,
            NullLogger.Instance);

    private static OpenCode2HarnessSession NewSession(OpenCode2Server server, bool withModel = false)
        => new(
            "opencode2-test",
            new OpenCode2SessionInfo
            {
                Id = Session,
                Model = withModel ? new OpenCode2ModelRef { Id = "fake-model", ProviderId = "fakellm", Variant = "default" } : null,
            },
            new OpenCode2SessionContext("fleet-session-1", "local-user", Folder, null, null),
            server.WithFolderLoaded(Folder),
            _ => Task.FromResult(server),
            analytics: null,
            NullLogger.Instance);

    /// <summary>Never answers a request whose path <paramref name="stalls"/>; takes everything else.</summary>
    private sealed class StallingHandler(Func<string, bool> stalls) : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly List<string> _paths = [];

        public IReadOnlyList<string> Paths
        {
            get
            {
                lock (_gate)
                    return [.. _paths];
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (_gate)
                _paths.Add(path);
            if (stalls(path))
                await Task.Delay(Timeout.Infinite, cancellationToken);

            return path switch
            {
                var p when p.EndsWith("/prompt", StringComparison.Ordinal) => Json("""{"data":{"id":"msg_fleet","type":"user"}}"""),
                "/api/agent" => Json("""{"data":[]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NoContent),
            };
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}
