# ADR 0003: Polymorphic Knowledge Registry, Normalization, and Graph Budgets

## Status
Accepted

## Context
Both `evidence` and `assessments` must reference polymorphic target entities (`node`, `relationship`, `evidence`, `assessment`) with full relational integrity, optimistic concurrency (`revision`), conservative key normalization, and cycle-safe bounded recursive CTE graph traversals.

## Decision
1. **Mission-Partitioned Knowledge Object Registry**:
   - Introduce `knowledge.knowledge_objects (id UUID PRIMARY KEY, kind TEXT NOT NULL CHECK (...), owner_id UUID NOT NULL, deleted_at TIMESTAMPTZ NULL)` with `mission_id UUID NOT NULL REFERENCES knowledge.missions(id)` (`0003_multi_mission_workspaces.sql`) so every node, relationship, evidence item, assessment, and message board entry is strictly isolated inside a mission workspace.
   - `nodes`, `relationships`, `evidence`, and `assessments` each reference `knowledge.knowledge_objects(id)` as their primary key / foreign key (via composite `(id, kind)` unique/FK constraints so a `node` row always matches `kind = 'node'`, etc.).
   - `evidence.target_id` and `assessments.target_id` reference `knowledge.knowledge_objects(id)` within the same `mission_id` with `ON DELETE RESTRICT`. This guarantees zero dangling polymorphic references and prevents cascading deletion of other agents' contributions.
2. **Conservative Normalization & SSRF-Safe URI Validation**:
   - `type`: trimmed, Unicode NFC, lowercased ASCII/invariant, validated against `^[a-z0-9][a-z0-9._:-]{0,63}$`.
   - `semantic_key`: trimmed (`string.Trim()`), Unicode NFC (`Normalize(NormalizationForm.FormC)`), preserving internal whitespace and case so distinct identifiers differing by case are not silently merged. Uniqueness is enforced on `(mission_id, type, semantic_key)` for non-tombstoned nodes.
   - `tags`: trimmed, Unicode NFC, lowercased, deduplicated, max 32 tags per object.
   - Source and JWKS URIs are validated via shared `PublicHttpUriAttribute.TryValidate` (`http`/`https` absolute URI, max 2048 characters, rejecting `localhost`, `.local`/`.internal`, loopback, link-local, and RFC 1918/private IP ranges).
3. **Stale Assessments**:
   - `assessments` store `(target_id, target_revision, value [0..1], reasoning)`.
   - Reads dynamically join or evaluate `is_stale = (target_current_revision > assessment.target_revision)` and database triggers/queries also maintain `is_stale` accuracy whenever target revision increments. Unique constraint on `(owner_id, target_id)` enforces one living assessment per author per target (updated via `PUT`/`POST` with optional `If-Match`).
4. **Bounded Graph Queries**:
   - Recursive CTEs (`WITH RECURSIVE`) track `path UUID[]` for cycle prevention (`NOT (next_id = ANY(path))`), enforce `depth <= maxDepth` (default 3, max 6), `frontier_fanout <= maxFanout` via `ROW_NUMBER() OVER (...)`, total visited work budget (`maxVisitedNodes`, default 100, max 500), edge count cap (`maxEdges`, default 250, max 1000), and PostgreSQL `SET LOCAL statement_timeout` (default 2000ms).
   - Responses include `truncated: bool`, `truncationReason`, and `nextCursor` where continuation is well-defined.
