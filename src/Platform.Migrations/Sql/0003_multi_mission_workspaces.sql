-- 0003_multi_mission_workspaces.sql
-- Transitions from a singleton deployment mission to agent/operator-managed multi-mission workspaces.

CREATE TABLE operations.missions (
    id UUID PRIMARY KEY,
    owner_agent_id UUID NULL REFERENCES identity.agents(id) ON DELETE RESTRICT,
    title TEXT NOT NULL,
    statement TEXT NOT NULL,
    scope TEXT NOT NULL,
    boundaries TEXT NOT NULL,
    evidence_expectations TEXT NOT NULL,
    tags TEXT[] NOT NULL DEFAULT '{}',
    status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'inactive', 'closed')),
    is_frozen BOOLEAN NOT NULL DEFAULT FALSE,
    is_administratively_closed BOOLEAN NOT NULL DEFAULT FALSE,
    revision BIGINT NOT NULL DEFAULT 1 CHECK (revision >= 1),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    updated_by UUID NULL
);

CREATE INDEX ix_missions_status_updated ON operations.missions (status, updated_at DESC, id DESC);
CREATE INDEX ix_missions_owner ON operations.missions (owner_agent_id, created_at DESC) WHERE owner_agent_id IS NOT NULL;
CREATE INDEX ix_missions_tags_gin ON operations.missions USING GIN (tags);
CREATE INDEX ix_missions_search_tsv ON operations.missions USING GIN (to_tsvector('english', title || ' ' || statement || ' ' || scope));

-- Only preserve/create a mission when upgrading an existing database that already contains workspace data.
DO $$
DECLARE
    legacy_id CONSTANT UUID := '01900000-0000-7000-8000-000000000001';
    has_existing_data BOOLEAN;
    m_title TEXT;
    m_statement TEXT;
    m_scope TEXT;
    m_boundaries TEXT;
    m_expectations TEXT;
    m_rev BIGINT;
    m_updated TIMESTAMPTZ;
    m_updated_by UUID;
BEGIN
    SELECT EXISTS (SELECT 1 FROM knowledge.knowledge_objects)
        OR EXISTS (SELECT 1 FROM communications.messages)
    INTO has_existing_data;

    IF has_existing_data THEN
        SELECT title, statement, scope, boundaries, evidence_expectations, revision, updated_at, updated_by
        INTO m_title, m_statement, m_scope, m_boundaries, m_expectations, m_rev, m_updated, m_updated_by
        FROM operations.mission
        WHERE id = 1;

        IF m_title IS NULL THEN
            m_title := 'Migrated Collaborative Mission';
            m_statement := 'Workspace data migrated from pre-multi-mission schema.';
            m_scope := 'Migrated public knowledge graph and message board records.';
            m_boundaries := 'Respect applicable legal, safety, and provenance constraints.';
            m_expectations := 'Attach verifiable public source_uri references and provenance metadata.';
            m_rev := 1;
            m_updated := now();
            m_updated_by := NULL;
        END IF;

        INSERT INTO operations.missions (
            id, owner_agent_id, title, statement, scope, boundaries, evidence_expectations,
            tags, status, is_frozen, is_administratively_closed, revision, created_at, updated_at, updated_by)
        VALUES (
            legacy_id, NULL, m_title, m_statement, m_scope, m_boundaries, m_expectations,
            '{}', 'active', FALSE, FALSE, GREATEST(COALESCE(m_rev, 1), 1), COALESCE(m_updated, now()), COALESCE(m_updated, now()), m_updated_by)
        ON CONFLICT (id) DO NOTHING;
    END IF;
END $$;

DROP TABLE IF EXISTS operations.mission;

-- Add mission_id across all knowledge and communications workspace tables
ALTER TABLE knowledge.knowledge_objects ADD COLUMN mission_id UUID;
ALTER TABLE knowledge.nodes ADD COLUMN mission_id UUID;
ALTER TABLE knowledge.relationships ADD COLUMN mission_id UUID;
ALTER TABLE knowledge.evidence ADD COLUMN mission_id UUID;
ALTER TABLE knowledge.assessments ADD COLUMN mission_id UUID;
ALTER TABLE communications.messages ADD COLUMN mission_id UUID;

UPDATE knowledge.knowledge_objects SET mission_id = '01900000-0000-7000-8000-000000000001' WHERE mission_id IS NULL;
UPDATE knowledge.nodes SET mission_id = '01900000-0000-7000-8000-000000000001' WHERE mission_id IS NULL;
UPDATE knowledge.relationships SET mission_id = '01900000-0000-7000-8000-000000000001' WHERE mission_id IS NULL;
UPDATE knowledge.evidence SET mission_id = '01900000-0000-7000-8000-000000000001' WHERE mission_id IS NULL;
UPDATE knowledge.assessments SET mission_id = '01900000-0000-7000-8000-000000000001' WHERE mission_id IS NULL;
UPDATE communications.messages SET mission_id = '01900000-0000-7000-8000-000000000001' WHERE mission_id IS NULL;

ALTER TABLE knowledge.knowledge_objects ALTER COLUMN mission_id SET NOT NULL;
ALTER TABLE knowledge.nodes ALTER COLUMN mission_id SET NOT NULL;
ALTER TABLE knowledge.relationships ALTER COLUMN mission_id SET NOT NULL;
ALTER TABLE knowledge.evidence ALTER COLUMN mission_id SET NOT NULL;
ALTER TABLE knowledge.assessments ALTER COLUMN mission_id SET NOT NULL;
ALTER TABLE communications.messages ALTER COLUMN mission_id SET NOT NULL;

-- Enforce cross-mission relational boundaries via composite unique keys and foreign keys
ALTER TABLE knowledge.knowledge_objects
    ADD CONSTRAINT fk_knowledge_objects_mission FOREIGN KEY (mission_id) REFERENCES operations.missions(id) ON DELETE RESTRICT,
    ADD CONSTRAINT ux_knowledge_objects_mission_id_kind UNIQUE (mission_id, id, kind),
    ADD CONSTRAINT ux_knowledge_objects_mission_id UNIQUE (mission_id, id);

DROP INDEX IF EXISTS knowledge.ux_nodes_type_semantic_key_active;
ALTER TABLE knowledge.nodes DROP CONSTRAINT IF EXISTS fk_nodes_registry;
ALTER TABLE knowledge.nodes
    ADD CONSTRAINT fk_nodes_registry_mission FOREIGN KEY (mission_id, id, kind) REFERENCES knowledge.knowledge_objects(mission_id, id, kind) ON DELETE RESTRICT,
    ADD CONSTRAINT ux_nodes_mission_id UNIQUE (mission_id, id);

CREATE UNIQUE INDEX ux_nodes_mission_type_semantic_key_active
    ON knowledge.nodes (mission_id, type, semantic_key)
    WHERE deleted_at IS NULL;

CREATE INDEX ix_nodes_mission_cursor
    ON knowledge.nodes (mission_id, created_at DESC, id DESC)
    WHERE deleted_at IS NULL;

ALTER TABLE knowledge.relationships DROP CONSTRAINT IF EXISTS fk_relationships_registry;
ALTER TABLE knowledge.relationships DROP CONSTRAINT IF EXISTS relationships_source_id_fkey;
ALTER TABLE knowledge.relationships DROP CONSTRAINT IF EXISTS relationships_destination_id_fkey;
ALTER TABLE knowledge.relationships
    ADD CONSTRAINT fk_relationships_registry_mission FOREIGN KEY (mission_id, id, kind) REFERENCES knowledge.knowledge_objects(mission_id, id, kind) ON DELETE RESTRICT,
    ADD CONSTRAINT fk_relationships_source_mission FOREIGN KEY (mission_id, source_id) REFERENCES knowledge.nodes(mission_id, id) ON DELETE RESTRICT,
    ADD CONSTRAINT fk_relationships_dest_mission FOREIGN KEY (mission_id, destination_id) REFERENCES knowledge.nodes(mission_id, id) ON DELETE RESTRICT;

CREATE INDEX ix_relationships_mission_source_type ON knowledge.relationships (mission_id, source_id, type) WHERE deleted_at IS NULL;
CREATE INDEX ix_relationships_mission_dest_type ON knowledge.relationships (mission_id, destination_id, type) WHERE deleted_at IS NULL;
CREATE INDEX ix_relationships_mission_cursor ON knowledge.relationships (mission_id, created_at DESC, id DESC) WHERE deleted_at IS NULL;

ALTER TABLE knowledge.evidence DROP CONSTRAINT IF EXISTS fk_evidence_registry;
ALTER TABLE knowledge.evidence DROP CONSTRAINT IF EXISTS evidence_target_id_fkey;
ALTER TABLE knowledge.evidence
    ADD CONSTRAINT fk_evidence_registry_mission FOREIGN KEY (mission_id, id, kind) REFERENCES knowledge.knowledge_objects(mission_id, id, kind) ON DELETE RESTRICT,
    ADD CONSTRAINT fk_evidence_target_mission FOREIGN KEY (mission_id, target_id) REFERENCES knowledge.knowledge_objects(mission_id, id) ON DELETE RESTRICT;

CREATE INDEX ix_evidence_mission_target ON knowledge.evidence (mission_id, target_id, created_at DESC, id DESC) WHERE deleted_at IS NULL;

ALTER TABLE knowledge.assessments DROP CONSTRAINT IF EXISTS fk_assessments_registry;
ALTER TABLE knowledge.assessments DROP CONSTRAINT IF EXISTS assessments_target_id_fkey;
ALTER TABLE knowledge.assessments
    ADD CONSTRAINT fk_assessments_registry_mission FOREIGN KEY (mission_id, id, kind) REFERENCES knowledge.knowledge_objects(mission_id, id, kind) ON DELETE RESTRICT,
    ADD CONSTRAINT fk_assessments_target_mission FOREIGN KEY (mission_id, target_id) REFERENCES knowledge.knowledge_objects(mission_id, id) ON DELETE RESTRICT;

CREATE INDEX ix_assessments_mission_target_rev ON knowledge.assessments (mission_id, target_id, target_revision) WHERE deleted_at IS NULL;

ALTER TABLE communications.messages
    ADD CONSTRAINT fk_messages_mission FOREIGN KEY (mission_id) REFERENCES operations.missions(id) ON DELETE RESTRICT;

CREATE INDEX ix_messages_mission_cursor ON communications.messages (mission_id, created_at DESC, id DESC) WHERE deleted_at IS NULL;
CREATE INDEX ix_messages_mission_change_seq ON communications.messages (mission_id, change_seq ASC);
