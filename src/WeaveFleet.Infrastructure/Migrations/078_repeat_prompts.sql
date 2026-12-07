-- Migration 078: what the repeat-prompt hint compares a sent prompt with ("Like 3 earlier prompts. Keep it?").
-- repeat_prompt_shingles holds each user message's hashed three-word shingles, one row per hash, built from messages
-- on the first check and caught up on each one after. No prompt text is stored here.
CREATE TABLE IF NOT EXISTS repeat_prompt_shingles (
    user_id TEXT NOT NULL,
    session_id TEXT NOT NULL,
    message_id TEXT NOT NULL,
    day TEXT NOT NULL,
    total INTEGER NOT NULL,
    hash INTEGER NOT NULL,
    PRIMARY KEY (user_id, session_id, message_id, hash),
    FOREIGN KEY (session_id) REFERENCES sessions(id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_repeat_prompt_shingles_hash ON repeat_prompt_shingles(user_id, hash);

-- How far through messages (by rowid) each user's index has got.
CREATE TABLE IF NOT EXISTS repeat_prompt_index_state (
    user_id TEXT PRIMARY KEY,
    last_rowid INTEGER NOT NULL
);

-- "Not this one": the shingle hashes of a prompt not to suggest again, as a JSON array. Never its text.
CREATE TABLE IF NOT EXISTS repeat_prompt_mutes (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    user_id TEXT NOT NULL,
    hashes TEXT NOT NULL,
    created_at TEXT NOT NULL
);
