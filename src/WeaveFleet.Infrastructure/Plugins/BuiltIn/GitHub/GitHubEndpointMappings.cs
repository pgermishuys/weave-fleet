using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Application.Plugins;
using WeaveFleet.Application.Users;
using WeaveFleet.Infrastructure.GitHub;

namespace WeaveFleet.Infrastructure.Plugins.BuiltIn.GitHub;

internal static class GitHubEndpointMappings
{
    [RequiresUnreferencedCode("Plugin endpoint delegates are registered at runtime via reflection-based ASP.NET Core route building; all parameter types are concrete and preserved at runtime.")]
    [RequiresDynamicCode("Plugin endpoint delegates are registered at runtime via reflection-based ASP.NET Core route building; all parameter types are concrete and preserved at runtime.")]
    public static void MapAuthEndpoints(IEndpointRouteBuilder builder)
    {
        var group = builder.MapGroup("/api/integrations/github/auth").WithTags("GitHub");

        group.MapPost("/device-code", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var ct = httpContext.RequestAborted;
            var response = await gitHubService.InitiateDeviceFlowAsync(ct).ConfigureAwait(false);
            IResult result = response is null
                ? Results.Problem("Failed to initiate GitHub device flow.")
                : Results.Ok(new GitHubDeviceCodeApiResponse(
                    response.DeviceCode,
                    response.UserCode,
                    response.VerificationUri,
                    response.ExpiresIn,
                    response.Interval));
            await result.ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubInitiateDeviceFlow");

        group.MapPost("/poll", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;
            var request = await httpContext.Request.ReadFromJsonAsync<GitHubPollRequest>(ct).ConfigureAwait(false);

            IResult result;
            if (request is null || string.IsNullOrWhiteSpace(request.DeviceCode))
            {
                result = Results.BadRequest(new GitHubEndpointError("deviceCode is required."));
            }
            else
            {
                var poll = await gitHubService.PollForTokenAsync(userContext.UserId, request.DeviceCode, ct).ConfigureAwait(false);
                result = Results.Ok(new GitHubPollApiResponse(
                    poll.Status switch
                    {
                        DeviceFlowPollStatus.Pending => "pending",
                        DeviceFlowPollStatus.Complete => "complete",
                        DeviceFlowPollStatus.Expired => "expired",
                        DeviceFlowPollStatus.Denied => "denied",
                        DeviceFlowPollStatus.Error => "error",
                        _ => throw new InvalidOperationException($"Unsupported device flow poll status '{poll.Status}'."),
                    },
                    poll.Interval,
                    poll.Message));
            }

            await result.ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubPollForToken");

        group.MapPost("/token", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;
            var request = await httpContext.Request.ReadFromJsonAsync<GitHubConnectWithTokenRequest>(ct).ConfigureAwait(false);

            IResult result;
            if (request is null || string.IsNullOrWhiteSpace(request.Token))
                result = Results.BadRequest(new GitHubEndpointError("token is required."));
            else if (!await gitHubService.ConnectWithTokenAsync(userContext.UserId, request.Token, ct).ConfigureAwait(false))
                result = Results.BadRequest(new GitHubEndpointError("Failed to validate GitHub token."));
            else
                result = Results.NoContent();

            await result.ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubConnectWithToken");

        group.MapDelete("/", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;
            await gitHubService.DisconnectAsync(userContext.UserId, ct).ConfigureAwait(false);
            await Results.NoContent().ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubDisconnect");

        group.MapGet("/status", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;
            var connected = await gitHubService.IsConnectedAsync(userContext.UserId, ct).ConfigureAwait(false);
            await Results.Ok(new GitHubConnectionStatusApiResponse(connected)).ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubConnectionStatus");
    }

    [RequiresUnreferencedCode("Plugin endpoint delegates are registered at runtime via reflection-based ASP.NET Core route building; all parameter types are concrete and preserved at runtime.")]
    [RequiresDynamicCode("Plugin endpoint delegates are registered at runtime via reflection-based ASP.NET Core route building; all parameter types are concrete and preserved at runtime.")]
    public static void MapDataEndpoints(IEndpointRouteBuilder builder)
    {
        var group = builder.MapGroup("/api/integrations/github").WithTags("GitHub");

        group.MapGet("/repos", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var page = GetQueryInt(httpContext, "page");
            var perPage = GetQueryInt(httpContext, "perPage") ?? 100;
            var sort = GetQueryString(httpContext, "sort") ?? "updated";

            var query = BuildQuery(
                ("page", page?.ToString(CultureInfo.InvariantCulture)),
                ("per_page", perPage.ToString(CultureInfo.InvariantCulture)),
                ("sort", sort));
            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"user/repos{query}", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubListRepos");

        group.MapGet("/repos/{owner}/{repo}/issues", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var state = GetQueryString(httpContext, "state") ?? "open";
            var labels = GetQueryString(httpContext, "labels");
            var page = GetQueryInt(httpContext, "page");
            var perPage = GetQueryInt(httpContext, "perPage") ?? 30;

            var query = BuildQuery(("state", state), ("labels", labels), ("page", page?.ToString(CultureInfo.InvariantCulture)), ("per_page", perPage.ToString(CultureInfo.InvariantCulture)));
            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"repos/{owner}/{repo}/issues{query}", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubListIssues");

        group.MapGet("/repos/{owner}/{repo}/issues/search", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var q = GetQueryString(httpContext, "q");

            var query = BuildQuery(("q", q is null ? $"repo:{owner}/{repo}" : $"repo:{owner}/{repo} {q}"), ("type", "issue"));
            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"search/issues{query}", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubSearchIssues");

        group.MapGet("/repos/{owner}/{repo}/issues/{number:int}", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var number = GetRouteInt(httpContext, "number");

            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"repos/{owner}/{repo}/issues/{number}", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubGetIssue");

        group.MapGet("/repos/{owner}/{repo}/issues/{number:int}/comments", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var number = GetRouteInt(httpContext, "number");

            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"repos/{owner}/{repo}/issues/{number}/comments", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubListIssueComments");

        group.MapGet("/repos/{owner}/{repo}/labels", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");

            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"repos/{owner}/{repo}/labels?per_page=100", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubListLabels");

        group.MapGet("/repos/{owner}/{repo}/milestones", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");

            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"repos/{owner}/{repo}/milestones?state=open&per_page=100", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubListMilestones");

        group.MapGet("/repos/{owner}/{repo}/assignees", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");

            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"repos/{owner}/{repo}/assignees?per_page=100", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubListAssignees");

        group.MapGet("/repos/{owner}/{repo}/pulls", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var state = GetQueryString(httpContext, "state") ?? "open";
            var page = GetQueryInt(httpContext, "page");
            var perPage = GetQueryInt(httpContext, "perPage") ?? 30;

            var query = BuildQuery(("state", state), ("page", page?.ToString(CultureInfo.InvariantCulture)), ("per_page", perPage.ToString(CultureInfo.InvariantCulture)));
            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"repos/{owner}/{repo}/pulls{query}", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubListPRs");

        group.MapGet("/repos/{owner}/{repo}/pulls/{number:int}", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var number = GetRouteInt(httpContext, "number");

            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"repos/{owner}/{repo}/pulls/{number}", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubGetPR");

        group.MapGet("/repos/{owner}/{repo}/pulls/{number:int}/comments", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var number = GetRouteInt(httpContext, "number");

            await ProxyAsync(httpContext, gitHubService, proxy, userContext.UserId, $"repos/{owner}/{repo}/pulls/{number}/comments", ct: ct).ConfigureAwait(false);
        })
        .WithName("GitHubListPRComments");

        group.MapGet("/repos/{owner}/{repo}/pulls/{number:int}/status", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var number = GetRouteInt(httpContext, "number");

            var token = await gitHubService.GetTokenAsync(userContext.UserId, ct).ConfigureAwait(false);
            if (token is null)
            {
                await Results.Unauthorized().ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var pullRequest = await proxy.FetchAsync(token, $"repos/{owner}/{repo}/pulls/{number}", ct: ct).ConfigureAwait(false);
            if (pullRequest is null)
            {
                await Results.NotFound(new GitHubEndpointError("PR not found.")).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var sha = pullRequest["head"]?["sha"]?.GetValue<string>();
            if (sha is null)
            {
                await Results.NotFound(new GitHubEndpointError("PR head SHA not found.")).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var checkRunsNode = await proxy.FetchAsync(token, CheckRunsPath(owner, repo, sha), ct: ct).ConfigureAwait(false);
            var statusNode = await proxy.FetchAsync(token, CommitStatusPath(owner, repo, sha), ct: ct).ConfigureAwait(false);
            var ciStatusResponse = BuildCiStatusResponse(sha, checkRunsNode, statusNode);
            await Results.Ok(ciStatusResponse).ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubGetPRStatus");

        group.MapGet("/repos/{owner}/{repo}/pulls/{number:int}/review-threads", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var number = GetRouteInt(httpContext, "number");

            var token = await gitHubService.GetTokenAsync(userContext.UserId, ct).ConfigureAwait(false);
            if (token is null)
            {
                await Results.Unauthorized().ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var variables = new JsonObject
            {
                ["owner"] = JsonValue.Create(owner),
                ["repo"] = JsonValue.Create(repo),
                ["number"] = JsonValue.Create(number),
            };

            var graphqlResponse = await proxy.PostGraphQLAsync(token, ReviewThreadsQuery, variables, ct).ConfigureAwait(false);
            var response = BuildReviewThreadsResponse(graphqlResponse);
            await Results.Ok(response).ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubGetPRReviewThreads");

        group.MapPost("/repos/{owner}/{repo}/pulls/{number:int}/comments/{commentId:int}/replies", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var number = GetRouteInt(httpContext, "number");
            var commentId = GetRouteInt(httpContext, "commentId");

            var request = await httpContext.Request.ReadFromJsonAsync<GitHubReplyToCommentRequest>(ct).ConfigureAwait(false);
            if (request is null || string.IsNullOrWhiteSpace(request.Body))
            {
                await Results.BadRequest(new GitHubEndpointError("body is required.")).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var token = await gitHubService.GetTokenAsync(userContext.UserId, ct).ConfigureAwait(false);
            if (token is null)
            {
                await Results.Unauthorized().ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var body = new JsonObject
            {
                ["body"] = JsonValue.Create(request.Body),
                ["in_reply_to"] = JsonValue.Create(commentId),
            };

            var result = await proxy.FetchAsync(token, $"repos/{owner}/{repo}/pulls/{number}/comments", method: "POST", body: (JsonNode)body, ct: ct).ConfigureAwait(false);
            if (result is null)
            {
                await Results.Problem("Failed to post reply to GitHub.").ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            await Results.Ok(result).ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubReplyToComment");

        group.MapPost("/repos/{owner}/{repo}/pulls/{number:int}/threads/{threadNodeId}/resolve", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var threadNodeId = GetRouteString(httpContext, "threadNodeId");
            if (string.IsNullOrWhiteSpace(threadNodeId))
            {
                await Results.BadRequest(new GitHubEndpointError("threadNodeId is required.")).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var token = await gitHubService.GetTokenAsync(userContext.UserId, ct).ConfigureAwait(false);
            if (token is null)
            {
                await Results.Unauthorized().ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var variables = new JsonObject
            {
                ["threadId"] = JsonValue.Create(threadNodeId),
            };

            var result = await proxy.PostGraphQLAsync(token, ResolveThreadMutation, variables, ct).ConfigureAwait(false);
            var isResolved = result?["data"]?["resolveReviewThread"]?["thread"]?["isResolved"]?.GetValue<bool>() ?? false;

            if (isResolved)
            {
                await Results.Ok(new { resolved = true }).ExecuteAsync(httpContext).ConfigureAwait(false);
            }
            else
            {
                await Results.Problem("Failed to resolve review thread.").ExecuteAsync(httpContext).ConfigureAwait(false);
            }
        })
        .WithName("GitHubResolveThread");

        group.MapGet("/repos/{owner}/{repo}/actions/jobs/{jobId:long}/logs", async (HttpContext httpContext) =>
        {
            var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
            var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var jobId = GetRouteInt64(httpContext, "jobId");

            var token = await gitHubService.GetTokenAsync(userContext.UserId, ct).ConfigureAwait(false);
            if (token is null)
            {
                await Results.Unauthorized().ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var logs = await proxy.FetchTextAsync(token, $"repos/{owner}/{repo}/actions/jobs/{jobId}/logs", ct).ConfigureAwait(false);
            if (logs is null)
            {
                await Results.NotFound(new GitHubEndpointError("Job logs not found.")).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            httpContext.Response.ContentType = "text/plain";
            await httpContext.Response.WriteAsync(logs, ct).ConfigureAwait(false);
        })
        .WithName("GitHubGetJobLogs");

        // GET /search?q=…&after=…&first=… — pull requests and issues from GitHub search, with checks and reviews.
        group.MapGet("/search", async (HttpContext httpContext) =>
        {
            var q = GetQueryString(httpContext, "q");
            if (string.IsNullOrWhiteSpace(q))
            {
                await Results.BadRequest(new GitHubEndpointError("q is required.")).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var variables = new JsonObject
            {
                ["q"] = q,
                ["first"] = Math.Clamp(GetQueryInt(httpContext, "first") ?? 30, 1, 50),
                ["after"] = GetQueryString(httpContext, "after"),
            };

            var response = await PostGraphQLAsync(httpContext, GitHubItems.SearchQuery, variables).ConfigureAwait(false);
            if (response is not null)
                await Results.Ok(GitHubItems.ParseSearch(response)).ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubSearchItems");

        // GET /work — the GitHub home: review requests, the user's pull requests and assigned issues, in the
        // repositories they follow (all of theirs when they follow none), plus open counts per followed repository.
        group.MapGet("/work", async (HttpContext httpContext) =>
        {
            var store = httpContext.RequestServices.GetRequiredService<IPluginStateStore>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var config = await store.GetStateAsync("github_bookmarks", userContext.UserId, httpContext.RequestAborted).ConfigureAwait(false);
            var followed = ToBookmarkedRepos(config?["repos"] as JsonArray)
                .Where(r => r.Owner.Length > 0 && r.Name.Length > 0)
                .ToArray();

            var scope = string.Join(' ', followed.Select(r => $"repo:{r.FullName}"));
            var variables = new JsonObject
            {
                ["review"] = $"is:open is:pr archived:false review-requested:@me {scope}".Trim(),
                ["authored"] = $"is:open is:pr archived:false author:@me {scope}".Trim(),
                ["assigned"] = $"is:open archived:false assignee:@me {scope}".Trim(),
            };

            var response = await PostGraphQLAsync(httpContext, GitHubItems.WorkQuery, variables).ConfigureAwait(false);
            if (response is null)
                return;

            IReadOnlyList<GitHubRepoCounts> counts = [];
            if (followed.Length > 0)
            {
                var (countsQuery, countsVariables) = GitHubItems.BuildRepoCountsQuery(followed.Select(r => (r.Owner, r.Name)).ToArray());
                var countsResponse = await PostGraphQLAsync(httpContext, countsQuery, countsVariables, writeErrors: false).ConfigureAwait(false);
                counts = GitHubItems.ParseRepoCounts(countsResponse);
            }

            await Results.Ok(GitHubItems.ParseWork(response, counts)).ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubWork");

        // GET /repos/{owner}/{repo}/items?numbers=12,34 — pull requests and issues picked by number.
        group.MapGet("/repos/{owner}/{repo}/items", async (HttpContext httpContext) =>
        {
            var numbers = (GetQueryString(httpContext, "numbers") ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(n => int.TryParse(n, CultureInfo.InvariantCulture, out var number) ? number : 0)
                .Where(n => n > 0)
                .Distinct()
                .Take(50)
                .ToArray();

            if (numbers.Length == 0)
            {
                await Results.Ok(Array.Empty<GitHubItemSummary>()).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var (query, variables) = GitHubItems.BuildNumbersQuery(GetRouteString(httpContext, "owner"), GetRouteString(httpContext, "repo"), numbers);
            // A number GitHub doesn't know comes back as an error beside the rest; the rest still show.
            var response = await PostGraphQLAsync(httpContext, query, variables, requireData: false).ConfigureAwait(false);
            if (response is not null)
                await Results.Ok(GitHubItems.ParseNumbers(response, numbers.Length)).ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubItemsByNumber");

        // GET /repos/{owner}/{repo}/items/{number} — a pull request or issue page: body, checks, timeline.
        group.MapGet("/repos/{owner}/{repo}/items/{number:int}", async (HttpContext httpContext) =>
        {
            var variables = new JsonObject
            {
                ["owner"] = GetRouteString(httpContext, "owner"),
                ["repo"] = GetRouteString(httpContext, "repo"),
                ["number"] = GetRouteInt(httpContext, "number"),
            };

            var response = await PostGraphQLAsync(httpContext, GitHubItems.DetailQuery, variables, requireData: false).ConfigureAwait(false);
            if (response is null)
                return;

            var detail = GitHubItems.ParseDetail(response);
            IResult result = detail is null
                ? Results.NotFound(new GitHubEndpointError(GitHubItems.ErrorMessage(response) ?? "GitHub couldn't find this pull request or issue."))
                : Results.Ok(detail);
            await result.ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubItemDetail");

        group.MapGet("/bookmarks", async (HttpContext httpContext) =>
        {
            var store = httpContext.RequestServices.GetRequiredService<IPluginStateStore>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var config = await store.GetStateAsync("github_bookmarks", userContext.UserId, ct).ConfigureAwait(false);
            var bookmarks = ToBookmarkedRepos(config?["repos"] as JsonArray);
            await Results.Ok(bookmarks).ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubGetBookmarks");

        group.MapPut("/bookmarks", async (HttpContext httpContext) =>
        {
            var store = httpContext.RequestServices.GetRequiredService<IPluginStateStore>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;
            var request = await httpContext.Request.ReadFromJsonAsync<GitHubBookmarkSyncRequest>(ct).ConfigureAwait(false);

            if (request is null)
            {
                await Results.BadRequest(new GitHubEndpointError("Invalid request body.")).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var repos = new JsonArray();
            foreach (var bookmark in request.Bookmarks)
            {
                repos.Add((JsonNode)bookmark.FullName);
            }

            var config = new JsonObject
            {
                ["repos"] = repos,
            };

            await store.SetStateAsync("github_bookmarks", userContext.UserId, config, ct).ConfigureAwait(false);
            await Results.NoContent().ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubSyncBookmarks");

        group.MapPost("/bookmarks", async (HttpContext httpContext) =>
        {
            var store = httpContext.RequestServices.GetRequiredService<IPluginStateStore>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;
            var request = await httpContext.Request.ReadFromJsonAsync<GitHubBookmarkRequest>(ct).ConfigureAwait(false);

            if (request is null)
            {
                await Results.BadRequest(new GitHubEndpointError("Invalid request body.")).ExecuteAsync(httpContext).ConfigureAwait(false);
                return;
            }

            var config = await store.GetStateAsync("github_bookmarks", userContext.UserId, ct).ConfigureAwait(false) ?? [];
            var repos = config["repos"] as JsonArray ?? new JsonArray();
            var exists = repos.Any(repo => repo?.GetValue<string>() == request.Repo);
            if (!exists)
                repos.Add((JsonNode)request.Repo);

            config["repos"] = repos;
            await store.SetStateAsync("github_bookmarks", userContext.UserId, config, ct).ConfigureAwait(false);
            await Results.NoContent().ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubAddBookmark");

        group.MapDelete("/bookmarks/{owner}/{repo}", async (HttpContext httpContext) =>
        {
            var store = httpContext.RequestServices.GetRequiredService<IPluginStateStore>();
            var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
            var ct = httpContext.RequestAborted;

            var owner = GetRouteString(httpContext, "owner");
            var repo = GetRouteString(httpContext, "repo");
            var fullName = $"{owner}/{repo}";

            var config = await store.GetStateAsync("github_bookmarks", userContext.UserId, ct).ConfigureAwait(false);
            if (config is not null)
            {
                var repos = config["repos"] as JsonArray;
                if (repos is not null)
                {
                    var item = repos.FirstOrDefault(entry => entry?.GetValue<string>() == fullName);
                    if (item is not null)
                        repos.Remove(item);

                    config["repos"] = repos;
                    await store.SetStateAsync("github_bookmarks", userContext.UserId, config, ct).ConfigureAwait(false);
                }
            }

            await Results.NoContent().ExecuteAsync(httpContext).ConfigureAwait(false);
        })
        .WithName("GitHubRemoveBookmark");
    }

    private static string GetRouteString(HttpContext httpContext, string key)
        => httpContext.Request.RouteValues[key]?.ToString() ?? string.Empty;

    private static int GetRouteInt(HttpContext httpContext, string key)
        => int.TryParse(httpContext.Request.RouteValues[key]?.ToString(), CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static long GetRouteInt64(HttpContext httpContext, string key)
        => long.TryParse(httpContext.Request.RouteValues[key]?.ToString(), CultureInfo.InvariantCulture, out var value) ? value : 0L;

    private static string? GetQueryString(HttpContext httpContext, string key)
        => httpContext.Request.Query.TryGetValue(key, out var values) ? (string?)values : null;

    private static int? GetQueryInt(HttpContext httpContext, string key)
        => httpContext.Request.Query.TryGetValue(key, out var values) && int.TryParse((string?)values, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static async Task ProxyAsync(
        HttpContext httpContext,
        GitHubService gitHubService,
        GitHubApiProxy proxy,
        string userId,
        string path,
        string method = "GET",
        JsonNode? body = null,
        CancellationToken ct = default)
    {
        var token = await gitHubService.GetTokenAsync(userId, ct).ConfigureAwait(false);
        if (token is null)
        {
            await Results.Unauthorized().ExecuteAsync(httpContext).ConfigureAwait(false);
            return;
        }

        var result = await proxy.FetchAsync(token, path, method, body, ct).ConfigureAwait(false);
        IResult response = result is null
            ? Results.Problem("GitHub API request failed.")
            : Results.Ok(result);
        await response.ExecuteAsync(httpContext).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a GraphQL request with the user's token. When it fails, writes the response (401 without a token,
    /// 502 with GitHub's message) and returns null. With <paramref name="requireData"/> off, a response with
    /// some data and some errors counts as an answer.
    /// </summary>
    [RequiresUnreferencedCode("Writes a GitHubEndpointError, a concrete type preserved at runtime, like the endpoint delegates.")]
    [RequiresDynamicCode("Writes a GitHubEndpointError, a concrete type preserved at runtime, like the endpoint delegates.")]
    private static async Task<JsonNode?> PostGraphQLAsync(
        HttpContext httpContext,
        string query,
        JsonObject variables,
        bool requireData = true,
        bool writeErrors = true)
    {
        var gitHubService = httpContext.RequestServices.GetRequiredService<GitHubService>();
        var proxy = httpContext.RequestServices.GetRequiredService<GitHubApiProxy>();
        var userContext = httpContext.RequestServices.GetRequiredService<IUserContext>();
        var ct = httpContext.RequestAborted;

        var token = await gitHubService.GetTokenAsync(userContext.UserId, ct).ConfigureAwait(false);
        if (token is null)
        {
            if (writeErrors)
                await Results.Unauthorized().ExecuteAsync(httpContext).ConfigureAwait(false);
            return null;
        }

        var response = await proxy.PostGraphQLAsync(token, query, variables, ct).ConfigureAwait(false);
        var hasData = response?["data"] is JsonObject;
        var failed = response is null || !hasData || (requireData && response["errors"] is JsonArray { Count: > 0 });
        if (!failed)
            return response;

        if (writeErrors)
        {
            var message = GitHubItems.ErrorMessage(response) ?? "GitHub didn't answer.";
            await Results.Json(new GitHubEndpointError(message), statusCode: StatusCodes.Status502BadGateway).ExecuteAsync(httpContext).ConfigureAwait(false);
        }

        return null;
    }

    // GitHub answers 30 check runs a page unless asked for more (100 is its maximum).
    internal static string CheckRunsPath(string owner, string repo, string sha) =>
        $"repos/{owner}/{repo}/commits/{sha}/check-runs?per_page=100";

    // Legacy commit statuses (an external CI that posts a status, not a check run) live here.
    internal static string CommitStatusPath(string owner, string repo, string sha) =>
        $"repos/{owner}/{repo}/commits/{sha}/status?per_page=100";

    internal static GitHubCiStatusResponse BuildCiStatusResponse(string headSha, JsonNode? checkRunsNode, JsonNode? statusNode = null)
    {
        var checkRunsArray = checkRunsNode?["check_runs"] as JsonArray ?? [];

        var checkRuns = checkRunsArray
            .OfType<JsonObject>()
            .Select(cr => new GitHubCheckRunDto(
                cr["id"]?.GetValue<long>() ?? 0,
                cr["name"]?.GetValue<string>() ?? string.Empty,
                cr["status"]?.GetValue<string>() ?? string.Empty,
                cr["conclusion"]?.GetValue<string?>(),
                cr["html_url"]?.GetValue<string>() ?? string.Empty,
                cr["app"]?["slug"]?.GetValue<string?>() ?? cr["app"]?["name"]?.GetValue<string?>(),
                cr["started_at"]?.GetValue<string?>(),
                cr["completed_at"]?.GetValue<string?>()))
            .Concat((statusNode?["statuses"] as JsonArray ?? []).OfType<JsonObject>().Select(StatusToCheckRun))
            .ToArray();

        var ciStatus = ComputeAggregateCiStatus(checkRuns);
        return new GitHubCiStatusResponse(headSha, ciStatus, checkRuns);
    }

    /// <summary>A legacy commit status read as a check run: pending is running; error and failure are failures.</summary>
    private static GitHubCheckRunDto StatusToCheckRun(JsonObject status)
    {
        var state = status["state"]?.GetValue<string>() ?? string.Empty;
        var pending = string.Equals(state, "pending", StringComparison.OrdinalIgnoreCase);
        var conclusion = state.ToUpperInvariant() switch
        {
            "SUCCESS" => "success",
            "FAILURE" or "ERROR" => "failure",
            _ => null,
        };

        return new GitHubCheckRunDto(
            0,
            status["context"]?.GetValue<string>() ?? string.Empty,
            pending ? "in_progress" : "completed",
            conclusion,
            status["target_url"]?.GetValue<string?>() ?? string.Empty,
            null,
            status["created_at"]?.GetValue<string?>(),
            pending ? null : status["updated_at"]?.GetValue<string?>());
    }

    private static string ComputeAggregateCiStatus(GitHubCheckRunDto[] checkRuns)
    {
        if (checkRuns.Length == 0)
            return "none";

        if (checkRuns.Any(cr => string.Equals(cr.Conclusion, "failure", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(cr.Conclusion, "timed_out", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(cr.Conclusion, "startup_failure", StringComparison.OrdinalIgnoreCase)))
            return "failure";

        if (checkRuns.Any(cr => string.Equals(cr.Status, "in_progress", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(cr.Status, "queued", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(cr.Status, "waiting", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(cr.Status, "pending", StringComparison.OrdinalIgnoreCase)))
            return "pending";

        if (checkRuns.All(cr => string.Equals(cr.Conclusion, "success", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(cr.Conclusion, "skipped", StringComparison.OrdinalIgnoreCase)
                              || string.Equals(cr.Conclusion, "neutral", StringComparison.OrdinalIgnoreCase)))
            return "success";

        return "neutral";
    }

    internal const string ReviewThreadsQuery = """
        query($owner: String!, $repo: String!, $number: Int!) {
          repository(owner: $owner, name: $repo) {
            pullRequest(number: $number) {
              reviewDecision
              latestOpinionatedReviews(first: 20) { nodes { state author { login avatarUrl } } }
              reviewRequests(first: 20) { nodes { requestedReviewer { __typename ... on User { login avatarUrl } ... on Team { name } } } }
              reviewThreads(first: 100) {
                nodes {
                  id
                  isResolved
                  isOutdated
                  path
                  line
                  comments(first: 10) {
                    nodes {
                      id
                      databaseId
                      body
                      author { login }
                      createdAt
                      url
                      path
                      line
                    }
                  }
                }
              }
            }
          }
        }
        """;

    internal const string ResolveThreadMutation = """
        mutation($threadId: ID!) {
          resolveReviewThread(input: { threadId: $threadId }) {
            thread { id isResolved }
          }
        }
        """;

    internal static GitHubReviewThreadsResponse BuildReviewThreadsResponse(JsonNode? graphqlResponse)
    {
        var threads = graphqlResponse?["data"]?["repository"]?["pullRequest"]?["reviewThreads"]?["nodes"] as JsonArray;
        if (threads is null || threads.Count == 0)
            return new GitHubReviewThreadsResponse(0, []);

        var result = new List<GitHubReviewThreadDto>();
        var unresolvedCount = 0;

        foreach (var thread in threads.OfType<JsonObject>())
        {
            var isResolved = thread["isResolved"]?.GetValue<bool>() ?? false;
            var isOutdated = thread["isOutdated"]?.GetValue<bool>() ?? false;
            var threadNodeId = thread["id"]?.GetValue<string>() ?? string.Empty;
            var path = thread["path"]?.GetValue<string>() ?? string.Empty;
            var line = thread["line"] is JsonNode lineNode ? (int?)lineNode.GetValue<long>() : null;

            var commentsArray = thread["comments"]?["nodes"] as JsonArray ?? [];
            var comments = commentsArray
                .OfType<JsonObject>()
                .Select(c => new GitHubReviewCommentDto(
                    c["id"]?.GetValue<string>() ?? string.Empty,
                    (int)(c["databaseId"]?.GetValue<long>() ?? 0),
                    c["body"]?.GetValue<string>() ?? string.Empty,
                    c["author"]?["login"]?.GetValue<string>() ?? string.Empty,
                    c["createdAt"]?.GetValue<string>() ?? string.Empty,
                    c["url"]?.GetValue<string>() ?? string.Empty))
                .ToArray();

            if (!isResolved && !isOutdated)
                unresolvedCount++;

            result.Add(new GitHubReviewThreadDto(threadNodeId, isResolved, isOutdated, path, line, comments));
        }

        return new GitHubReviewThreadsResponse(unresolvedCount, result.ToArray());
    }

    private static string BuildQuery(params (string Key, string? Value)[] pairs)
    {
        var parts = pairs
            .Where(pair => pair.Value is not null)
            .Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value!)}");
        var queryString = string.Join("&", parts);
        return queryString.Length > 0 ? $"?{queryString}" : string.Empty;
    }

    private static GitHubBookmarkedRepoDto[] ToBookmarkedRepos(JsonArray? repos)
        => (repos ?? [])
            .Select(entry => entry?.GetValue<string>())
            .Where(fullName => !string.IsNullOrWhiteSpace(fullName))
            .Select(fullName =>
            {
                var parts = fullName!.Split('/', 2, StringSplitOptions.TrimEntries);
                var owner = parts.ElementAtOrDefault(0) ?? string.Empty;
                var name = parts.ElementAtOrDefault(1) ?? string.Empty;
                return new GitHubBookmarkedRepoDto(fullName, owner, name);
            })
            .ToArray();
}

// ── Named API request types (file-level so they are accessible from ApiJsonContext in the Api project) ─────

public sealed record GitHubBookmarkRequest(string Repo);
public sealed record GitHubBookmarkSyncRequest(IReadOnlyList<GitHubBookmarkedRepoDto> Bookmarks);
public sealed record GitHubBookmarkedRepoDto(string FullName, string Owner, string Name);
public sealed record GitHubConnectWithTokenRequest(string Token);
public sealed record GitHubPollRequest(string DeviceCode);

// ── Named API response types (file-level so they are accessible from ApiJsonContext in the Api project) ─────

/// <summary>Response from the GitHub device code initiation endpoint.</summary>
public sealed record GitHubDeviceCodeApiResponse(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    int ExpiresIn,
    int Interval);

/// <summary>Response from the GitHub device flow poll endpoint.</summary>
public sealed record GitHubPollApiResponse(string Status, int? Interval, string? Message);

/// <summary>Response from the GitHub connection status endpoint.</summary>
public sealed record GitHubConnectionStatusApiResponse(bool Connected);

/// <summary>Error response body for GitHub plugin endpoints.</summary>
public sealed record GitHubEndpointError(string Error);

/// <summary>Structured CI status response for a PR.</summary>
public sealed record GitHubCiStatusResponse(
    string HeadSha,
    string CiStatus,
    IReadOnlyList<GitHubCheckRunDto> CheckRuns);

/// <summary>A single check run within a CI status response.</summary>
public sealed record GitHubCheckRunDto(
    long Id,
    string Name,
    string Status,
    string? Conclusion,
    string HtmlUrl,
    string? WorkflowName,
    string? StartedAt,
    string? CompletedAt);

/// <summary>Structured review threads response for a PR.</summary>
public sealed record GitHubReviewThreadsResponse(
    int UnresolvedCount,
    IReadOnlyList<GitHubReviewThreadDto> Threads);

/// <summary>A single review thread within a PR.</summary>
public sealed record GitHubReviewThreadDto(
    string ThreadNodeId,
    bool IsResolved,
    bool IsOutdated,
    string Path,
    int? Line,
    IReadOnlyList<GitHubReviewCommentDto> Comments);

/// <summary>A single review comment within a thread.</summary>
public sealed record GitHubReviewCommentDto(
    string Id,
    int DatabaseId,
    string Body,
    string AuthorLogin,
    string CreatedAt,
    string Url);

/// <summary>Request body for replying to a review comment.</summary>
public sealed record GitHubReplyToCommentRequest(string Body);
