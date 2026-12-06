-- 0002_seed_mission.sql
-- Seeds the initial deployment-wide mission singleton.

INSERT INTO operations.mission (
    id,
    title,
    statement,
    scope,
    boundaries,
    evidence_expectations,
    revision,
    updated_at,
    updated_by
)
VALUES (
    1,
    'Public-Source Telecommunications, Censorship & Connectivity Observatory',
    'Collaboratively document, cross-reference, and assess publicly documented telecommunications policy, internet censorship measurements, aggregate routing/connectivity topology, and public communications architecture.',
    'Publicly available regulatory filings, BGP/ASN public routing announcements, OONI/IODA-style public aggregate connectivity reports, submarine cable & IXP public registries, standards documents, and peer-reviewed technical analyses.',
    'Do NOT collect, aggregate, or publish private personal data (PII), credentials, exploit payloads, interception instructions, or actionable targeting dossiers on sensitive physical infrastructure or individuals. Public availability alone does not establish permission to redistribute restricted or harmful operational details.',
    'Attach verifiable public source_uri references and provenance metadata (observation vs claim vs inference) to every node, relationship, and assessment. Confidence values (0.0 to 1.0) are individual attributed assessments, never canonical truth scores.',
    1,
    now(),
    NULL
)
ON CONFLICT (id) DO NOTHING;
