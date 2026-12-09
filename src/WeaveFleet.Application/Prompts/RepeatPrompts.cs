namespace WeaveFleet.Application.Prompts;

/// <summary>An earlier prompt of the user's that shares shingles with the one being checked.</summary>
/// <param name="SessionId">The session it was sent in.</param>
/// <param name="Day">The local day it was sent.</param>
/// <param name="Total">How many shingles it has.</param>
/// <param name="Shared">How many of them the checked prompt has too.</param>
public sealed record RepeatPromptHit(string SessionId, DateOnly Day, int Total, int Shared);

/// <summary>
/// The user's earlier prompts as shingle hashes, one set per user message, built from Fleet's own messages table (so
/// it's the same for every harness), and the prompts they said not to suggest, as hashes only.
/// </summary>
public interface IRepeatPromptIndex
{
    /// <summary>Indexes the user messages saved since the last call: all of them the first time.</summary>
    Task CatchUpAsync(CancellationToken cancellationToken);

    /// <summary>The indexed prompts that share at least one of <paramref name="shingles"/>.</summary>
    Task<IReadOnlyList<RepeatPromptHit>> FindSharingAsync(IReadOnlySet<long> shingles, CancellationToken cancellationToken);

    /// <summary>The shingle sets of the prompts the user said "Not this one" to.</summary>
    Task<IReadOnlyList<IReadOnlyList<long>>> ListMutedAsync(CancellationToken cancellationToken);

    /// <summary>Remembers a prompt not to suggest, by its shingles; never its text.</summary>
    Task MuteAsync(IReadOnlySet<long> shingles, CancellationToken cancellationToken);
}

/// <summary>A prompt the user keeps sending.</summary>
/// <param name="Sessions">How many other sessions sent one like it.</param>
/// <param name="Since">The first day one of them was sent.</param>
/// <param name="Text">The prompt with its particulars shown as "…": what a starter made from it would say.</param>
/// <param name="Variables">The particulars <paramref name="Text"/> leaves out.</param>
public sealed record RepeatPromptMatch(int Sessions, DateOnly Since, string Text, IReadOnlyList<string> Variables);

/// <summary>
/// Says when a prompt just sent is one the user has sent before: like prompts from at least 3 sessions (this one
/// included) on at least 2 days. It only reads Fleet's messages; nothing goes to an agent and no model is asked.
/// </summary>
public sealed class RepeatPromptDetector(IRepeatPromptIndex index, TimeProvider time)
{
    /// <summary>Sessions with a like prompt, this one included.</summary>
    public const int MinSessions = 3;

    /// <summary>Local days with a like prompt, today included.</summary>
    public const int MinDays = 2;

    public async Task<RepeatPromptMatch?> CheckAsync(string sessionId, string text, CancellationToken cancellationToken)
    {
        if (RepeatPromptText.Analyze(text) is not { } shape)
            return null;

        var muted = await index.ListMutedAsync(cancellationToken);
        if (muted.Any(mute => RepeatPromptText.Jaccard(shape.Shingles, mute) >= RepeatPromptText.Similarity))
            return null;

        await index.CatchUpAsync(cancellationToken);
        var like = (await index.FindSharingAsync(shape.Shingles, cancellationToken))
            .Where(hit => RepeatPromptText.Jaccard(shape.Shingles.Count, hit.Total, hit.Shared) >= RepeatPromptText.Similarity)
            .ToList();

        // This prompt counts for its session and today whether or not it's saved yet.
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        var sessions = like.Select(hit => hit.SessionId).Append(sessionId).ToHashSet(StringComparer.Ordinal);
        var days = like.Select(hit => hit.Day).Append(today).ToHashSet();
        if (sessions.Count < MinSessions || days.Count < MinDays)
            return null;

        var others = like.Where(hit => hit.SessionId != sessionId).ToList();
        return new RepeatPromptMatch(sessions.Count - 1, others.Min(hit => hit.Day), shape.Template, shape.Variables);
    }

    /// <summary>"Not this one": prompts like <paramref name="text"/> aren't suggested again.</summary>
    public async Task<bool> MuteAsync(string text, CancellationToken cancellationToken)
    {
        if (RepeatPromptText.Analyze(text) is not { } shape)
            return false;

        await index.MuteAsync(shape.Shingles, cancellationToken);
        return true;
    }
}
