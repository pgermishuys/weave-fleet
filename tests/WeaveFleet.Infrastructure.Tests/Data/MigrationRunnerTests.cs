using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Application.Data;
using WeaveFleet.Infrastructure.Data;
using WeaveFleet.Infrastructure.Data.Repositories;

namespace WeaveFleet.Infrastructure.Tests.Data;

public sealed class MigrationRunnerTests
{
    private static SqliteConnection CreateInMemoryConnection()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON;";
        cmd.ExecuteNonQuery();
        return connection;
    }

    private static MigrationRunner CreateRunner(IDbConnectionFactory factory)
        => new(factory, NullLogger<MigrationRunner>.Instance);

    [Fact]
    public async Task ApplyMigrationsAsync_CreatesAllTables()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await runner.ApplyMigrationsAsync(conn);

        var tables = (await conn.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")).ToList();

        tables.ShouldContain("projects");
        tables.ShouldContain("workspaces");
        tables.ShouldContain("instances");
        tables.ShouldContain("sessions");
        tables.ShouldContain("session_callbacks");
        tables.ShouldContain("session_source_usages");
        tables.ShouldContain("workspace_roots");
        tables.ShouldContain("legacy_imports");
        tables.ShouldContain("canvases");
        tables.ShouldContain("canvas_revisions");
        tables.ShouldContain(MigrationRunner.MainJournalTable);
        tables.ShouldNotContain("_migrations");
    }

    [Fact]
    public async Task ApplyMigrationsAsync_CreatesLegacyImportsTable()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await runner.ApplyMigrationsAsync(conn);

        var columns = (await conn.QueryAsync<(string Name, string Type, int NotNull, int PrimaryKey)>(
            """
            SELECT name AS Name, type AS Type, "notnull" AS "NotNull", pk AS PrimaryKey
            FROM pragma_table_info('legacy_imports')
            ORDER BY cid
            """)).ToList();

        columns.Select(column => column.Name).ShouldBe([
            "id",
            "source_path",
            "imported_at",
            "session_count",
            "status"
        ]);

        columns.Single(column => column.Name == "id").ShouldSatisfyAllConditions(
            column => column.Type.ShouldBe("TEXT"),
            column => column.PrimaryKey.ShouldBe(1));
        columns.Single(column => column.Name == "source_path").Type.ShouldBe("TEXT");
        columns.Single(column => column.Name == "imported_at").Type.ShouldBe("TEXT");
        columns.Single(column => column.Name == "session_count").Type.ShouldBe("INTEGER");
        columns.Single(column => column.Name == "status").Type.ShouldBe("TEXT");
    }

    [Fact]
    public async Task ApplyMigrationsAsync_AddsSessionRetentionColumnsWithDefaults()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await runner.ApplyMigrationsAsync(conn);

        var columns = new Dictionary<string, (string Type, int NotNull, string? DefaultValue)>(StringComparer.OrdinalIgnoreCase);
        using var command = conn.CreateCommand();
        command.CommandText = "PRAGMA table_info(sessions);";
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            columns[reader.GetString(reader.GetOrdinal("name"))] =
                (reader.GetString(reader.GetOrdinal("type")), reader.GetInt32(reader.GetOrdinal("notnull")), reader.IsDBNull(reader.GetOrdinal("dflt_value")) ? null : reader.GetString(reader.GetOrdinal("dflt_value")));
        }

        columns.ShouldContainKey("retention_status");
        columns["retention_status"].Type.ShouldBe("TEXT");
        columns["retention_status"].NotNull.ShouldBe(1);
        columns["retention_status"].DefaultValue.ShouldBe("'active'");

        columns.ShouldContainKey("archived_at");
        columns["archived_at"].Type.ShouldBe("TEXT");
    }

    [Fact]
    public async Task apply_migrations_async_adds_nullable_session_git_baseline_columns()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await runner.ApplyMigrationsAsync(conn);

        var columns = new Dictionary<string, (string Type, int NotNull, string? DefaultValue)>(StringComparer.OrdinalIgnoreCase);
        using var command = conn.CreateCommand();
        command.CommandText = "PRAGMA table_info(sessions);";
        using var reader = await command.ExecuteReaderAsync();

        while (await reader.ReadAsync())
        {
            columns[reader.GetString(reader.GetOrdinal("name"))] =
                (reader.GetString(reader.GetOrdinal("type")), reader.GetInt32(reader.GetOrdinal("notnull")), reader.IsDBNull(reader.GetOrdinal("dflt_value")) ? null : reader.GetString(reader.GetOrdinal("dflt_value")));
        }

        columns.ShouldContainKey("git_baseline_ref");
        columns["git_baseline_ref"].Type.ShouldBe("TEXT");
        columns["git_baseline_ref"].NotNull.ShouldBe(0);
        columns["git_baseline_ref"].DefaultValue.ShouldBeNull();

        columns.ShouldContainKey("git_repo_root");
        columns["git_repo_root"].Type.ShouldBe("TEXT");
        columns["git_repo_root"].NotNull.ShouldBe(0);
        columns["git_repo_root"].DefaultValue.ShouldBeNull();
    }

    [Fact]
    public async Task ApplyMigrationsAsync_AddsWorkspaceSourceMetadataAndUsageTable()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await runner.ApplyMigrationsAsync(conn);

        var workspaceColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = conn.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(workspaces);";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                workspaceColumns.Add(reader.GetString(reader.GetOrdinal("name")));
        }

        workspaceColumns.ShouldContain("source_provider_id");
        workspaceColumns.ShouldContain("source_type");
        workspaceColumns.ShouldContain("source_resource_id");
        workspaceColumns.ShouldContain("source_resource_url");
        workspaceColumns.ShouldContain("source_title");
        workspaceColumns.ShouldContain("source_summary");
        workspaceColumns.ShouldContain("source_resolved_at");

        var usageColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = conn.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info(session_source_usages);";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                usageColumns.Add(reader.GetString(reader.GetOrdinal("name")));
        }

        usageColumns.ShouldContain("session_id");
        usageColumns.ShouldContain("workspace_id");
        usageColumns.ShouldContain("provider_id");
        usageColumns.ShouldContain("source_type");
        usageColumns.ShouldContain("action_id");
        usageColumns.ShouldContain("summary");
    }

    [Fact]
    public async Task ApplyMigrationsAsync_BackfillsExistingSessionsToActiveRetentionWithoutInferringArchiveState()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);

        await ApplyLegacyMigrationsThroughAsync(conn, "007_add_sessions_hidden_flag.sql");

        await conn.ExecuteAsync(
            "INSERT INTO projects (id, name, type, position, created_at, updated_at) VALUES ('proj-1', 'Project', 'user', 0, '2026-01-01', '2026-01-01')");
        await conn.ExecuteAsync(
            "INSERT INTO workspaces (id, directory, isolation_strategy, created_at) VALUES ('ws-1', '/tmp/proj', 'existing', '2026-01-01')");
        await conn.ExecuteAsync(
            "INSERT INTO instances (id, port, directory, url, status, created_at) VALUES ('inst-1', 0, '/tmp/proj', 'http://127.0.0.1:0', 'running', '2026-01-01')");
        await conn.ExecuteAsync(
            """
            INSERT INTO sessions (
                id, workspace_id, instance_id, project_id, opencode_session_id, title, status,
                directory, created_at, stopped_at, activity_status, lifecycle_status,
                total_tokens, total_cost, harness_type, harness_resume_token, is_hidden)
            VALUES (
                'sess-1', 'ws-1', 'inst-1', 'proj-1', 'oc-1', 'Legacy stopped session', 'completed',
                '/tmp/proj', '2026-01-01', '2026-01-02', 'idle', 'completed',
                0, 0, 'opencode', NULL, 0)
            """);

        var runner = CreateRunner(factory);
        await runner.ApplyMigrationsAsync(conn);

        var row = await conn.QuerySingleAsync<(string RetentionStatus, string? ArchivedAt, string LifecycleStatus)>(
            "SELECT retention_status AS RetentionStatus, archived_at AS ArchivedAt, lifecycle_status AS LifecycleStatus FROM sessions WHERE id = 'sess-1'");

        row.RetentionStatus.ShouldBe("active");
        row.ArchivedAt.ShouldBeNull();
        row.LifecycleStatus.ShouldBe("completed");

        var journalCount = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable}");
        journalCount.ShouldBe(MigrationRunner.LoadScripts("Migrations").Count);
    }

    [Fact]
    public async Task ApplyMigrationsAsync_RecordsMigrationInDbUpJournal()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await runner.ApplyMigrationsAsync(conn);

        var count = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable}");
        count.ShouldBe(MigrationRunner.LoadScripts("Migrations").Count);
    }

    [Fact]
    public async Task apply_migrations_async_repairs_journaled_runtime_mode_migration_when_column_is_missing()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await ApplyLegacyMigrationsThroughAsync(conn, "023_add_legacy_imports_table.sql");
        await conn.ExecuteAsync(
            "INSERT INTO projects (id, name, type, position, created_at, updated_at) VALUES ('proj-1', 'Project', 'user', 0, '2026-01-01', '2026-01-01')");
        await conn.ExecuteAsync(
            "INSERT INTO workspaces (id, directory, isolation_strategy, created_at) VALUES ('ws-1', '/tmp/proj', 'existing', '2026-01-01')");
        await conn.ExecuteAsync(
            "INSERT INTO instances (id, port, directory, url, status, created_at) VALUES ('inst-1', 0, '/tmp/proj', 'http://127.0.0.1:0', 'running', '2026-01-01')");
        await conn.ExecuteAsync(
            """
            INSERT INTO sessions (
                id, workspace_id, instance_id, project_id, opencode_session_id, title, status,
                directory, created_at, activity_status, lifecycle_status, total_tokens, total_cost,
                harness_type, harness_resume_token, is_hidden, retention_status, user_id)
            VALUES (
                'sess-1', 'ws-1', 'inst-1', 'proj-1', 'oc-1', 'Legacy session', 'active',
                '/tmp/proj', '2026-01-01', 'idle', 'running', 0, 0,
                'opencode', NULL, 0, 'active', 'local-user')
            """);
        await SeedDbUpJournalAsync(conn, MigrationRunner.LoadScripts("Migrations"));

        await runner.ApplyMigrationsAsync(conn);

        var columns = (await conn.QueryAsync<string>("SELECT name FROM pragma_table_info('sessions')")).ToList();
        columns.ShouldContain("runtime_mode");

        var runtimeMode = await conn.QuerySingleAsync<string>("SELECT runtime_mode FROM sessions WHERE id = 'sess-1'");
        runtimeMode.ShouldBe("manual");

        var journalCount = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable}");
        journalCount.ShouldBe(MigrationRunner.LoadScripts("Migrations").Count);
    }

    [Fact]
    public async Task apply_migrations_async_marks_runtime_mode_migration_when_column_already_exists()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await ApplyLegacyMigrationsThroughAsync(conn, "023_add_legacy_imports_table.sql");
        await conn.ExecuteAsync("ALTER TABLE sessions ADD COLUMN runtime_mode TEXT NOT NULL DEFAULT 'manual'");

        var scriptsThrough023 = MigrationRunner.LoadScripts("Migrations")
            .Where(script => !string.Equals(
                MigrationRunner.ExtractMigrationName(script.Name),
                "024_add_session_runtime_mode.sql",
                StringComparison.Ordinal))
            .ToList();
        await SeedDbUpJournalAsync(conn, scriptsThrough023);

        await runner.ApplyMigrationsAsync(conn);

        var runtimeModeScript = MigrationRunner.LoadScripts("Migrations").Single(script => string.Equals(
            MigrationRunner.ExtractMigrationName(script.Name),
            "024_add_session_runtime_mode.sql",
            StringComparison.Ordinal));
        var runtimeModeJournalCount = await conn.ExecuteScalarAsync<int>(
            $"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable} WHERE ScriptName = @ScriptName",
            new { ScriptName = runtimeModeScript.Name });
        runtimeModeJournalCount.ShouldBe(1);

        var journalCount = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable}");
        journalCount.ShouldBe(MigrationRunner.LoadScripts("Migrations").Count);
    }

    [Fact]
    public async Task ApplyMigrationsAsync_AddsCanvasTablesToADatabaseAtMigration027()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        var scriptsThrough027 = MigrationRunner.LoadScripts("Migrations")
            .TakeWhile(script => string.CompareOrdinal(MigrationRunner.ExtractMigrationName(script.Name), "028") < 0)
            .ToList();
        scriptsThrough027.Select(script => MigrationRunner.ExtractMigrationName(script.Name))
            .ShouldContain("027_add_automation_target_type.sql");
        foreach (var script in scriptsThrough027)
            await conn.ExecuteAsync(script.Contents);
        await SeedDbUpJournalAsync(conn, scriptsThrough027);

        await conn.ExecuteAsync(
            "INSERT INTO workspaces (id, directory, isolation_strategy, created_at, user_id) VALUES ('ws-1', '/tmp/proj', 'existing', '2026-01-01', 'local-user')");
        await conn.ExecuteAsync(
            "INSERT INTO instances (id, port, directory, url, status, created_at, user_id) VALUES ('inst-1', 0, '/tmp/proj', 'http://127.0.0.1:0', 'running', '2026-01-01', 'local-user')");
        await conn.ExecuteAsync(
            """
            INSERT INTO sessions (id, workspace_id, instance_id, opencode_session_id, title, status, directory, created_at, user_id)
            VALUES ('sess-1', 'ws-1', 'inst-1', 'oc-1', 'Existing session', 'active', '/tmp/proj', '2026-01-01', 'local-user')
            """);

        await runner.ApplyMigrationsAsync(conn);

        var journalCount = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable}");
        journalCount.ShouldBe(MigrationRunner.LoadScripts("Migrations").Count);

        await conn.ExecuteAsync(
            """
            INSERT INTO canvases (id, session_id, user_id, kind, title, state_json, version, agent_seen_version, created_at, updated_at)
            VALUES ('cv_1', 'sess-1', 'local-user', 'diagram', 'Flow', '{}', 1, 1, '2026-09-12', '2026-09-12')
            """);
        await conn.ExecuteAsync(
            "INSERT INTO canvas_revisions (canvas_id, version, actor, ops_json, created_at) VALUES ('cv_1', 1, 'agent', '[]', '2026-09-12')");
        await Should.ThrowAsync<SqliteException>(() => conn.ExecuteAsync(
            """
            INSERT INTO canvases (id, session_id, user_id, kind, title, state_json, version, agent_seen_version, created_at, updated_at)
            VALUES ('cv_2', 'no-such-session', 'local-user', 'diagram', 'Flow', '{}', 1, 1, '2026-09-12', '2026-09-12')
            """));

        await conn.ExecuteAsync("DELETE FROM sessions WHERE id = 'sess-1'");
        (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM canvases")).ShouldBe(0);
        (await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM canvas_revisions")).ShouldBe(0);
    }

    [Fact]
    public async Task Migration_048_keeps_existing_delegations_as_subagent_work()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        var scriptsThrough047 = MigrationRunner.LoadScripts("Migrations")
            .TakeWhile(script => string.CompareOrdinal(MigrationRunner.ExtractMigrationName(script.Name), "048") < 0)
            .ToList();
        scriptsThrough047.Select(script => MigrationRunner.ExtractMigrationName(script.Name)).ShouldContain("047_add_agent_browser_steps.sql");
        foreach (var script in scriptsThrough047)
            await conn.ExecuteAsync(script.Contents);
        await SeedDbUpJournalAsync(conn, scriptsThrough047);

        await conn.ExecuteAsync(
            "INSERT INTO workspaces (id, directory, isolation_strategy, created_at, user_id) VALUES ('ws-1', '/tmp/proj', 'existing', '2026-01-01', 'local-user')");
        await conn.ExecuteAsync(
            "INSERT INTO instances (id, port, directory, url, status, created_at, user_id) VALUES ('inst-1', 0, '/tmp/proj', 'http://127.0.0.1:0', 'running', '2026-01-01', 'local-user')");
        await conn.ExecuteAsync(
            """
            INSERT INTO sessions (id, workspace_id, instance_id, opencode_session_id, title, status, directory, created_at, user_id)
            VALUES ('parent', 'ws-1', 'inst-1', 'oc-1', 'Parent', 'active', '/tmp/proj', '2026-01-01', 'local-user'),
                   ('child', 'ws-1', 'inst-1', 'oc-2', 'Child', 'active', '/tmp/proj', '2026-01-01', 'local-user')
            """);
        await conn.ExecuteAsync(
            """
            INSERT INTO delegations (id, parent_session_id, child_session_id, parent_tool_call_id, title, status, created_at, updated_at, completed_at)
            VALUES ('done', 'parent', 'child', 'call_done', 'general', 'completed', '2026-09-01', '2026-09-02', '2026-09-02'),
                   ('running', 'parent', NULL, 'call_running', 'explore', 'running', '2026-09-03', '2026-09-03', NULL),
                   ('no-call', 'parent', NULL, NULL, 'subtask', 'error', '2026-09-04', '2026-09-04', '2026-09-04')
            """);

        await runner.ApplyMigrationsAsync(conn);

        var rows = (await conn.QueryAsync<(string Id, string Kind, string WorkId, string? Label, long Background, long CanStop, long CanReadOutput, string? EndedReason)>(
            "SELECT id, kind, work_id, label, background, can_stop, can_read_output, ended_reason FROM delegations ORDER BY created_at")).ToList();
        rows.ShouldBe(
        [
            ("done", "subagent", "call_done", null, 0, 0, 0, "completed"),
            ("running", "subagent", "call_running", null, 0, 0, 0, null),
            ("no-call", "subagent", "no-call", null, 0, 0, 0, "error"),
        ]);

        // Sessions keep everything they had and have no lineage until something sets it.
        var lineage = await conn.QuerySingleAsync<(string? ForkedFrom, string? SpawnedBy, string? SpawnKind)>(
            "SELECT forked_from_session_id, spawned_by_session_id, spawn_kind FROM sessions WHERE id = 'parent'");
        lineage.ShouldBe((null, null, null));

        // And the repository reads them as before, with their work fields (last: it closes this test's one connection).
        var repo = new DelegationRepository(factory, new TestUserContext("local-user"));
        (await repo.ListRunningAsync()).ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            running => running.Id.ShouldBe("running"),
            running => running.WorkId.ShouldBe("call_running"),
            running => running.Kind.ShouldBe("subagent"));
    }

    [Fact]
    public async Task Migration_049_counts_work_lost_before_it_as_told()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        var scriptsThrough048 = MigrationRunner.LoadScripts("Migrations")
            .TakeWhile(script => string.CompareOrdinal(MigrationRunner.ExtractMigrationName(script.Name), "049") < 0)
            .ToList();
        foreach (var script in scriptsThrough048)
            await conn.ExecuteAsync(script.Contents);
        await SeedDbUpJournalAsync(conn, scriptsThrough048);

        await conn.ExecuteAsync(
            "INSERT INTO workspaces (id, directory, isolation_strategy, created_at, user_id) VALUES ('ws-1', '/tmp/proj', 'existing', '2026-01-01', 'local-user')");
        await conn.ExecuteAsync(
            "INSERT INTO instances (id, port, directory, url, status, created_at, user_id) VALUES ('inst-1', 0, '/tmp/proj', 'http://127.0.0.1:0', 'running', '2026-01-01', 'local-user')");
        await conn.ExecuteAsync(
            """
            INSERT INTO sessions (id, workspace_id, instance_id, opencode_session_id, title, status, directory, created_at, user_id)
            VALUES ('parent', 'ws-1', 'inst-1', 'oc-1', 'Parent', 'active', '/tmp/proj', '2026-01-01', 'local-user')
            """);
        await conn.ExecuteAsync(
            """
            INSERT INTO delegations (id, parent_session_id, title, status, created_at, updated_at, completed_at, kind, work_id, ended_reason)
            VALUES ('lost', 'parent', 'shell', 'cancelled', '2026-10-01', '2026-10-02', '2026-10-02', 'shell', 'sh-1', 'lost'),
                   ('done', 'parent', 'shell', 'completed', '2026-10-01', '2026-10-02', '2026-10-02', 'shell', 'sh-2', 'completed')
            """);

        await runner.ApplyMigrationsAsync(conn);

        var rows = (await conn.QueryAsync<(string Id, string? Reported)>("SELECT id, lost_reported_at FROM delegations ORDER BY id")).ToList();
        rows.ShouldBe([("done", null), ("lost", "2026-10-02")]);
    }

    [Fact]
    public async Task ApplyMigrationsAsync_SkipsAlreadyAppliedMigrations()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        // Apply once
        await runner.ApplyMigrationsAsync(conn);
        var countAfterFirst = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable}");

        // Apply again - should be idempotent (no duplicates, no error)
        await runner.ApplyMigrationsAsync(conn);
        var countAfterSecond = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable}");

        countAfterSecond.ShouldBe(countAfterFirst);
    }

    [Fact]
    public async Task ApplyMigrationsAsync_AppliesMigrationsInOrder()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await runner.ApplyMigrationsAsync(conn);

        var migrations = (await conn.QueryAsync<string>(
            $"SELECT ScriptName FROM {MigrationRunner.MainJournalTable} ORDER BY SchemaVersionId")).ToList();

        // Verify 001 comes first if there are multiple
        if (migrations.Count > 1)
        {
            string.Compare(migrations[0], migrations[1], StringComparison.Ordinal).ShouldBeLessThan(0);
        }

        migrations.ShouldNotBeEmpty();
        migrations.ShouldContain(m => m.EndsWith(".Migrations.001_initial_schema.sql", StringComparison.Ordinal));
    }

    // ── Segment filter tests ──────────────────────────────────────────────────

    [Fact]
    public async Task DefaultMigrationsSegment_DoesNotApplyAnalyticsMigrations()
    {
        // The main runner with default "Migrations" segment should only apply
        // resources whose dotted name contains "Migrations" as an exact segment.
        // "AnalyticsMigrations" is a DIFFERENT segment — not matched.
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory); // default "Migrations"

        await runner.ApplyMigrationsAsync(conn);

        var tables = (await conn.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")).ToList();

        // Analytics tables should NOT be created by the main runner
        tables.ShouldNotContain("token_events");
        tables.ShouldNotContain("session_snapshots");
        tables.ShouldNotContain("daily_rollups");
    }

    [Fact]
    public async Task AnalyticsMigrationsSegment_AppliesAnalyticsSchema()
    {
        // The analytics runner with "AnalyticsMigrations" segment should create
        // the three analytics tables and NOT the main app tables.
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = new MigrationRunner(factory, NullLogger<MigrationRunner>.Instance, "AnalyticsMigrations");

        await runner.ApplyMigrationsAsync(conn);

        var tables = (await conn.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")).ToList();

        tables.ShouldContain("token_events");
        tables.ShouldContain("session_snapshots");
        tables.ShouldContain("daily_rollups");

        // Main app tables should NOT be created by the analytics runner
        tables.ShouldNotContain("sessions");
        tables.ShouldNotContain("projects");
    }

    [Fact]
    public async Task SegmentMatchIsExact_NotSubstring()
    {
        // "Migrations" should not match "AnalyticsMigrations" — they are different dotted segments.
        // This test validates the exact-segment semantics of the filter.
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);

        // Main runner (segment = "Migrations")
        var mainRunner = CreateRunner(factory);
        await mainRunner.ApplyMigrationsAsync(conn);

        var mainMigrations = (await conn.QueryAsync<string>(
            $"SELECT ScriptName FROM {MigrationRunner.MainJournalTable} ORDER BY SchemaVersionId")).ToList();

        // All recorded migrations should be from the "Migrations" folder,
        // not from "AnalyticsMigrations"
        mainMigrations.ShouldAllBe(name => !name.Contains("analytics", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LegacyBridge_FullyMigratedLegacyJournal_SeedsDbUpJournalWithoutRerunningScripts()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await ApplyLegacyMigrationsThroughAsync(conn, null);
        var legacyCountBefore = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM _migrations");

        await runner.ApplyMigrationsAsync(conn);

        var journalScripts = (await conn.QueryAsync<string>(
            $"SELECT ScriptName FROM {MigrationRunner.MainJournalTable} ORDER BY SchemaVersionId")).ToList();
        journalScripts.Count.ShouldBe(legacyCountBefore);
        journalScripts.ShouldAllBe(name => name.Contains(".Migrations.", StringComparison.Ordinal));

        var legacyCountAfter = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM _migrations");
        legacyCountAfter.ShouldBe(legacyCountBefore);
    }

    [Fact]
    public async Task LegacyBridge_PoisonedLegacyJournalWithMissingProjects_ClearsLegacyJournalAndRebuilds()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await EnsureLegacyJournalAsync(conn);
        await conn.ExecuteAsync("INSERT INTO _migrations (name) VALUES ('001_initial_schema.sql')");

        await runner.ApplyMigrationsAsync(conn);

        var tables = (await conn.QueryAsync<string>(
            "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name")).ToList();
        tables.ShouldContain("projects");
        tables.ShouldContain("sessions");

        var legacyCount = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM _migrations");
        legacyCount.ShouldBe(0);

        var journalCount = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable}");
        journalCount.ShouldBe(MigrationRunner.LoadScripts("Migrations").Count);
    }

    [Fact]
    public async Task LegacyBridge_EmptyLegacyJournalWithLegacyWorkspaces_DropsLegacyTablesAndRebuilds()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await EnsureLegacyJournalAsync(conn);
        await conn.ExecuteAsync("CREATE TABLE workspaces (legacy_id TEXT PRIMARY KEY)");

        await runner.ApplyMigrationsAsync(conn);

        var columns = (await conn.QueryAsync<string>("SELECT name FROM pragma_table_info('workspaces')")).ToList();
        columns.ShouldContain("id");
        columns.ShouldContain("directory");
        columns.ShouldNotContain("legacy_id");

        var journalCount = await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {MigrationRunner.MainJournalTable}");
        journalCount.ShouldBe(MigrationRunner.LoadScripts("Migrations").Count);
    }

    [Fact]
    public async Task LegacyBridge_UnknownLegacyMigrationName_FailsClearly()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = CreateRunner(factory);

        await EnsureLegacyJournalAsync(conn);
        await conn.ExecuteAsync("CREATE TABLE projects (id TEXT PRIMARY KEY)");
        await conn.ExecuteAsync("INSERT INTO _migrations (name) VALUES ('999_unknown.sql')");

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => runner.ApplyMigrationsAsync(conn));
        ex.Message.ShouldContain("cannot be mapped to an embedded DbUp script");
    }

    [Fact]
    public async Task AnalyticsMigrationsSegment_UsesSeparateDbUpJournalAndLegacyBridge()
    {
        using var conn = CreateInMemoryConnection();
        var factory = new SingleConnectionFactory(conn);
        var runner = new MigrationRunner(
            factory,
            NullLogger<MigrationRunner>.Instance,
            "AnalyticsMigrations",
            AnalyticsMigrationRunner.AnalyticsJournalTable);

        var firstAnalyticsScript = MigrationRunner.LoadScripts("AnalyticsMigrations")[0];
        await EnsureLegacyJournalAsync(conn);
        await conn.ExecuteAsync(firstAnalyticsScript.Contents);
        await conn.ExecuteAsync(
            "INSERT INTO _migrations (name) VALUES (@Name)",
            new { Name = MigrationRunner.ExtractMigrationName(firstAnalyticsScript.Name) });

        await runner.ApplyMigrationsAsync(conn);

        var journalScripts = (await conn.QueryAsync<string>(
            $"SELECT ScriptName FROM {AnalyticsMigrationRunner.AnalyticsJournalTable} ORDER BY SchemaVersionId")).ToList();
        journalScripts.Count.ShouldBe(MigrationRunner.LoadScripts("AnalyticsMigrations").Count);
        journalScripts.ShouldAllBe(name => name.Contains(".AnalyticsMigrations.", StringComparison.Ordinal));
    }

    /// <summary>
    /// Adapter that always returns the same pre-opened in-memory connection.
    /// </summary>
    private sealed class SingleConnectionFactory(SqliteConnection connection) : IDbConnectionFactory
    {
        public System.Data.IDbConnection CreateConnection() => connection;
    }

    private static async Task ApplyLegacyMigrationsThroughAsync(SqliteConnection conn, string? lastMigrationName)
    {
        await EnsureLegacyJournalAsync(conn);

        var scripts = MigrationRunner.LoadScripts("Migrations");
        foreach (var script in scripts)
        {
            await conn.ExecuteAsync(script.Contents);
            await conn.ExecuteAsync(
                "INSERT INTO _migrations (name) VALUES (@Name)",
                new { Name = MigrationRunner.ExtractMigrationName(script.Name) });

            if (lastMigrationName is not null
                && string.Equals(MigrationRunner.ExtractMigrationName(script.Name), lastMigrationName, StringComparison.Ordinal))
            {
                break;
            }
        }
    }

    private static Task<int> EnsureLegacyJournalAsync(SqliteConnection conn)
        => conn.ExecuteAsync(
            """
            CREATE TABLE IF NOT EXISTS _migrations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL UNIQUE,
                applied_at TEXT NOT NULL DEFAULT (datetime('now'))
            )
            """);

    [Fact]
    public async Task Migration_079_backfills_last_activity_for_listed_sessions_from_their_newest_message()
    {
        using var conn = CreateInMemoryConnection();
        var runner = CreateRunner(new SingleConnectionFactory(conn));

        var scriptsThrough078 = MigrationRunner.LoadScripts("Migrations")
            .TakeWhile(script => string.CompareOrdinal(MigrationRunner.ExtractMigrationName(script.Name), "079") < 0)
            .ToList();
        scriptsThrough078.Select(script => MigrationRunner.ExtractMigrationName(script.Name)).ShouldContain("078_repeat_prompts.sql");
        foreach (var script in scriptsThrough078)
            await conn.ExecuteAsync(script.Contents);
        await SeedDbUpJournalAsync(conn, scriptsThrough078);

        await conn.ExecuteAsync(
            "INSERT INTO workspaces (id, directory, isolation_strategy, created_at, user_id) VALUES ('ws-1', '/tmp/proj', 'existing', '2026-01-01', 'local-user')");
        await conn.ExecuteAsync(
            "INSERT INTO instances (id, port, directory, url, status, created_at, user_id) VALUES ('inst-1', 0, '/tmp/proj', 'http://127.0.0.1:0', 'running', '2026-01-01', 'local-user')");
        // Sessions are written with .NET's "O" (7 decimals, Z); messages with an offset. The newest message wins only
        // when it's later than the session's creation.
        await conn.ExecuteAsync(
            """
            INSERT INTO sessions (id, workspace_id, instance_id, opencode_session_id, title, status, directory, created_at, user_id, parent_session_id, retention_status)
            VALUES ('talked', 'ws-1', 'inst-1', 'oc-1', 'Talked', 'idle', '/tmp/proj', '2026-12-11T14:38:29.7858500Z', 'local-user', NULL, 'active'),
                   ('quiet', 'ws-1', 'inst-1', 'oc-2', 'Quiet', 'idle', '/tmp/proj', '2026-12-11T15:00:00.0000000Z', 'local-user', NULL, 'active'),
                   ('archived', 'ws-1', 'inst-1', 'oc-3', 'Archived', 'idle', '/tmp/proj', '2026-12-01T09:00:00.0000000Z', 'local-user', NULL, 'archived'),
                   ('sub', 'ws-1', 'inst-1', 'oc-4', 'Sub', 'idle', '/tmp/proj', '2026-12-11T14:40:00.0000000Z', 'local-user', 'talked', 'active');
            INSERT INTO messages (id, session_id, role, parts_json, timestamp)
            VALUES ('m1', 'talked', 'user', '[]', '2026-12-11T16:10:00.1234567+00:00'),
                   ('m2', 'talked', 'assistant', '[]', '2026-12-11T16:12:30.5+00:00'),
                   ('m3', 'quiet', 'user', '[]', '2026-12-11T14:00:00+00:00'),
                   ('m4', 'sub', 'user', '[]', '2026-12-11T17:00:00+00:00');
            """);

        await runner.ApplyMigrationsAsync(conn);

        var rows = (await conn.QueryAsync<(string Id, string? At)>("SELECT id, last_activity_at FROM sessions ORDER BY id"))
            .ToDictionary(row => row.Id, row => row.At);
        rows["talked"].ShouldBe("2026-12-11T16:12:30.500Z");
        rows["quiet"].ShouldBe("2026-12-11T15:00:00.000Z");
        rows["archived"].ShouldBe("2026-12-01T09:00:00.000Z");
        rows["sub"].ShouldBeNull();
        (await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_sessions_user_project_last_activity'")).ShouldBe(1);
    }

    private static async Task SeedDbUpJournalAsync(SqliteConnection conn, IReadOnlyList<DbUp.Engine.SqlScript> scripts)
    {
        await conn.ExecuteAsync($$"""
            CREATE TABLE IF NOT EXISTS {{MigrationRunner.MainJournalTable}} (
                SchemaVersionId INTEGER PRIMARY KEY AUTOINCREMENT,
                ScriptName TEXT NOT NULL,
                Applied TEXT NOT NULL
            )
            """);

        foreach (var script in scripts)
        {
            await conn.ExecuteAsync(
                $"INSERT INTO {MigrationRunner.MainJournalTable} (ScriptName, Applied) VALUES (@ScriptName, datetime('now'))",
                new { ScriptName = script.Name });
        }
    }
}
