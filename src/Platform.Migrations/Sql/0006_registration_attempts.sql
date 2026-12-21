CREATE TABLE identity.registration_attempts (
    idempotency_key TEXT PRIMARY KEY,
    attempt_id UUID NOT NULL,
    request_fingerprint BYTEA NOT NULL,
    state TEXT NOT NULL CHECK (state IN ('pending', 'completed')),
    expires_at TIMESTAMPTZ NOT NULL
);

CREATE INDEX registration_attempts_expires_at_idx
    ON identity.registration_attempts (expires_at);
