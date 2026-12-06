#!/bin/sh
set -eu

if [ -f /run/secrets/db_keycloak_password ]; then
  export KC_DB_PASSWORD="$(cat /run/secrets/db_keycloak_password)"
fi

if [ -f /run/secrets/kc_bootstrap_admin_password ]; then
  export KC_BOOTSTRAP_ADMIN_PASSWORD="$(cat /run/secrets/kc_bootstrap_admin_password)"
fi

exec /opt/keycloak/bin/kc.sh "$@"
