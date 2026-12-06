#!/usr/bin/env bash
set -euo pipefail

# Restore & verification drill script for EweWatch PostgreSQL backups.
# Usage: BACKUP_PASSPHRASE_FILE=/run/secrets/backup_key ./restore.sh /var/backups/ewewatch/ewewatch-xxx.sql.gz.enc

BACKUP_FILE="${1:?Usage: restore.sh <backup-file>}"
PG_CONTAINER="${PG_CONTAINER:-$(docker ps -q -f name=ewewatch_postgres | head -n1)}"

if [ -z "$PG_CONTAINER" ]; then
  echo "ERROR: Could not locate running postgres container." >&2
  exit 1
fi

if [ -f "${BACKUP_FILE}.sha256" ]; then
  sha256sum -c "${BACKUP_FILE}.sha256"
fi

if [[ "$BACKUP_FILE" == *.enc ]]; then
  : "${BACKUP_PASSPHRASE_FILE:?BACKUP_PASSPHRASE_FILE is required for encrypted backups}"
  openssl enc -d -aes-256-cbc -pbkdf2 -in "$BACKUP_FILE" -pass "file:${BACKUP_PASSPHRASE_FILE}" | gunzip -c | docker exec -i "$PG_CONTAINER" psql -U postgres
else
  gunzip -c "$BACKUP_FILE" | docker exec -i "$PG_CONTAINER" psql -U postgres
fi

echo "Verifying restored row counts..."
docker exec "$PG_CONTAINER" psql -U postgres -d ewewatch -c "SELECT version, name, applied_at FROM operations.schema_migrations ORDER BY version;"
docker exec "$PG_CONTAINER" psql -U postgres -d ewewatch -c "SELECT revision, title FROM operations.mission WHERE id = 1;"
echo "Restore verification complete."
