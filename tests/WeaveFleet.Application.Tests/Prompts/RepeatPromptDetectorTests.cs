using Microsoft.Extensions.Time.Testing;
using WeaveFleet.Application.Prompts;

namespace WeaveFleet.Application.Tests.Prompts;

public sealed class RepeatPromptDetectorTests
{
    private const string Review = "Review my changes for bugs, then run the tests and fix what fails";
    private static readonly DateOnly Today = new(2026, 12, 7);

    [Fact]
    public void Analyze_BlanksTheParticulars_AndKeepsThemAsVariables()
    {
        var shape = RepeatPromptText.Analyze(
            "Look at https://example.com/x and src/app/main.ts, then fix #123 in notes.md and `npm test` before lunch")!;

        shape.Template.ShouldBe("Look at … and …, then fix … in … and … before lunch");
        shape.Variables.ShouldBe(["https://example.com/x", "src/app/main.ts", "#123", "notes.md", "`npm test`"]);
    }

    [Fact]
    public void Analyze_PromptsThatDifferOnlyInTheirParticulars_HaveTheSameShingles()
    {
        var a = RepeatPromptText.Analyze("Read src/a.ts and explain how the parser handles errors in detail please")!;
        var b = RepeatPromptText.Analyze("Read lib/b/c.py and explain how the parser handles errors in detail please")!;

        RepeatPromptText.Jaccard(a.Shingles, b.Shingles.ToList()).ShouldBe(1);
    }

    [Fact]
    public void Analyze_StripsCodeFencesAndTaggedBlocks()
    {
        var shape = RepeatPromptText.Analyze(
            "Explain what went wrong here and how we fix it today\n```\nError: boom at line 3\n```\n<terminal>npm ERR! code 1</terminal>")!;

        shape.Template.ShouldBe("Explain what went wrong here and how we fix it today\n…");
        shape.Variables.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("/review my changes for bugs then run the tests and fix them")]
    [InlineData("Fix the failing tests please")]
    [InlineData("   ")]
    public void Analyze_LeavesAloneSlashCommandsAndShortPrompts(string text)
        => RepeatPromptText.Analyze(text).ShouldBeNull();

    [Fact]
    public void Analyze_LeavesAloneAPromptOverTheLimit()
    {
        var text = string.Join(' ', Enumerable.Repeat("word", RepeatPromptText.MaxLength / 4));
        RepeatPromptText.Analyze(text).ShouldBeNull();
    }

    [Fact]
    public async Task Check_FindsAPromptSentInThreeSessionsOnTwoDays()
    {
        var index = new FakeIndex();
        index.Add("s1", Today.AddDays(-9), Review);
        index.Add("s2", Today.AddDays(-2), "review my changes for bugs, then run the tests and fix what fails!");

        var match = await Detector(index).CheckAsync("s3", Review, CancellationToken.None);

        match.ShouldNotBeNull();
        match.Sessions.ShouldBe(2);
        match.Since.ShouldBe(Today.AddDays(-9));
        match.Text.ShouldBe(Review);
        index.CaughtUp.ShouldBeTrue();
    }

    [Fact]
    public async Task Check_NeedsThreeDistinctSessions_ThisOneIncluded()
    {
        var index = new FakeIndex();
        index.Add("s1", Today.AddDays(-3), Review);
        index.Add("s1", Today.AddDays(-1), Review);
        index.Add("s3", Today, Review);

        (await Detector(index).CheckAsync("s3", Review, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Check_NeedsTwoDistinctDays()
    {
        var index = new FakeIndex();
        index.Add("s1", Today, Review);
        index.Add("s2", Today, Review);

        (await Detector(index).CheckAsync("s3", Review, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Check_IgnoresPromptsBelowTheSimilarity()
    {
        var index = new FakeIndex();
        index.Add("s1", Today.AddDays(-4), "Review my changes for bugs and then write a short summary for the release notes");
        index.Add("s2", Today.AddDays(-2), "Run the tests and fix what fails, then open a pull request with a summary");

        (await Detector(index).CheckAsync("s3", Review, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task Check_SaysNothingAboutAMutedPrompt()
    {
        var index = new FakeIndex();
        index.Add("s1", Today.AddDays(-9), Review);
        index.Add("s2", Today.AddDays(-2), Review);
        var detector = Detector(index);

        (await detector.MuteAsync(Review + " please", CancellationToken.None)).ShouldBeTrue();

        (await detector.CheckAsync("s3", Review, CancellationToken.None)).ShouldBeNull();
        index.Muted.ShouldHaveSingleItem().ShouldAllBe(hash => hash != 0);
    }

    [Fact]
    public async Task Check_SaysNothingAboutASlashCommand()
    {
        var index = new FakeIndex();
        index.Add("s1", Today.AddDays(-9), Review);
        index.Add("s2", Today.AddDays(-2), Review);

        (await Detector(index).CheckAsync("s3", "/" + Review, CancellationToken.None)).ShouldBeNull();
        index.CaughtUp.ShouldBeFalse();
    }

    private static RepeatPromptDetector Detector(FakeIndex index)
        => new(index, new FakeTimeProvider(new DateTimeOffset(Today, new TimeOnly(10, 0), TimeSpan.Zero)) { });

    private sealed class FakeIndex : IRepeatPromptIndex
    {
        private readonly List<(string SessionId, DateOnly Day, IReadOnlySet<long> Shingles)> _prompts = [];

        public List<IReadOnlyList<long>> Muted { get; } = [];

        public bool CaughtUp { get; private set; }

        public void Add(string sessionId, DateOnly day, string text)
            => _prompts.Add((sessionId, day, RepeatPromptText.Analyze(text)!.Shingles));

        public Task CatchUpAsync(CancellationToken cancellationToken)
        {
            CaughtUp = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RepeatPromptHit>> FindSharingAsync(IReadOnlySet<long> shingles, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RepeatPromptHit>>([.. _prompts
                .Select(p => new RepeatPromptHit(p.SessionId, p.Day, p.Shingles.Count, p.Shingles.Count(shingles.Contains)))
                .Where(hit => hit.Shared > 0)]);

        public Task<IReadOnlyList<IReadOnlyList<long>>> ListMutedAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<IReadOnlyList<long>>>(Muted);

        public Task MuteAsync(IReadOnlySet<long> shingles, CancellationToken cancellationToken)
        {
            Muted.Add([.. shingles]);
            return Task.CompletedTask;
        }
    }
}
