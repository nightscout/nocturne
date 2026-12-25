#!/bin/sh
# Compose NOCTURNE_POSTGRES_URI from the web role pieces the chart sets, unless a URI
# is provided directly (Aspire/compose), and forward the CMD via "$@". Each piece is
# percent-encoded: the password comes from a Secret and can hold any character. The
# newlines at its end are not part of it, as for the API and the bootstrap Job. The pg
# client reads the database name with decodeURI, which leaves an encoded `;` or `@` as
# it is, and has no way to read a `?` or `#`.
if [ -z "${NOCTURNE_POSTGRES_URI:-}" ] && [ -n "${WEB_DB_PASSWORD:-}" ]; then
	NOCTURNE_POSTGRES_URI="$(NODE_OPTIONS= node -e '
		const { WEB_DB_USER, WEB_DB_PASSWORD, WEB_DB_HOST, WEB_DB_PORT, WEB_DB_NAME } = process.env;
		if (/[?#]/.test(WEB_DB_NAME)) throw new Error("WEB_DB_NAME must hold no ? or #");
		const user = encodeURIComponent(WEB_DB_USER || "nocturne_web");
		const password = encodeURIComponent(WEB_DB_PASSWORD.replace(/\n+$/, ""));
		const name = encodeURI(WEB_DB_NAME);
		const host = /^[^[].*:/.test(WEB_DB_HOST) ? `[${WEB_DB_HOST}]` : WEB_DB_HOST;
		process.stdout.write(`postgresql://${user}:${password}@${host}:${WEB_DB_PORT}/${name}`);
	')" || exit 1
	export NOCTURNE_POSTGRES_URI
fi
exec "$@"
