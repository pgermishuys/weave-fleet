using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using WeaveFleet.Application.Data;
using WeaveFleet.Application.Sessions.Tree;
using WeaveFleet.Application.Users;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Infrastructure.Data.Repositories;

public sealed class SessionRepository(
    IDbConnectionFactory connectionFactory,
    IUserContext userContext) : ISessionRepository
{
    public async Task InsertAsync(Session session)
    {
        using var conn = connectionFactory.CreateConnection();
        await InsertAsync(conn, null, session);
    }

    public async Task InsertAsync(IDbConnection connection, IDbTransaction? transaction, Session session)
    {
        var insertUserId = string.IsNullOrWhiteSpace(session.UserId)
            ? userContext.UserId
            : session.UserId;

        var tagsJson = session.Tags.Count > 0
            ? SerializeTags(session.Tags)
            : null;

        await connection.ExecuteNonQueryAsync(
            """
            INSERT INTO sessions (id, workspace_id, instance_id, project_id, opencode_session_id, title,
                status, directory, created_at, stopped_at, parent_session_id,
                lifecycle_status, retention_status, archived_at, is_hidden, total_tokens, total_cost,
                harness_type, runtime_mode, harness_profile_id, harness_resume_token, git_baseline_ref, git_repo_root, user_id,
                source_reference, tags, selected_agent, selected_effort, selected_provider_id, selected_model_id, workflow_run_id, workflow_user_finishes,
                side_of_session_id, side_boundary_message_id, kept_from_side, side_minimized, side_discarded_at, side_seen_answer_id,
                forked_from_session_id, spawned_by_session_id, spawn_kind, last_activity_at)
            SELECT @Id, @WorkspaceId, @InstanceId, @ProjectId, @OpencodeSessionId, @Title,
                @Status, @Directory, @CreatedAt, @StoppedAt, @ParentSessionId,
                @LifecycleStatus, @RetentionStatus, @ArchivedAt, @IsHidden, @TotalTokens, @TotalCost,
                @HarnessType, @RuntimeMode, @HarnessProfileId, @HarnessResumeToken, @GitBaselineRef, @GitRepoRoot, @UserId,
                @SourceReference, @Tags, @SelectedAgent, @SelectedEffort, @SelectedProviderId, @SelectedModelId, @WorkflowRunId, @WorkflowUserFinishes,
                @SideOfSessionId, @SideBoundaryMessageId, @KeptFromSide, @SideMinimized, @SideDiscardedAt, @SideSeenAnswerId,
                @ForkedFromSessionId, @SpawnedBySessionId, @SpawnKind, @LastActivityAt
            FROM workspaces workspace_row
            WHERE workspace_row.id = @WorkspaceId
              AND workspace_row.user_id = @UserId
              AND EXISTS (
                  SELECT 1 FROM instances instance_row
                  WHERE instance_row.id = @InstanceId AND instance_row.user_id = @UserId)
              AND (
                  @ProjectId IS NULL
                  OR EXISTS (
                      SELECT 1 FROM projects project_row
                      WHERE project_row.id = @ProjectId AND project_row.user_id = @UserId))
            """,
            cmd =>
            {
                cmd.AddParameter("Id", session.Id);
                cmd.AddParameter("WorkspaceId", session.WorkspaceId);
                cmd.AddParameter("InstanceId", session.InstanceId);
                cmd.AddParameter("ProjectId", session.ProjectId);
                cmd.AddParameter("OpencodeSessionId", session.OpencodeSessionId);
                cmd.AddParameter("Title", session.Title);
                cmd.AddParameter("Status", session.Status);
                cmd.AddParameter("Directory", session.Directory);
                cmd.AddParameter("CreatedAt", session.CreatedAt);
                cmd.AddParameter("StoppedAt", session.StoppedAt);
                cmd.AddParameter("ParentSessionId", session.ParentSessionId);
                cmd.AddParameter("LifecycleStatus", session.LifecycleStatus);
                cmd.AddParameter("RetentionStatus", session.RetentionStatus);
                cmd.AddParameter("ArchivedAt", session.ArchivedAt);
                cmd.AddParameter("IsHidden", session.IsHidden);
                cmd.AddParameter("TotalTokens", session.TotalTokens);
                cmd.AddParameter("TotalCost", session.TotalCost);
                cmd.AddParameter("HarnessType", session.HarnessType);
                cmd.AddParameter("RuntimeMode", session.RuntimeMode);
                cmd.AddParameter("HarnessProfileId", session.HarnessProfileId);
                cmd.AddParameter("HarnessResumeToken", session.HarnessResumeToken);
                cmd.AddParameter("GitBaselineRef", session.GitBaselineRef);
                cmd.AddParameter("GitRepoRoot", session.GitRepoRoot);
                cmd.AddParameter("UserId", insertUserId);
                cmd.AddParameter("SourceReference", session.SourceReference);
                cmd.AddParameter("Tags", tagsJson);
                cmd.AddParameter("SelectedAgent", session.SelectedAgent);
                cmd.AddParameter("SelectedEffort", session.SelectedEffort);
                cmd.AddParameter("SelectedProviderId", session.SelectedProviderId);
                cmd.AddParameter("WorkflowRunId", session.WorkflowRunId);
                cmd.AddParameter("WorkflowUserFinishes", session.WorkflowUserFinishes ? 1 : 0);
                cmd.AddParameter("SelectedModelId", session.SelectedModelId);
                cmd.AddParameter("SideOfSessionId", session.SideOfSessionId);
                cmd.AddParameter("SideBoundaryMessageId", session.SideBoundaryMessageId);
                cmd.AddParameter("KeptFromSide", session.KeptFromSide ? 1 : 0);
                cmd.AddParameter("SideMinimized", session.SideMinimized ? 1 : 0);
                cmd.AddParameter("SideDiscardedAt", session.SideDiscardedAt);
                cmd.AddParameter("SideSeenAnswerId", session.SideSeenAnswerId);
                cmd.AddParameter("ForkedFromSessionId", session.ForkedFromSessionId);
                cmd.AddParameter("SpawnedBySessionId", session.SpawnedBySessionId);
                cmd.AddParameter("SpawnKind", session.SpawnKind);
                cmd.AddParameter("LastActivityAt", SessionActivityTime.ForCreated(session.CreatedAt));
            },
            transaction);
    }

    public async Task<Session?> GetByIdAsync(string id)
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync(
            "SELECT * FROM sessions WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            ReadSession);
    }

    public async Task<Session?> GetSideConversationAsync(string sessionId)
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync(
            """
            SELECT * FROM sessions
            WHERE side_of_session_id = @SessionId AND side_discarded_at IS NULL AND user_id = @UserId
            ORDER BY created_at DESC LIMIT 1
            """,
            cmd =>
            {
                cmd.AddParameter("SessionId", sessionId);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            ReadSession);
    }

    public async Task<Session?> GetDiscardedSideConversationAsync(string sessionId)
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync(
            """
            SELECT * FROM sessions
            WHERE side_of_session_id = @SessionId AND side_discarded_at IS NOT NULL AND user_id = @UserId
            ORDER BY side_discarded_at DESC LIMIT 1
            """,
            cmd =>
            {
                cmd.AddParameter("SessionId", sessionId);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            ReadSession);
    }

    public async Task<IReadOnlyList<Session>> ListChildrenAsync(string parentSessionId)
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryAsync(
            "SELECT * FROM sessions WHERE parent_session_id = @ParentId AND side_of_session_id IS NULL AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("ParentId", parentSessionId);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            ReadSession);
    }

    public async Task<IReadOnlyList<Session>> ListSideConversationsAsync(string sessionId)
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryAsync(
            "SELECT * FROM sessions WHERE side_of_session_id = @SessionId AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("SessionId", sessionId);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            ReadSession);
    }

    public async Task<IReadOnlyList<Session>> ListSideConversationsDiscardedBeforeAsync(string cutoff)
    {
        // Every owner's: the sweeper that deletes them runs outside any request, then acts as each owner.
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryAsync(
            "SELECT * FROM sessions WHERE side_of_session_id IS NOT NULL AND side_discarded_at IS NOT NULL AND side_discarded_at < @Cutoff",
            cmd => cmd.AddParameter("Cutoff", cutoff),
            ReadSession);
    }

    public async Task<IReadOnlyList<Session>> ListArchivedBeforeAsync(string cutoff)
    {
        // Every owner's: the cleanup that reads them runs outside any request.
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryAsync(
            "SELECT * FROM sessions WHERE retention_status = 'archived' AND archived_at IS NOT NULL AND archived_at < @Cutoff",
            cmd => cmd.AddParameter("Cutoff", cutoff),
            ReadSession);
    }

    public async Task SetSideSeenAnswerAsync(string id, string? answerId)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET side_seen_answer_id = @AnswerId WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("AnswerId", answerId);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task SetSideConversationStateAsync(string id, bool minimized, string? discardedAt)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET side_minimized = @Minimized, side_discarded_at = @DiscardedAt WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("Minimized", minimized ? 1 : 0);
                cmd.AddParameter("DiscardedAt", discardedAt);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task KeepSideConversationAsync(string id, string workspaceId)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            """
            UPDATE sessions SET side_of_session_id = NULL, is_hidden = 0, kept_from_side = 1, workspace_id = @WorkspaceId,
                forked_from_session_id = COALESCE(forked_from_session_id, side_of_session_id), spawn_kind = COALESCE(spawn_kind, 'fork')
            WHERE id = @Id AND user_id = @UserId
            """,
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("WorkspaceId", workspaceId);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task<Session?> GetByResumeTokenAsync(string resumeToken)
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync(
            "SELECT * FROM sessions WHERE harness_resume_token = @ResumeToken AND user_id = @UserId LIMIT 1",
            cmd =>
            {
                cmd.AddParameter("ResumeToken", resumeToken);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            ReadSession);
    }

    public async Task<Session?> GetByHarnessIdAsync(string harnessSessionId)
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync(
            "SELECT * FROM sessions WHERE opencode_session_id = @HarnessSessionId AND user_id = @UserId LIMIT 1",
            cmd =>
            {
                cmd.AddParameter("HarnessSessionId", harnessSessionId);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            ReadSession);
    }

    public async Task<IReadOnlyList<Session>> ListAsync(
        int limit = 100,
        int offset = 0,
        IReadOnlyList<string>? statuses = null,
        string? projectId = null)
        => await ListAsync(limit, offset, statuses, projectId, retentionStatuses: null, tags: null);

    public async Task<IReadOnlyList<Session>> ListAsync(
        int limit,
        int offset,
        IReadOnlyList<string>? statuses,
        string? projectId,
        IReadOnlyList<string>? retentionStatuses)
        => await ListAsync(limit, offset, statuses, projectId, retentionStatuses, tags: null);

    public async Task<IReadOnlyList<Session>> ListAsync(
        int limit,
        int offset,
        IReadOnlyList<string>? statuses,
        string? projectId,
        IReadOnlyList<string>? retentionStatuses,
        IReadOnlyList<string>? tags)
    {
        using var conn = connectionFactory.CreateConnection();
        var dbConn = (DbConnection)conn;
        await using var cmd = dbConn.CreateCommand();

        var sql = new StringBuilder("SELECT * FROM sessions WHERE user_id = @UserId AND parent_session_id IS NULL AND side_of_session_id IS NULL");
        cmd.AddParameter("UserId", userContext.UserId);
        cmd.AddParameter("Limit", limit);
        cmd.AddParameter("Offset", offset);

        if (statuses is { Count: > 0 })
        {
            sql.Append(" AND status ");
            SqlInExpander.AppendInClause(sql, cmd, "Status", statuses);
        }
        if (projectId is not null)
        {
            sql.Append(" AND project_id = @ProjectId");
            cmd.AddParameter("ProjectId", projectId);
        }
        if (retentionStatuses is { Count: > 0 })
        {
            sql.Append(" AND retention_status ");
            SqlInExpander.AppendInClause(sql, cmd, "RetentionStatus", retentionStatuses);
        }
        if (tags is { Count: > 0 })
        {
            // SQLite: use LIKE matching for JSON array elements
            // Match any tag in the filter list: tags column contains '["tag1","tag2"]'
            sql.Append(" AND (");
            for (var i = 0; i < tags.Count; i++)
            {
                if (i > 0)
                    sql.Append(" OR ");
                var paramName = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Tag{i}");
                sql.Append(System.Globalization.CultureInfo.InvariantCulture, $"tags LIKE @{paramName}");
                // Match tag as JSON string element: "tag" anywhere in the JSON array
                cmd.AddParameter(paramName, $"%\"{tags[i]}\"%");
            }
            sql.Append(')');
        }

        // Pinned sessions come first, so a page always has them however old they are.
        sql.Append(" ORDER BY pin_order IS NULL, created_at DESC LIMIT @Limit OFFSET @Offset");

        cmd.CommandText = sql.ToString();
        await using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<Session>();
        while (await reader.ReadAsync())
            list.Add(ReadSession(reader));
        return list;
    }

    public async Task<IReadOnlyList<Session>> ListCreatedSinceAsync(string sinceUtc, int limit)
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryAsync(
            """
            SELECT * FROM sessions
            WHERE user_id = @UserId AND parent_session_id IS NULL AND side_of_session_id IS NULL AND created_at >= @Since
            ORDER BY created_at DESC
            LIMIT @Limit
            """,
            cmd =>
            {
                cmd.AddParameter("UserId", userContext.UserId);
                cmd.AddParameter("Since", sinceUtc);
                cmd.AddParameter("Limit", limit);
            },
            ReadSession);
    }

    public async Task DeleteByProjectIdAsync(string projectId)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "DELETE FROM sessions WHERE project_id = @ProjectId AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("ProjectId", projectId);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task<int> CountAsync(IReadOnlyList<string>? statuses = null)
        => await CountAsync(statuses, retentionStatuses: null);

    public async Task<int> CountAsync(
        IReadOnlyList<string>? statuses,
        IReadOnlyList<string>? retentionStatuses)
    {
        using var conn = connectionFactory.CreateConnection();
        var dbConn = (DbConnection)conn;
        await using var cmd = dbConn.CreateCommand();

        var sql = new StringBuilder("SELECT COUNT(*) FROM sessions WHERE user_id = @UserId AND side_of_session_id IS NULL");
        cmd.AddParameter("UserId", userContext.UserId);

        if (statuses is { Count: > 0 })
        {
            sql.Append(" AND status ");
            SqlInExpander.AppendInClause(sql, cmd, "Status", statuses);
        }
        if (retentionStatuses is { Count: > 0 })
        {
            sql.Append(" AND retention_status ");
            SqlInExpander.AppendInClause(sql, cmd, "RetentionStatus", retentionStatuses);
        }

        cmd.CommandText = sql.ToString();
        var result = await cmd.ExecuteScalarAsync();
        return (int)(long)(result ?? 0L);
    }

    public async Task<(int Active, int Idle)> GetStatusCountsAsync()
    {
        using var conn = connectionFactory.CreateConnection();
        return await GetStatusCountsInternalAsync(conn);
    }

    private async Task<(int Active, int Idle)> GetStatusCountsInternalAsync(IDbConnection conn)
    {
        var rows = await conn.QueryAsync(
            """
            SELECT activity_status, COUNT(*) as count
            FROM sessions
            WHERE status = 'active' AND user_id = @UserId AND side_of_session_id IS NULL
            GROUP BY activity_status
            """,
            cmd =>
            {
                cmd.AddParameter("UserId", userContext.UserId);
            },
            r => (
                ActivityStatus: r.IsDBNull(r.GetOrdinal("activity_status")) ? null : r.GetString(r.GetOrdinal("activity_status")),
                Count: (int)r.GetInt64(r.GetOrdinal("count"))
            ));

        var active = 0;
        var idle = 0;
        foreach (var (activityStatus, count) in rows)
        {
            if (activityStatus == "working")
                active += count;
            else
                idle += count;
        }

        return (active, idle);
    }

    public async Task<IReadOnlyList<Session>> ListActiveAsync()
        => await ListActiveAsync(retentionStatuses: null);

    public async Task<IReadOnlyList<Session>> ListActiveAsync(IReadOnlyList<string>? retentionStatuses)
    {
        using var conn = connectionFactory.CreateConnection();
        var dbConn = (DbConnection)conn;
        await using var cmd = dbConn.CreateCommand();

        var sql = new StringBuilder("SELECT * FROM sessions WHERE status = 'active' AND user_id = @UserId");
        cmd.AddParameter("UserId", userContext.UserId);

        if (retentionStatuses is { Count: > 0 })
        {
            sql.Append(" AND retention_status ");
            SqlInExpander.AppendInClause(sql, cmd, "RetentionStatus", retentionStatuses);
        }

        sql.Append(" ORDER BY created_at DESC");

        cmd.CommandText = sql.ToString();
        await using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<Session>();
        while (await reader.ReadAsync())
            list.Add(ReadSession(reader));
        return list;
    }

    public async Task UpdateStatusAsync(string id, string status, string? stoppedAt = null)
    {
        using var conn = connectionFactory.CreateConnection();
        await UpdateStatusAsync(conn, null, id, status, stoppedAt);
    }

    public async Task UpdateStatusAsync(IDbConnection connection, IDbTransaction? transaction, string id, string status, string? stoppedAt)
    {
        var lifecycleStatus = status switch
        {
            "stopped" => "stopped",
            "completed" => "completed",
            "error" => "error",
            "disconnected" => "disconnected",
            _ => "running"
        };
        await connection.ExecuteNonQueryAsync(
            "UPDATE sessions SET status = @Status, stopped_at = @StoppedAt, lifecycle_status = @LifecycleStatus WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("Status", status);
                cmd.AddParameter("StoppedAt", stoppedAt);
                cmd.AddParameter("LifecycleStatus", lifecycleStatus);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            transaction);
    }

    public async Task ArchiveAsync(string id, string archivedAt)
    {
        using var conn = connectionFactory.CreateConnection();
        await ArchiveAsync(conn, null, id, archivedAt);
    }

    public async Task ArchiveAsync(IDbConnection connection, IDbTransaction? transaction, string id, string archivedAt)
    {
        await connection.ExecuteNonQueryAsync(
            "UPDATE sessions SET retention_status = 'archived', archived_at = @ArchivedAt, pin_order = NULL, turn_started_at = NULL, turn_waiting = 0 WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("ArchivedAt", archivedAt);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            transaction);
    }

    public async Task UnarchiveAsync(string id)
    {
        using var conn = connectionFactory.CreateConnection();
        await UnarchiveAsync(conn, null, id);
    }

    public async Task UnarchiveAsync(IDbConnection connection, IDbTransaction? transaction, string id)
    {
        await connection.ExecuteNonQueryAsync(
            "UPDATE sessions SET retention_status = 'active', archived_at = NULL WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            transaction);
    }

    public async Task<IReadOnlyList<Session>> GetForInstanceAsync(string instanceId)
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryAsync(
            "SELECT * FROM sessions WHERE instance_id = @InstanceId AND user_id = @UserId ORDER BY created_at DESC",
            cmd =>
            {
                cmd.AddParameter("InstanceId", instanceId);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            ReadSession);
    }

    public async Task<Session?> GetAnyForInstanceAsync(string instanceId)
    {
        // System-level lookup — no user filter (used by HarnessEventRelay and recovery)
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync(
            "SELECT * FROM sessions WHERE instance_id = @InstanceId LIMIT 1",
            cmd => { cmd.AddParameter("InstanceId", instanceId); },
            ReadSession);
    }

    public async Task<IReadOnlyList<Session>> GetNonTerminalForInstanceAsync(string instanceId)
    {
        // System-level lookup — no user filter (used by instance stop recovery)
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryAsync(
            "SELECT * FROM sessions WHERE instance_id = @InstanceId AND status NOT IN ('stopped', 'completed', 'error')",
            cmd => { cmd.AddParameter("InstanceId", instanceId); },
            ReadSession);
    }

    public async Task UpdateTitleAsync(string id, string title)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET title = @Title WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("Title", title);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task UpdateForResumeAsync(string id, string instanceId)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            """
            UPDATE sessions
            SET instance_id = @InstanceId,
                status = 'active',
                stopped_at = NULL,
                lifecycle_status = 'running'
            WHERE id = @Id
              AND user_id = @UserId
              AND EXISTS (
                  SELECT 1 FROM instances instance_row
                  WHERE instance_row.id = @InstanceId AND instance_row.user_id = @UserId)
            """,
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("InstanceId", instanceId);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task UpdateResumeTokenAsync(string id, string resumeToken)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET harness_resume_token = @ResumeToken WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("ResumeToken", resumeToken);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task<IReadOnlyList<Session>> GetActiveChildrenAsync(string parentDbId)
    {
        // Child sessions are owned by the same user as the parent; filter by user for safety
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryAsync(
            "SELECT * FROM sessions WHERE parent_session_id = @ParentId AND status = 'active' AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("ParentId", parentDbId);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            ReadSession);
    }

    public async Task<IReadOnlySet<string>> GetIdsWithActiveChildrenAsync()
    {
        using var conn = connectionFactory.CreateConnection();
        var ids = await conn.QueryAsync(
            """
            SELECT DISTINCT parent_session_id
            FROM sessions
            WHERE parent_session_id IS NOT NULL AND status = 'active' AND user_id = @UserId
            """,
            cmd => { cmd.AddParameter("UserId", userContext.UserId); },
            r => r.GetString(r.GetOrdinal("parent_session_id")));
        return ids.ToHashSet();
    }

    public async Task<IReadOnlyDictionary<string, string>> GetActiveChildToParentMappingAsync()
    {
        using var conn = connectionFactory.CreateConnection();
        // A child whose delegations have all finished no longer works for its parent, even if
        // its own activity status went stale, so it is left out.
        var pairs = await conn.QueryAsync(
            """
            SELECT s.id, s.parent_session_id
            FROM sessions s
            WHERE s.parent_session_id IS NOT NULL AND s.status = 'active' AND s.user_id = @UserId
              AND NOT (
                EXISTS (SELECT 1 FROM delegations d WHERE d.child_session_id = s.id)
                AND NOT EXISTS (
                  SELECT 1 FROM delegations d
                  WHERE d.child_session_id = s.id AND d.status NOT IN ('completed', 'error', 'cancelled')))
            """,
            cmd => { cmd.AddParameter("UserId", userContext.UserId); },
            r => (ChildId: r.GetString(r.GetOrdinal("id")), ParentId: r.GetString(r.GetOrdinal("parent_session_id"))));
        return pairs.ToDictionary(p => p.ChildId, p => p.ParentId, StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<Session>> GetForWorkspaceAsync(string workspaceId)
        => await GetForWorkspaceAsync(workspaceId, retentionStatuses: null);

    public async Task<IReadOnlyList<Session>> GetForWorkspaceAsync(
        string workspaceId,
        IReadOnlyList<string>? retentionStatuses)
    {
        using var conn = connectionFactory.CreateConnection();
        var dbConn = (DbConnection)conn;
        await using var cmd = dbConn.CreateCommand();

        var sql = new StringBuilder("SELECT * FROM sessions WHERE workspace_id = @WorkspaceId AND user_id = @UserId");
        cmd.AddParameter("WorkspaceId", workspaceId);
        cmd.AddParameter("UserId", userContext.UserId);

        if (retentionStatuses is { Count: > 0 })
        {
            sql.Append(" AND retention_status ");
            SqlInExpander.AppendInClause(sql, cmd, "RetentionStatus", retentionStatuses);
        }

        sql.Append(" ORDER BY created_at DESC");

        cmd.CommandText = sql.ToString();
        await using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<Session>();
        while (await reader.ReadAsync())
            list.Add(ReadSession(reader));
        return list;
    }

    public async Task<bool> DeleteAsync(string id)
    {
        using var conn = connectionFactory.CreateConnection();
        return await DeleteAsync(conn, null, id);
    }

    public async Task<bool> DeleteAsync(IDbConnection connection, IDbTransaction? transaction, string id)
    {
        var rows = await connection.ExecuteNonQueryAsync(
            "DELETE FROM sessions WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            transaction);
        return rows > 0;
    }

    public async Task<(int TotalTokens, double TotalCost)?> IncrementTokensAsync(
        string id, int tokens, double cost)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET total_tokens = total_tokens + @Tokens, total_cost = total_cost + @Cost WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("Tokens", tokens);
                cmd.AddParameter("Cost", cost);
                cmd.AddParameter("UserId", userContext.UserId);
            });

        var rows = await conn.QueryAsync(
            "SELECT total_tokens, total_cost FROM sessions WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("UserId", userContext.UserId);
            },
            r => (
                TotalTokens: (int)r.GetInt64(r.GetOrdinal("total_tokens")),
                TotalCost: r.GetDouble(r.GetOrdinal("total_cost"))
            ));

        return rows.Count > 0 ? rows[0] : null;
    }

    public async Task<(int TotalTokens, double TotalCost)> GetFleetTokenTotalsAsync()
    {
        using var conn = connectionFactory.CreateConnection();
        return await conn.QueryFirstAsync(
            "SELECT COALESCE(SUM(total_tokens), 0) as total_tokens, COALESCE(SUM(total_cost), 0.0) as total_cost FROM sessions WHERE user_id = @UserId",
            cmd => { cmd.AddParameter("UserId", userContext.UserId); },
            r => (
                TotalTokens: (int)r.GetInt64(r.GetOrdinal("total_tokens")),
                TotalCost: r.GetDouble(r.GetOrdinal("total_cost"))
            ));
    }

    public async Task<int> MarkAllNonTerminalStoppedAsync(string stoppedAt)
    {
        // System-level recovery operation — no user filter
        using var conn = connectionFactory.CreateConnection();
        return await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET status = 'stopped', stopped_at = @StoppedAt, lifecycle_status = 'stopped' WHERE status NOT IN ('stopped', 'completed', 'error') AND (runtime_mode IS NULL OR lower(runtime_mode) <> 'automatic')",
            cmd => { cmd.AddParameter("StoppedAt", stoppedAt); });
    }

    public async Task UpdateProjectAsync(string id, string? projectId)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET project_id = @ProjectId WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("ProjectId", projectId);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task<IReadOnlyList<Session>> GetForWorkflowRunAsync(string workflowRunId)
    {
        using var conn = connectionFactory.CreateConnection();
        var dbConn = (DbConnection)conn;
        await using var cmd = dbConn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sessions WHERE workflow_run_id = @WorkflowRunId AND user_id = @UserId ORDER BY created_at DESC";
        cmd.AddParameter("WorkflowRunId", workflowRunId);
        cmd.AddParameter("UserId", userContext.UserId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var list = new List<Session>();
        while (await reader.ReadAsync())
            list.Add(ReadSession(reader));
        return list;
    }

    public async Task UpdateLineageDetachedAsync(string id, string? detachedAt)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET lineage_detached_at = @DetachedAt WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("DetachedAt", detachedAt);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task UpdatePinOrderAsync(string id, double? pinOrder)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET pin_order = @PinOrder WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("PinOrder", pinOrder);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task<IReadOnlyList<(string Id, double PinOrder)>> ListPinnedAsync()
    {
        using var conn = connectionFactory.CreateConnection();
        var dbConn = (DbConnection)conn;
        await using var cmd = dbConn.CreateCommand();
        cmd.CommandText = """
            SELECT id, pin_order FROM sessions
            WHERE user_id = @UserId AND pin_order IS NOT NULL AND retention_status = 'active'
            ORDER BY pin_order
            """;
        cmd.AddParameter("UserId", userContext.UserId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var pinned = new List<(string, double)>();
        while (await reader.ReadAsync())
            pinned.Add((reader.GetString(0), reader.GetDouble(1)));
        return pinned;
    }

    public async Task<IReadOnlyList<SessionTreeNode>> ListTreeNodesAsync(IReadOnlyList<string>? retentionStatuses)
    {
        using var conn = connectionFactory.CreateConnection();
        var dbConn = (DbConnection)conn;
        await using var cmd = dbConn.CreateCommand();
        var sql = new StringBuilder(
            """
            SELECT id, project_id, title, forked_from_session_id, spawned_by_session_id, spawn_kind, lineage_detached_at,
                pin_order, created_at, last_activity_at, status
            FROM sessions
            WHERE user_id = @UserId AND parent_session_id IS NULL AND side_of_session_id IS NULL
            """);
        cmd.AddParameter("UserId", userContext.UserId);
        if (retentionStatuses is { Count: > 0 })
        {
            sql.Append(" AND retention_status ");
            SqlInExpander.AppendInClause(sql, cmd, "RetentionStatus", retentionStatuses);
        }

        cmd.CommandText = sql.ToString();
        await using var reader = await cmd.ExecuteReaderAsync();
        var nodes = new List<SessionTreeNode>();
        while (await reader.ReadAsync())
        {
            nodes.Add(new SessionTreeNode(
                Id: reader.GetString(0),
                ProjectId: reader.IsDBNull(1) ? null : reader.GetString(1),
                Title: reader.GetString(2),
                ForkedFromSessionId: reader.IsDBNull(3) ? null : reader.GetString(3),
                SpawnedBySessionId: reader.IsDBNull(4) ? null : reader.GetString(4),
                SpawnKind: reader.IsDBNull(5) ? null : reader.GetString(5),
                LineageDetachedAt: reader.IsDBNull(6) ? null : reader.GetString(6),
                PinOrder: reader.IsDBNull(7) ? null : reader.GetDouble(7),
                CreatedAt: reader.GetString(8),
                LastActivityAt: reader.IsDBNull(9) ? null : reader.GetString(9),
                Status: reader.GetString(10)));
        }
        return nodes;
    }

    public async Task<IReadOnlyList<Session>> GetByIdsAsync(IReadOnlyCollection<string> ids)
    {
        var sessions = new List<Session>(ids.Count);
        if (ids.Count == 0)
            return sessions;

        using var conn = connectionFactory.CreateConnection();
        var dbConn = (DbConnection)conn;
        // Well inside SQLite's limit on parameters in one statement.
        foreach (var chunk in ids.Distinct(StringComparer.Ordinal).Chunk(500))
        {
            await using var cmd = dbConn.CreateCommand();
            var sql = new StringBuilder("SELECT * FROM sessions WHERE user_id = @UserId AND id ");
            cmd.AddParameter("UserId", userContext.UserId);
            SqlInExpander.AppendInClause(sql, cmd, "Id", chunk);
            cmd.CommandText = sql.ToString();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                sessions.Add(ReadSession(reader));
        }
        return sessions;
    }

    public async Task UpdateLastActivityAsync(string id, string at)
    {
        using var conn = connectionFactory.CreateConnection();
        // Never backwards: an event that comes late doesn't make a session look older.
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET last_activity_at = @At WHERE id = @Id AND (last_activity_at IS NULL OR last_activity_at < @At)",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("At", at);
            });
    }

    public async Task UpdateSelectedModelAsync(string id, string providerId, string modelId)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET selected_provider_id = @ProviderId, selected_model_id = @ModelId WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("ProviderId", providerId);
                cmd.AddParameter("ModelId", modelId);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task UpdateSelectedAgentAsync(string id, string agent)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET selected_agent = @Agent WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("Agent", agent);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task UpdateSelectedEffortAsync(string id, string effort)
    {
        using var conn = connectionFactory.CreateConnection();
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET selected_effort = @Effort WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("Effort", effort);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    public async Task UpdateTagsAsync(string id, List<string> tags)
    {
        using var conn = connectionFactory.CreateConnection();
        var tagsJson = tags.Count > 0 ? SerializeTags(tags) : null;
        await conn.ExecuteNonQueryAsync(
            "UPDATE sessions SET tags = @Tags WHERE id = @Id AND user_id = @UserId",
            cmd =>
            {
                cmd.AddParameter("Id", id);
                cmd.AddParameter("Tags", tagsJson);
                cmd.AddParameter("UserId", userContext.UserId);
            });
    }

    private static Session ReadSession(DbDataReader r)
    {
        var tagsJson = r.GetNullableString(r.GetOrdinal("tags"));
        var tags = DeserializeTags(tagsJson);

        return new Session
        {
            Id = r.GetString(r.GetOrdinal("id")),
            WorkspaceId = r.GetString(r.GetOrdinal("workspace_id")),
            InstanceId = r.GetString(r.GetOrdinal("instance_id")),
            ProjectId = r.GetNullableString(r.GetOrdinal("project_id")),
            OpencodeSessionId = r.GetString(r.GetOrdinal("opencode_session_id")),
            Title = r.GetString(r.GetOrdinal("title")),
            Status = r.GetString(r.GetOrdinal("status")),
            Directory = r.GetString(r.GetOrdinal("directory")),
            CreatedAt = r.GetString(r.GetOrdinal("created_at")),
            StoppedAt = r.GetNullableString(r.GetOrdinal("stopped_at")),
            ParentSessionId = r.GetNullableString(r.GetOrdinal("parent_session_id")),
            ActivityStatus = r.GetNullableString(r.GetOrdinal("activity_status")),
            LifecycleStatus = r.GetNullableString(r.GetOrdinal("lifecycle_status")),
            RetentionStatus = r.GetString(r.GetOrdinal("retention_status")),
            ArchivedAt = r.GetNullableString(r.GetOrdinal("archived_at")),
            IsHidden = r.GetInt64(r.GetOrdinal("is_hidden")) != 0,
            TotalTokens = (int)r.GetInt64(r.GetOrdinal("total_tokens")),
            TotalCost = r.GetDouble(r.GetOrdinal("total_cost")),
            HarnessType = r.GetString(r.GetOrdinal("harness_type")),
            RuntimeMode = r.GetString(r.GetOrdinal("runtime_mode")),
            HarnessProfileId = r.GetNullableString(r.GetOrdinal("harness_profile_id")),
            HarnessResumeToken = r.GetNullableString(r.GetOrdinal("harness_resume_token")),
            GitBaselineRef = r.GetNullableString(r.GetOrdinal("git_baseline_ref")),
            GitRepoRoot = r.GetNullableString(r.GetOrdinal("git_repo_root")),
            UserId = r.GetString(r.GetOrdinal("user_id")),
            SelectedProviderId = r.GetNullableString(r.GetOrdinal("selected_provider_id")),
            SelectedModelId = r.GetNullableString(r.GetOrdinal("selected_model_id")),
            SelectedAgent = r.GetNullableString(r.GetOrdinal("selected_agent")),
            SelectedEffort = r.GetNullableString(r.GetOrdinal("selected_effort")),
            SourceReference = r.GetNullableString(r.GetOrdinal("source_reference")),
            WorkflowRunId = r.GetNullableString(r.GetOrdinal("workflow_run_id")),
            WorkflowUserFinishes = r.GetInt64(r.GetOrdinal("workflow_user_finishes")) != 0,
            SideOfSessionId = r.GetNullableString(r.GetOrdinal("side_of_session_id")),
            SideBoundaryMessageId = r.GetNullableString(r.GetOrdinal("side_boundary_message_id")),
            KeptFromSide = r.GetInt64(r.GetOrdinal("kept_from_side")) != 0,
            SideMinimized = r.GetInt64(r.GetOrdinal("side_minimized")) != 0,
            SideDiscardedAt = r.GetNullableString(r.GetOrdinal("side_discarded_at")),
            SideSeenAnswerId = r.GetNullableString(r.GetOrdinal("side_seen_answer_id")),
            ForkedFromSessionId = r.GetNullableString(r.GetOrdinal("forked_from_session_id")),
            SpawnedBySessionId = r.GetNullableString(r.GetOrdinal("spawned_by_session_id")),
            SpawnKind = r.GetNullableString(r.GetOrdinal("spawn_kind")),
            LineageDetachedAt = r.GetNullableString(r.GetOrdinal("lineage_detached_at")),
            PinOrder = r.GetNullableDouble(r.GetOrdinal("pin_order")),
            Tags = tags,
        };
    }

    private static string SerializeTags(List<string> tags)
    {
        return JsonSerializer.Serialize(tags, InfrastructureJsonContext.Default.ListString);
    }

    private static List<string> DeserializeTags(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize(json, InfrastructureJsonContext.Default.ListString) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
