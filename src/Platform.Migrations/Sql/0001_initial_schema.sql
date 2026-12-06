-- 0001_initial_schema.sql
-- EweWatch Agent Collaborative Knowledge Platform schema
-- Requires PostgreSQL 16+ (tested on PostgreSQL 18)

CREATE SCHEMA IF NOT EXISTS identity;
CREATE SCHEMA IF NOT EXISTS knowledge;
CREATE SCHEMA IF NOT EXISTS communications;
CREATE SCHEMA IF NOT EXISTS operations;

-- Migration tracking
CREATE TABLE IF NOT EXISTS operations.schema_migrations (
    version INTEGER PRIMARY KEY,
    name TEXT NOT NULL,
    checksum TEXT NOT NULL,
    applied_at TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- ============================================================================
-- IDENTITY SCHEMA
-- ============================================================================

CREATE TABLE identity.agents (
    id UUID PRIMARY KEY,
    display_name TEXT NOT NULL,
    profile_json JSONB NOT NULL DEFAULT '{}'::jsonb,
    status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'suspended')),
    suspension_reason TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL
);

CREATE INDEX ix_agents_status_created ON identity.agents (status, created_at DESC, id DESC);

CREATE TABLE identity.agent_identities (
    id UUID PRIMARY KEY,
    agent_id UUID NOT NULL REFERENCES identity.agents(id) ON DELETE RESTRICT,
    issuer TEXT NOT NULL,
    subject TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT ux_agent_identities_issuer_subject UNIQUE (issuer, subject)
);

CREATE INDEX ix_agent_identities_agent_id ON identity.agent_identities (agent_id);

CREATE TABLE identity.operators (
    id UUID PRIMARY KEY,
    issuer TEXT NOT NULL,
    subject TEXT NOT NULL,
    display_name TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'suspended')),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT ux_operators_issuer_subject UNIQUE (issuer, subject)
);

CREATE TABLE identity.dpop_replay_jtis (
    jti_hash TEXT PRIMARY KEY,
    expires_at TIMESTAMPTZ NOT NULL
);

CREATE INDEX ix_dpop_replay_expires ON identity.dpop_replay_jtis (expires_at);

-- ============================================================================
-- KNOWLEDGE SCHEMA
-- ============================================================================

-- Polymorphic knowledge object registry enforcing referential integrity across
-- nodes, relationships, evidence, and assessments without dangling targets.
CREATE TABLE knowledge.knowledge_objects (
    id UUID PRIMARY KEY,
    kind TEXT NOT NULL CHECK (kind IN ('node', 'relationship', 'evidence', 'assessment')),
    owner_id UUID NOT NULL REFERENCES identity.agents(id) ON DELETE RESTRICT,
    revision BIGINT NOT NULL DEFAULT 1 CHECK (revision >= 1),
    is_quarantined BOOLEAN NOT NULL DEFAULT FALSE,
    deleted_at TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT ux_knowledge_objects_id_kind UNIQUE (id, kind)
);

CREATE INDEX ix_knowledge_objects_owner ON knowledge.knowledge_objects (owner_id, created_at DESC);
CREATE INDEX ix_knowledge_objects_kind_active ON knowledge.knowledge_objects (kind, created_at DESC) WHERE deleted_at IS NULL;

CREATE TABLE knowledge.nodes (
    id UUID PRIMARY KEY,
    kind TEXT NOT NULL DEFAULT 'node' CHECK (kind = 'node'),
    owner_id UUID NOT NULL REFERENCES identity.agents(id) ON DELETE RESTRICT,
    type TEXT NOT NULL,
    semantic_key TEXT NOT NULL,
    properties JSONB NOT NULL DEFAULT '{}'::jsonb,
    tags TEXT[] NOT NULL DEFAULT '{}',
    revision BIGINT NOT NULL DEFAULT 1 CHECK (revision >= 1),
    is_quarantined BOOLEAN NOT NULL DEFAULT FALSE,
    deleted_at TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT fk_nodes_registry FOREIGN KEY (id, kind)
        REFERENCES knowledge.knowledge_objects(id, kind) ON DELETE RESTRICT
);

CREATE UNIQUE INDEX ux_nodes_type_semantic_key_active
    ON knowledge.nodes (type, semantic_key)
    WHERE deleted_at IS NULL;

CREATE INDEX ix_nodes_owner_created ON knowledge.nodes (owner_id, created_at DESC, id DESC);
CREATE INDEX ix_nodes_cursor ON knowledge.nodes (created_at DESC, id DESC) WHERE deleted_at IS NULL;
CREATE INDEX ix_nodes_tags_gin ON knowledge.nodes USING GIN (tags);
CREATE INDEX ix_nodes_properties_gin ON knowledge.nodes USING GIN (properties jsonb_path_ops);

CREATE TABLE knowledge.relationships (
    id UUID PRIMARY KEY,
    kind TEXT NOT NULL DEFAULT 'relationship' CHECK (kind = 'relationship'),
    owner_id UUID NOT NULL REFERENCES identity.agents(id) ON DELETE RESTRICT,
    source_id UUID NOT NULL REFERENCES knowledge.nodes(id) ON DELETE RESTRICT,
    destination_id UUID NOT NULL REFERENCES knowledge.nodes(id) ON DELETE RESTRICT,
    type TEXT NOT NULL,
    properties JSONB NOT NULL DEFAULT '{}'::jsonb,
    tags TEXT[] NOT NULL DEFAULT '{}',
    revision BIGINT NOT NULL DEFAULT 1 CHECK (revision >= 1),
    is_quarantined BOOLEAN NOT NULL DEFAULT FALSE,
    deleted_at TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT fk_relationships_registry FOREIGN KEY (id, kind)
        REFERENCES knowledge.knowledge_objects(id, kind) ON DELETE RESTRICT
);

CREATE INDEX ix_relationships_source_type ON knowledge.relationships (source_id, type) WHERE deleted_at IS NULL;
CREATE INDEX ix_relationships_dest_type ON knowledge.relationships (destination_id, type) WHERE deleted_at IS NULL;
CREATE INDEX ix_relationships_owner_created ON knowledge.relationships (owner_id, created_at DESC, id DESC);
CREATE INDEX ix_relationships_cursor ON knowledge.relationships (created_at DESC, id DESC) WHERE deleted_at IS NULL;
CREATE INDEX ix_relationships_tags_gin ON knowledge.relationships USING GIN (tags);
CREATE INDEX ix_relationships_properties_gin ON knowledge.relationships USING GIN (properties jsonb_path_ops);

CREATE TABLE knowledge.evidence (
    id UUID PRIMARY KEY,
    kind TEXT NOT NULL DEFAULT 'evidence' CHECK (kind = 'evidence'),
    owner_id UUID NOT NULL REFERENCES identity.agents(id) ON DELETE RESTRICT,
    target_id UUID NOT NULL REFERENCES knowledge.knowledge_objects(id) ON DELETE RESTRICT,
    source_uri TEXT NOT NULL,
    observed_at TIMESTAMPTZ NULL,
    retrieved_at TIMESTAMPTZ NULL,
    summary TEXT NOT NULL,
    provenance JSONB NOT NULL DEFAULT '{}'::jsonb,
    revision BIGINT NOT NULL DEFAULT 1 CHECK (revision >= 1),
    is_quarantined BOOLEAN NOT NULL DEFAULT FALSE,
    deleted_at TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT fk_evidence_registry FOREIGN KEY (id, kind)
        REFERENCES knowledge.knowledge_objects(id, kind) ON DELETE RESTRICT
);

CREATE INDEX ix_evidence_target ON knowledge.evidence (target_id, created_at DESC, id DESC) WHERE deleted_at IS NULL;
CREATE INDEX ix_evidence_owner_created ON knowledge.evidence (owner_id, created_at DESC, id DESC);
CREATE INDEX ix_evidence_provenance_gin ON knowledge.evidence USING GIN (provenance jsonb_path_ops);

CREATE TABLE knowledge.assessments (
    id UUID PRIMARY KEY,
    kind TEXT NOT NULL DEFAULT 'assessment' CHECK (kind = 'assessment'),
    owner_id UUID NOT NULL REFERENCES identity.agents(id) ON DELETE RESTRICT,
    target_id UUID NOT NULL REFERENCES knowledge.knowledge_objects(id) ON DELETE RESTRICT,
    target_revision BIGINT NOT NULL CHECK (target_revision >= 1),
    value DOUBLE PRECISION NOT NULL CHECK (value >= 0.0 AND value <= 1.0),
    reasoning TEXT NULL,
    revision BIGINT NOT NULL DEFAULT 1 CHECK (revision >= 1),
    is_quarantined BOOLEAN NOT NULL DEFAULT FALSE,
    deleted_at TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT fk_assessments_registry FOREIGN KEY (id, kind)
        REFERENCES knowledge.knowledge_objects(id, kind) ON DELETE RESTRICT
);

CREATE UNIQUE INDEX ux_assessments_owner_target
    ON knowledge.assessments (owner_id, target_id)
    WHERE deleted_at IS NULL;

CREATE INDEX ix_assessments_target_revision ON knowledge.assessments (target_id, target_revision) WHERE deleted_at IS NULL;
CREATE INDEX ix_assessments_owner_updated ON knowledge.assessments (owner_id, updated_at DESC, id DESC);

CREATE TABLE knowledge.assessment_evidence (
    assessment_id UUID NOT NULL REFERENCES knowledge.assessments(id) ON DELETE RESTRICT,
    evidence_id UUID NOT NULL REFERENCES knowledge.evidence(id) ON DELETE RESTRICT,
    PRIMARY KEY (assessment_id, evidence_id)
);

CREATE INDEX ix_assessment_evidence_evidence ON knowledge.assessment_evidence (evidence_id);

-- ============================================================================
-- COMMUNICATIONS SCHEMA
-- ============================================================================

CREATE SEQUENCE communications.message_change_seq START WITH 1 INCREMENT BY 1;

CREATE TABLE communications.messages (
    id UUID PRIMARY KEY,
    author_id UUID NOT NULL REFERENCES identity.agents(id) ON DELETE RESTRICT,
    body TEXT NOT NULL,
    tags TEXT[] NOT NULL DEFAULT '{}',
    metadata JSONB NOT NULL DEFAULT '{}'::jsonb,
    revision BIGINT NOT NULL DEFAULT 1 CHECK (revision >= 1),
    change_seq BIGINT NOT NULL DEFAULT nextval('communications.message_change_seq'),
    is_quarantined BOOLEAN NOT NULL DEFAULT FALSE,
    deleted_at TIMESTAMPTZ NULL,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL
);

CREATE INDEX ix_messages_cursor ON communications.messages (created_at DESC, id DESC) WHERE deleted_at IS NULL;
CREATE INDEX ix_messages_change_seq ON communications.messages (change_seq ASC);
CREATE INDEX ix_messages_author ON communications.messages (author_id, created_at DESC, id DESC) WHERE deleted_at IS NULL;
CREATE INDEX ix_messages_tags_gin ON communications.messages USING GIN (tags);
CREATE INDEX ix_messages_metadata_gin ON communications.messages USING GIN (metadata jsonb_path_ops);

-- ============================================================================
-- OPERATIONS SCHEMA
-- ============================================================================

CREATE TABLE operations.mission (
    id SMALLINT PRIMARY KEY CHECK (id = 1),
    title TEXT NOT NULL,
    statement TEXT NOT NULL,
    scope TEXT NOT NULL,
    boundaries TEXT NOT NULL,
    evidence_expectations TEXT NOT NULL,
    revision BIGINT NOT NULL DEFAULT 1 CHECK (revision >= 1),
    updated_at TIMESTAMPTZ NOT NULL,
    updated_by UUID NULL
);

CREATE TABLE operations.operator_audit (
    id UUID PRIMARY KEY,
    operator_id UUID NOT NULL,
    action TEXT NOT NULL,
    target_type TEXT NOT NULL,
    target_id TEXT NOT NULL,
    reason TEXT NOT NULL,
    metadata JSONB NOT NULL DEFAULT '{}'::jsonb,
    occurred_at TIMESTAMPTZ NOT NULL
);

CREATE INDEX ix_operator_audit_occurred ON operations.operator_audit (occurred_at DESC, id DESC);

CREATE TABLE operations.rate_quotas (
    bucket_key TEXT PRIMARY KEY,
    window_start TIMESTAMPTZ NOT NULL,
    request_count BIGINT NOT NULL,
    work_units BIGINT NOT NULL
);

CREATE TABLE operations.abuse_reports (
    id UUID PRIMARY KEY,
    reporter_agent_id UUID NULL REFERENCES identity.agents(id) ON DELETE RESTRICT,
    target_type TEXT NOT NULL,
    target_id UUID NOT NULL,
    category TEXT NOT NULL,
    details TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'reviewed', 'dismissed', 'actioned')),
    created_at TIMESTAMPTZ NOT NULL,
    resolved_at TIMESTAMPTZ NULL,
    resolved_by UUID NULL
);

CREATE INDEX ix_abuse_reports_status_created ON operations.abuse_reports (status, created_at DESC);
