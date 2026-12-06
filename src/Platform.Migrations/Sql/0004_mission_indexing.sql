-- 0004_mission_indexing.sql
-- Adds per-mission indexing and public listing visibility control.

ALTER TABLE operations.missions
    ADD COLUMN allow_indexing BOOLEAN NOT NULL DEFAULT TRUE;

CREATE INDEX ix_missions_indexed_status_updated
    ON operations.missions (status, updated_at DESC, id DESC)
    WHERE allow_indexing = TRUE;
