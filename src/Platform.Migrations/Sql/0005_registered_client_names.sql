CREATE TABLE identity.registered_client_names (
    issuer TEXT NOT NULL,
    client_id TEXT NOT NULL,
    client_name TEXT NOT NULL,
    PRIMARY KEY (issuer, client_id)
);
