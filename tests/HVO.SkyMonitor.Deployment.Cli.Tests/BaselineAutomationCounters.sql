-- Baseline automation definitions and revisions used by the counter carry tests.
CREATE TABLE IF NOT EXISTS automation_definitions (
    definition_id TEXT PRIMARY KEY CHECK (length(definition_id) BETWEEN 1 AND 64),
    name TEXT NOT NULL CHECK (length(name) BETWEEN 1 AND 96),
    enabled INTEGER NOT NULL CHECK (enabled IN (0, 1)),
    task_kind TEXT NOT NULL CHECK (length(task_kind) BETWEEN 1 AND 64),
    task_target TEXT NOT NULL CHECK (length(task_target) BETWEEN 1 AND 128),
    trigger_kind TEXT NOT NULL CHECK (length(trigger_kind) BETWEEN 1 AND 64),
    trigger_interval INTEGER NOT NULL CHECK (trigger_interval > 0),
    trigger_epoch_unix_ms INTEGER NOT NULL,
    version INTEGER NOT NULL CHECK (version > 0),
    revision_sha256 TEXT NOT NULL CHECK (length(revision_sha256) = 64),
    updated_unix_ms INTEGER NOT NULL,
    actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 256),
    reason TEXT CHECK (reason IS NULL OR length(reason) <= 512),
    source_window_json TEXT
) STRICT;

CREATE TABLE IF NOT EXISTS automation_definition_revisions (
    sequence INTEGER PRIMARY KEY AUTOINCREMENT,
    definition_id TEXT NOT NULL CHECK (length(definition_id) BETWEEN 1 AND 64),
    version INTEGER NOT NULL CHECK (version > 0),
    revision_sha256 TEXT NOT NULL CHECK (length(revision_sha256) = 64),
    definition_json TEXT NOT NULL,
    removed INTEGER NOT NULL CHECK (removed IN (0, 1)),
    recorded_unix_ms INTEGER NOT NULL,
    actor TEXT NOT NULL CHECK (length(actor) BETWEEN 1 AND 256),
    reason TEXT CHECK (reason IS NULL OR length(reason) <= 512)
) STRICT;
CREATE UNIQUE INDEX IF NOT EXISTS ux_automation_revisions_version
    ON automation_definition_revisions(definition_id, version);
