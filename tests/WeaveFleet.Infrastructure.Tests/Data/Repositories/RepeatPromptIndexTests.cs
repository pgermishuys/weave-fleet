using Microsoft.Extensions.Time.Testing;
using WeaveFleet.Application.Prompts;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Infrastructure.Data.Repositories;

namespace WeaveFleet.Infrastructure.Tests.Data.Repositories;

public sealed class RepeatPromptIndexTests
{
    private const string OwnerId = TestUserContext.DefaultUserId;
    private const string Review = "Review my changes for bugs, then run the tests and fix what fails";
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Check_ReadsFleetsOwnMessages_AndKeepsUpAsMoreAreSaved()
    {
        var (keeper, factory) = await TestDbHelper.CreateSharedDbAsync();
        using var _ = keeper;
        var sessions = await SeedSessionsAsync(factory, OwnerId, "s1", "s2", "s3", "s4");
        var messages = new MessageRepository(factory, new TestUserContext(OwnerId));
        var detector = Detector(factory, OwnerId);

        await messages.UpsertAsync(UserMessage("m1", sessions[0], Now.AddDays(-9), Review));
        await messages.UpsertAsync(Assistant("a1", sessions[0], Now.AddDays(-9)));
        (await detector.CheckAsync(sessions[2], Review, CancellationToken.None)).ShouldBeNull();

        // Saved after the first check: the next one catches up.
        await messages.UpsertAsync(UserMessage("m2", sessions[1], Now.AddDays(-2), "Review my changes for bugs, then run the tests in tests/api and fix what fails"));
        var match = await detector.CheckAsync(sessions[2], Review, CancellationToken.None);

        match.ShouldNotBeNull();
        match.Sessions.ShouldBe(2);
        match.Since.ShouldBe(DateOnly.FromDateTime(Now.AddDays(-9).UtcDateTime));

        // "Not this one".
        (await detector.MuteAsync(Review, CancellationToken.None)).ShouldBeTrue();
        (await detector.CheckAsync(sessions[3], Review, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Check_CountsOnlyTheCurrentUsersPrompts()
    {
        var (keeper, factory) = await TestDbHelper.CreateSharedDbAsync();
        using var _ = keeper;
        var mine = await SeedSessionsAsync(factory, OwnerId, "s1");
        var theirs = await SeedSessionsAsync(factory, "someone-else", "t1", "t2");
        await new MessageRepository(factory, new TestUserContext(OwnerId)).UpsertAsync(UserMessage("m1", mine[0], Now.AddDays(-5), Review));
        var theirMessages = new MessageRepository(factory, new TestUserContext("someone-else"));
        await theirMessages.UpsertAsync(UserMessage("m2", theirs[0], Now.AddDays(-4), Review));
        await theirMessages.UpsertAsync(UserMessage("m3", theirs[1], Now.AddDays(-3), Review));

        (await Detector(factory, OwnerId).CheckAsync("current", Review, CancellationToken.None)).ShouldBeNull();
        (await Detector(factory, "someone-else").CheckAsync("current", Review, CancellationToken.None)).ShouldNotBeNull();
    }

    [Fact]
    public void TextOf_JoinsTheTextParts_AndIgnoresTheRest()
    {
        RepeatPromptIndex.TextOf("""[{"type":"text","text":"one"},{"type":"file","url":"x"},{"type":"text","text":"two"}]""")
            .ShouldBe("one\ntwo");
        RepeatPromptIndex.TextOf("not json").ShouldBeNull();
    }

    private static RepeatPromptDetector Detector(WeaveFleet.Application.Data.IDbConnectionFactory factory, string userId)
    {
        var time = new FakeTimeProvider(Now);
        return new RepeatPromptDetector(new RepeatPromptIndex(factory, new TestUserContext(userId), time), time);
    }

    private static async Task<string[]> SeedSessionsAsync(WeaveFleet.Application.Data.IDbConnectionFactory factory, string userId, params string[] ids)
    {
        var seeded = new List<string>();
        foreach (var id in ids)
        {
            var (_, _, session) = await RepositoryOwnershipTestHelper.SeedOwnedSessionGraphAsync(
                factory, userId, sessionId: id, workspaceId: $"w-{id}", instanceId: $"i-{id}");
            seeded.Add(session.Id);
        }

        return [.. seeded];
    }

    private static PersistedMessage UserMessage(string id, string sessionId, DateTimeOffset at, string text) => new()
    {
        Id = id,
        SessionId = sessionId,
        Role = "user",
        PartsJson = System.Text.Json.JsonSerializer.Serialize(new[] { new { type = "text", text } }),
        Timestamp = at.ToString("O"),
        CreatedAt = at.ToString("O"),
    };

    private static PersistedMessage Assistant(string id, string sessionId, DateTimeOffset at) => new()
    {
        Id = id,
        SessionId = sessionId,
        Role = "assistant",
        PartsJson = """[{"type":"text","text":"Review my changes for bugs, then run the tests and fix what fails"}]""",
        Timestamp = at.ToString("O"),
        CreatedAt = at.ToString("O"),
    };
}
