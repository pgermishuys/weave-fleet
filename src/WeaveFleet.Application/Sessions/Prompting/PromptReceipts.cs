using System.Collections.Concurrent;
using WeaveFleet.Application.DTOs;
using WeaveFleet.Domain.Common;

namespace WeaveFleet.Application.Sessions.Prompting;

/// <summary>
/// The prompts a session took lately, by the correlation id the client sent with each, so a prompt sent again under the
/// same id (the phone's queue trying again after an answer it never got) is sent once. The second send waits for the
/// first and gets its receipt. A prompt that failed is forgotten, so trying it again sends it. Kept in memory for an
/// hour: a client tries again within minutes, and a restart of Fleet in between is the one case it can't catch.
/// </summary>
public sealed class PromptReceipts(TimeProvider? time = null)
{
    /// <summary>How long a taken prompt is remembered.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(1);

    /// <summary>The most prompts remembered; past it, the oldest go first.</summary>
    public const int MaxKept = 2000;

    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Entry> entries = new();

    private sealed record Entry(Task<Result<PromptSessionResult>> Sent, DateTimeOffset At);

    /// <summary>Sends the prompt unless one under the same id was taken: then that one's receipt.</summary>
    public async Task<Result<PromptSessionResult>> OnceAsync(
        string sessionId,
        string correlationId,
        Func<Task<Result<PromptSessionResult>>> send)
    {
        Forget();
        var key = $"{sessionId}\n{correlationId}";
        while (true)
        {
            var mine = new TaskCompletionSource<Result<PromptSessionResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entry = new Entry(mine.Task, clock.GetUtcNow());
            var existing = entries.GetOrAdd(key, entry);
            if (!ReferenceEquals(existing, entry))
            {
                Result<PromptSessionResult>? earlier;
                try
                {
                    earlier = await existing.Sent.ConfigureAwait(false);
                }
                catch
                {
                    earlier = null;
                }

                if (earlier is { IsSuccess: true }) return earlier;
                // The first try failed and was forgotten (or is about to be): this one sends it.
                entries.TryRemove(new KeyValuePair<string, Entry>(key, existing));
                continue;
            }

            try
            {
                var result = await send().ConfigureAwait(false);
                if (!result.IsSuccess) entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
                mine.SetResult(result);
                return result;
            }
            catch (Exception ex)
            {
                entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
                mine.SetException(ex);
                throw;
            }
        }
    }

    private void Forget()
    {
        var oldest = clock.GetUtcNow() - KeepFor;
        foreach (var (key, entry) in entries)
            if (entry.At < oldest && entry.Sent.IsCompleted) entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
        if (entries.Count <= MaxKept) return;
        foreach (var (key, entry) in entries.Where(e => e.Value.Sent.IsCompleted).OrderBy(e => e.Value.At).Take(entries.Count - MaxKept).ToList())
            entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
    }
}
