#!/bin/sh
# Compose NOCTURNE_POSTGRES_URI from the web role pieces the chart sets, unless a URI
# is provided directly (Aspire/compose), and forward the CMD via "$@".
if [ -z "${NOCTURNE_POSTGRES_URI:-}" ] && [ -n "${WEB_DB_PASSWORD:-}" ]; then
	export NOCTURNE_POSTGRES_URI="postgresql://${WEB_DB_USER:-nocturne_web}:${WEB_DB_PASSWORD}@${WEB_DB_HOST}:${WEB_DB_PORT}/${WEB_DB_NAME}"
fi
exec "$@"
