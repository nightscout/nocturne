# Requires build context = repo root (not src/Web/)
# Requires pre-generated API client: run `aspire run` or
# `dotnet build src/API/Nocturne.API/Nocturne.API.csproj -p:GenerateNSwagClient=true`
# before building this image.
#
# Build: docker build -t nocturne-web:local -f src/Web/Dockerfile .

FROM node:24-alpine AS build
RUN corepack enable && corepack prepare pnpm@11.5.0 --activate
WORKDIR /app

# Install dependencies (layer cached when lockfile unchanged)
COPY src/Web/pnpm-workspace.yaml src/Web/package.json src/Web/pnpm-lock.yaml ./
COPY src/Web/patches patches/
COPY src/Web/packages/app/package.json packages/app/
COPY src/Web/packages/bridge/package.json packages/bridge/
COPY src/Web/packages/bot/package.json packages/bot/
COPY src/Web/packages/api-client/package.json packages/api-client/
COPY src/Web/packages/locales/package.json packages/locales/
COPY src/Web/locales/package.json locales/
COPY src/Web/packages/portal/package.json packages/portal/
COPY src/Web/packages/web-test-sources/package.json packages/web-test-sources/
COPY src/Web/vendor/water-ui/packages/water-ui/package.json vendor/water-ui/packages/water-ui/
RUN pnpm install --frozen-lockfile

# Copy source — then reinstall to fix any symlinks overwritten by COPY
COPY src/Web/ .
RUN pnpm install --frozen-lockfile

# Copy pre-generated API client (NSwag output from dotnet build)
COPY src/Web/packages/api-client/src/ packages/api-client/src/
COPY src/Web/packages/app/src/lib/api/generated/ packages/app/src/lib/api/generated/

RUN pnpm --filter @nocturne/bridge build
RUN pnpm --filter @nocturne/bot build
# Extract first; see Dockerfile.web.
RUN pnpm run translations:sync
RUN NODE_OPTIONS="--max-old-space-size=7168" pnpm --filter @nocturne/app run build:sveltekit

# -- Production --
FROM node:24-alpine AS runtime
RUN corepack enable && corepack prepare pnpm@11.5.0 --activate
WORKDIR /app
ENV NODE_ENV=production
# adapter-node caps request bodies at 512K by default, which rejects support
# issue screenshot uploads (up to 4 x 10 MB) before they reach the app.
ENV BODY_SIZE_LIMIT=44M

# Copy workspace structure — server.js must stay in packages/app for pnpm resolution
COPY --from=build /app/pnpm-workspace.yaml ./
COPY --from=build /app/package.json ./
COPY --from=build /app/pnpm-lock.yaml ./
COPY --from=build /app/patches patches/
COPY --from=build /app/packages/app/build packages/app/build
COPY --from=build /app/packages/app/server.js packages/app/
COPY --from=build /app/packages/app/server-origin-warning.js packages/app/
COPY --from=build /app/packages/app/package.json packages/app/
COPY --from=build /app/packages/bridge packages/bridge
COPY --from=build /app/packages/bot/package.json packages/bot/
COPY --from=build /app/packages/portal/package.json packages/portal/
RUN pnpm install --frozen-lockfile --prod
# Fail the build, not the container start, when server.js imports a module that was not copied.
RUN cd packages/app && node -e "import('./server-origin-warning.js'); import('@napi-rs/canvas').then((c) => c.createCanvas(2, 2).toBuffer('image/png')); import('./build/report-image-worker/worker.mjs')"

EXPOSE 3000
ENV PORT=3000
CMD ["node", "packages/app/server.js"]
