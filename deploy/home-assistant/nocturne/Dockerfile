# Nocturne as a Home Assistant app: PostgreSQL, the API, the web app and Caddy in one container,
# because an app is one container. The API and the web app are taken from their published images,
# so the app runs the same build as the compose bundle of the same tag.
ARG BUILD_FROM
ARG BUILD_ARCH
ARG NOCTURNE_IMAGES=ghcr.io/nightscout/nocturne
ARG NOCTURNE_TAG=latest
# The app of the release the database baseline names, or the base image when no app of that
# release exists. The API upgrades a database only from that release, and the app store offers only
# the newest one, so the app carries that release's API to bring an older database up to it.
ARG BASELINE_APP=${BUILD_FROM}

FROM ${NOCTURNE_IMAGES}/nocturne-api:${NOCTURNE_TAG} AS api
FROM ${NOCTURNE_IMAGES}/nocturne-web:${NOCTURNE_TAG} AS web
FROM docker.io/library/caddy:2 AS caddy

# The web image runs on musl, and its native modules (the report image canvas) only load there,
# so its production dependencies are installed again for glibc from the same lockfile, with the
# pnpm the web image installs them with. The workspace uses pnpm's global virtual store:
# node_modules holds relative links into the store, so the workspace and the store are installed
# at the paths the final image keeps them at.
FROM docker.io/library/node:24-trixie-slim AS webapp
RUN npm install -g pnpm@11.5.0
COPY --from=web /app /opt/nocturne/web
WORKDIR /opt/nocturne/web
RUN find . -name node_modules -type d -prune -exec rm -rf {} + \
    && pnpm install --prod --frozen-lockfile --filter '@nocturne/app...' --store-dir /usr/local/share/pnpm
WORKDIR /opt/nocturne/web/packages/app
# Dockerfile.web's check of the imports the server makes, copied from it by the publisher.
RUN node -e "import('zod'); import('@nocturne/bridge'); import('./server-compression.js'); import('./server-origin-warning.js'); import('./server-imports.js').then((m) => m.assertServerImportsResolve()); import('@napi-rs/canvas').then((c) => c.createCanvas(2, 2).toBuffer('image/png')); import('./build/report-image-worker/worker.mjs')"

# /baseline holds that API, the settings template it reads, and its .NET when this app has no
# runtime of that major version. It is empty over the base image.
FROM ${BASELINE_APP} AS baseline-app
ARG BASELINE_APP
ARG BUILD_FROM
COPY --from=api /usr/share/dotnet/shared/Microsoft.AspNetCore.App /tmp/runtimes
RUN set -eux; \
    install -d /baseline; \
    [ "$BASELINE_APP" != "$BUILD_FROM" ] || exit 0; \
    mv /opt/nocturne/api /baseline/api; \
    install -d /baseline/settings; \
    cp /usr/share/nocturne/api.env /usr/share/nocturne/secrets /usr/share/nocturne/variables /baseline/settings/; \
    major=$(ls /usr/share/dotnet/shared/Microsoft.AspNetCore.App | cut -d. -f1); \
    ls /tmp/runtimes | grep -q "^$major\." || mv /usr/share/dotnet /baseline/dotnet

FROM ${BUILD_FROM}
ARG BUILD_ARCH
ARG BUILD_VERSION
ARG GIT_COMMIT=""
ARG BUILD_DATE=""

# A failed init stops the container, so the log ends with its reason. s6-rc waits for each service
# to stop, the API before Postgres, within the app's timeout in config.yaml.
ENV LANG=C.UTF-8 \
    DOTNET_ROOT=/usr/share/dotnet \
    S6_BEHAVIOUR_IF_STAGE2_FAILS=2 \
    S6_CMD_WAIT_FOR_SERVICES_MAXTIME=0

# PostgreSQL comes from its own repository, at the compose bundle's major version: a database
# directory opens only with the major version that made it, so the version cannot follow the base
# image's. en_US.UTF-8 is the locale the postgres image of the compose bundle makes its database
# with, so text sorts the same.
RUN set -eux; \
    export DEBIAN_FRONTEND=noninteractive; \
    apt-get update; \
    apt-get install -y --no-install-recommends ca-certificates curl gnupg openssl tzdata locales \
        libicu76 libssl3t64 zlib1g libstdc++6 libgcc-s1; \
    sed -i 's/^# *\(en_US.UTF-8 UTF-8\)/\1/' /etc/locale.gen; \
    locale-gen; \
    install -d /usr/share/postgresql-common/pgdg; \
    curl -fsSL -o /usr/share/postgresql-common/pgdg/apt.postgresql.org.asc https://www.postgresql.org/media/keys/ACCC4CF8.asc; \
    . /etc/os-release; \
    echo "deb [signed-by=/usr/share/postgresql-common/pgdg/apt.postgresql.org.asc] https://apt.postgresql.org/pub/repos/apt ${VERSION_CODENAME}-pgdg main" \
        > /etc/apt/sources.list.d/pgdg.list; \
    apt-get update; \
    apt-get install -y --no-install-recommends postgresql-17; \
    pg_dropcluster --stop 17 main || true; \
    apt-get purge -y gnupg; \
    apt-get autoremove -y; \
    rm -rf /var/lib/apt/lists/*; \
    useradd --system --home-dir /var/lib/nocturne --create-home --shell /usr/sbin/nologin nocturne

COPY --from=api /usr/share/dotnet /usr/share/dotnet
COPY --from=api /app /opt/nocturne/api
COPY --from=baseline-app /baseline /opt/nocturne/baseline
COPY --from=webapp /usr/local/bin/node /usr/local/bin/node
COPY --from=webapp /usr/local/share/pnpm /usr/local/share/pnpm
COPY --from=webapp /opt/nocturne/web /opt/nocturne/web
COPY --from=caddy /usr/bin/caddy /usr/bin/caddy
COPY rootfs /

# A checkout on Windows loses the executable bits, so they are set here.
RUN set -eux; \
    find /etc/s6-overlay/s6-rc.d -name run -exec chmod 755 {} +; \
    chmod 755 /etc/s6-overlay/scripts/*; \
    { [ -z "${GIT_COMMIT}" ] || echo "GIT_COMMIT=${GIT_COMMIT}"; \
      [ -z "${BUILD_DATE}" ] || echo "BUILD_DATE=${BUILD_DATE}"; } > /usr/share/nocturne/build.env; \
    /usr/share/dotnet/dotnet --list-runtimes | grep -q '^Microsoft.AspNetCore.App '; \
    /usr/local/bin/node --version; \
    caddy version; \
    /usr/lib/postgresql/17/bin/postgres --version; \
    for file in api.env web.env postgres.env postgres.args routes.caddy tls-ask.caddy secrets variables postgres-init.sh baseline; do \
        test -s "/usr/share/nocturne/$file"; \
    done

LABEL \
    io.hass.type="addon" \
    io.hass.name="Nocturne" \
    io.hass.arch="${BUILD_ARCH}" \
    io.hass.version="${BUILD_VERSION}" \
    org.opencontainers.image.title="Nocturne for Home Assistant" \
    org.opencontainers.image.source="https://github.com/nightscout/nocturne"
