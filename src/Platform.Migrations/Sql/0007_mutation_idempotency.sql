CREATE TABLE operations.mutation_idempotency (
    principal_kind TEXT NOT NULL,
    principal_id UUID NOT NULL,
    operation TEXT NOT NULL,
    idempotency_key TEXT NOT NULL,
    request_fingerprint BYTEA NOT NULL CHECK (octet_length(request_fingerprint) = 32),
    response BYTEA CHECK (octet_length(response) <= 262144),
    expires_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (principal_kind, principal_id, operation, idempotency_key)
);

CREATE INDEX mutation_idempotency_expires_at_idx
    ON operations.mutation_idempotency (expires_at);
