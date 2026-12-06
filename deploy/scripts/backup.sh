#!/usr/bin/env bash
set -euo pipefail

# Encrypted PostgreSQL backup script for EweWatch Swarm deployment.
# Usage: BACKUP_PASSPHRASE_FILE=/run/secrets/backup_key ./backup.sh /var/backups/ewewatch

OUT_DIR="${1:-./backups}"
mkdir -p "$OUT_DIR"
STAMP="$(date -u +%Y%m%dT%H%M%SZ)"
PG_CONTAINER="${PG_CONTAINER:-$(docker ps -q -f name=ewewatch_postgres | head -n1)}"

if [ -z "$PG_CONTAINER" ]; then
  echo "ERROR: Could not locate running postgres container." >&2
  exit 1
fi

RAW_FILE="$OUT_DIR/ewewatch-${STAMP}.sql.gz"
ENC_FILE="${RAW_FILE}.enc"

echo "Dumping databases from container $PG_CONTAINER..."
docker exec "$PG_CONTAINER" pg_dumpall -U postgres --clean --if-exists | gzip -9 > "$RAW_FILE"

if [ -n "${BACKUP_PASSPHRASE_FILE:-}" ] && [ -f "$BACKUP_PASSPHRASE_FILE" ]; then
  openssl enc -aes-256-cbc -pbkdf2 -salt -in "$RAW_FILE" -out "$ENC_FILE" -pass "file:${BACKUP_PASSPHRASE_FILE}"
  rm -f "$RAW_FILE"
  sha256sum "$ENC_FILE" > "${ENC_FILE}.sha256"
  echo "Encrypted backup written to $ENC_FILE"
else
  sha256sum "$RAW_FILE" > "${RAW_FILE}.sha256"
  echo "WARNING: BACKUP_PASSPHRASE_FILE not set; unencrypted gzip backup written to $RAW_FILE"
fi
