using System.Globalization;
using System.Text;
using System.Text.Json;
using WeaveFleet.Application.Data;
using WeaveFleet.Application.Prompts;
using WeaveFleet.Application.Users;

namespace WeaveFleet.Infrastructure.Data.Repositories;

/// <summary>The <c>repeat_prompt_*</c> tables (migration 078), for the current user.</summary>
public sealed class RepeatPromptIndex(IDbConnectionFactory connectionFactory, IUserContext userContext, TimeProvider time)
    : IRepeatPromptIndex
{
    /// <summary>User messages read per round while catching up.</summary>
    internal const int BatchSize = 500;

    public async Task CatchUpAsync(CancellationToken cancellationToken)
    {
        using var conn = connectionFactory.CreateConnection();
        var userId = userContext.UserId;
        var last = await conn.ExecuteScalarAsync<long?>(
            "SELECT last_rowid FROM repeat_prompt_index_state WHERE user_id = @UserId",
            cmd => cmd.AddParameter("UserId", userId)) ?? 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            var rows = await conn.QueryAsync(
                $"""
                SELECT m.rowid, m.id, m.session_id, m.parts_json, m.timestamp FROM messages m
                JOIN sessions s ON s.id = m.session_id
                WHERE s.user_id = @UserId AND m.role = 'user' AND m.rowid > @Last
                ORDER BY m.rowid LIMIT {BatchSize}
                """,
                cmd =>
                {
                    cmd.AddParameter("UserId", userId);
                    cmd.AddParameter("Last", last);
                },
                r => (RowId: r.GetInt64(0), Id: r.GetString(1), SessionId: r.GetString(2), Parts: r.GetString(3), Timestamp: r.GetString(4)),
                cancellationToken);
            if (rows.Count == 0)
                return;

            using var tx = conn.BeginTransaction();
            foreach (var row in rows)
            {
                if (RepeatPromptText.Analyze(TextOf(row.Parts)) is not { } shape)
                    continue;

                // The hashes are numbers Fleet computed, so they go in the statement; one statement per message.
                var values = new StringBuilder();
                foreach (var hash in shape.Shingles)
                {
                    if (values.Length > 0) values.Append(',');
                    values.Append("(@UserId, @SessionId, @MessageId, @Day, @Total, ").Append(hash.ToString(CultureInfo.InvariantCulture)).Append(')');
                }

                await conn.ExecuteNonQueryAsync(
                    $"INSERT OR IGNORE INTO repeat_prompt_shingles (user_id, session_id, message_id, day, total, hash) VALUES {values}",
                    cmd =>
                    {
                        cmd.AddParameter("UserId", userId);
                        cmd.AddParameter("SessionId", row.SessionId);
                        cmd.AddParameter("MessageId", row.Id);
                        cmd.AddParameter("Day", DayOf(row.Timestamp));
                        cmd.AddParameter("Total", shape.Shingles.Count);
                    },
                    tx);
            }

            last = rows[^1].RowId;
            await conn.ExecuteNonQueryAsync(
                """
                INSERT INTO repeat_prompt_index_state (user_id, last_rowid) VALUES (@UserId, @Last)
                ON CONFLICT(user_id) DO UPDATE SET last_rowid = MAX(last_rowid, excluded.last_rowid)
                """,
                cmd =>
                {
                    cmd.AddParameter("UserId", userId);
                    cmd.AddParameter("Last", last);
                },
                tx);
            tx.Commit();
        }
    }

    public async Task<IReadOnlyList<RepeatPromptHit>> FindSharingAsync(IReadOnlySet<long> shingles, CancellationToken cancellationToken)
    {
        if (shingles.Count == 0)
            return [];

        using var conn = connectionFactory.CreateConnection();
        var hashes = string.Join(',', shingles.Select(hash => hash.ToString(CultureInfo.InvariantCulture)));
        return await conn.QueryAsync(
            $"""
            SELECT session_id, day, total, COUNT(*) FROM repeat_prompt_shingles
            WHERE user_id = @UserId AND hash IN ({hashes})
            GROUP BY session_id, message_id, day, total
            """,
            cmd => cmd.AddParameter("UserId", userContext.UserId),
            r => new RepeatPromptHit(r.GetString(0), DateOnly.ParseExact(r.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture), r.GetInt32(2), r.GetInt32(3)),
            cancellationToken);
    }

    public async Task<IReadOnlyList<IReadOnlyList<long>>> ListMutedAsync(CancellationToken cancellationToken)
    {
        using var conn = connectionFactory.CreateConnection();
        var rows = await conn.QueryAsync(
            "SELECT hashes FROM repeat_prompt_mutes WHERE user_id = @UserId",
            cmd => cmd.AddParameter("UserId", userContext.UserId),
            r => r.GetString(0),
            cancellationToken);
        return [.. rows.Select(json => (IReadOnlyList<long>)(JsonSerializer.Deserialize(json, InfrastructureJsonContext.Default.ListInt64) ?? []))];
    }

    public async Task MuteAsync(IReadOnlySet<long> shingles, CancellationToken cancellationToken)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "INSERT INTO repeat_prompt_mutes (user_id, hashes, created_at) VALUES (@UserId, @Hashes, @At)",
            cmd =>
            {
                cmd.AddParameter("UserId", userContext.UserId);
                cmd.AddParameter("Hashes", JsonSerializer.Serialize(shingles.ToList(), InfrastructureJsonContext.Default.ListInt64));
                cmd.AddParameter("At", time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
            },
            cancellationToken);
    }

    /// <summary>The text parts of a saved message, joined.</summary>
    internal static string? TextOf(string partsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(partsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            var texts = doc.RootElement.EnumerateArray()
                .Where(part => part.ValueKind == JsonValueKind.Object
                    && part.TryGetProperty("type", out var type) && type.ValueEquals("text")
                    && part.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                .Select(part => part.GetProperty("text").GetString());
            return string.Join("\n", texts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The local day a message was sent, as yyyy-MM-dd.</summary>
    private string DayOf(string timestamp)
    {
        var at = DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : time.GetUtcNow();
        var local = TimeZoneInfo.ConvertTime(at, time.LocalTimeZone);
        return local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }
}
