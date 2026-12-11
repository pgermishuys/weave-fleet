-- Migration 079: when each session last had something happen (created, or a turn started). The sidebar's session tree
-- orders a project's sessions by it. Written as UTC 'yyyy-MM-ddTHH:mm:ss.fffZ'.
ALTER TABLE sessions ADD COLUMN last_activity_at TEXT;

-- Listed sessions start at the later of when they were created and their newest message. The two columns are written in
-- different ISO formats, so both are normalised before they're compared.
UPDATE sessions
SET last_activity_at = (
    SELECT MAX(
        COALESCE(strftime('%Y-%m-%dT%H:%M:%fZ', sessions.created_at), sessions.created_at),
        COALESCE(
            (SELECT COALESCE(strftime('%Y-%m-%dT%H:%M:%fZ', m.timestamp), '')
             FROM messages m
             WHERE m.session_id = sessions.id
             ORDER BY m.timestamp DESC
             LIMIT 1),
            ''))
)
WHERE parent_session_id IS NULL AND side_of_session_id IS NULL;

CREATE INDEX IF NOT EXISTS idx_sessions_user_project_last_activity
    ON sessions(user_id, project_id, last_activity_at DESC);
