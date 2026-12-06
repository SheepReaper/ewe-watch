#!/bin/sh
set -eu

# Bootstrap least-privilege PostgreSQL databases and roles for EweWatch and Keycloak.
# Reads passwords from Docker secrets rather than baking credentials into images or compose files.

APP_PW="$(cat /run/secrets/db_app_password)"
KC_PW="$(cat /run/secrets/db_keycloak_password)"

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" <<-EOSQL
    DO \$\$
    BEGIN
        IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'ewewatch_app') THEN
            CREATE ROLE ewewatch_app LOGIN PASSWORD '${APP_PW}' NOSUPERUSER NOCREATEDB NOCREATEROLE;
        END IF;
        IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = 'keycloak_app') THEN
            CREATE ROLE keycloak_app LOGIN PASSWORD '${KC_PW}' NOSUPERUSER NOCREATEDB NOCREATEROLE;
        END IF;
    END
    \$\$;

    SELECT 'CREATE DATABASE ewewatch OWNER ewewatch_app'
    WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'ewewatch')\gexec

    SELECT 'CREATE DATABASE keycloak OWNER keycloak_app'
    WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'keycloak')\gexec

    REVOKE ALL ON DATABASE ewewatch FROM PUBLIC;
    REVOKE ALL ON DATABASE keycloak FROM PUBLIC;
    GRANT ALL PRIVILEGES ON DATABASE ewewatch TO ewewatch_app;
    GRANT ALL PRIVILEGES ON DATABASE keycloak TO keycloak_app;
EOSQL
