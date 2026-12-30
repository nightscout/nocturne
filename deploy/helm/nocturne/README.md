# Nocturne Helm Chart

Helm chart for deploying [Nocturne](https://github.com/nightscout/nocturne) on Kubernetes.

> **Status:** alpha (v0.1.x). Opinionated defaults; the API always runs as [one pod](#single-api-process); many production-grade toggles are not yet implemented. See [Roadmap](#roadmap) below.

## Install

The [Kubernetes guide](https://getnocturne.dev/docs/installation/kubernetes) goes through a first install step by step. This file has the same steps and everything else.

The chart is published to GitHub Container Registry as an OCI artifact. Each Nocturne release publishes a chart with the same version, and that chart starts that release: chart `0.5.0` starts Nocturne `0.5.0`. Versions such as `0.1.0-alpha.13` are development builds of the chart, which start the `latest` images.

To install via Argo CD, point an Application at the published chart:

```yaml
apiVersion: argoproj.io/v1alpha1
kind: Application
metadata:
  name: nocturne
  namespace: argocd
spec:
  project: default
  destination:
    server: https://kubernetes.default.svc
    namespace: nocturne
  source:
    repoURL: ghcr.io/nightscout/charts
    chart: nocturne
    targetRevision: <version>   # a Nocturne release, without the "v"
    helm:
      releaseName: nocturne
      valueFiles:
        - $values/path/to/your/values.yaml   # optional — via a second `sources:` entry
  syncPolicy:
    automated: { prune: true, selfHeal: true }
    syncOptions: [CreateNamespace=true, ServerSideApply=true]
```

Argo CD needs a Repository CR registered for `ghcr.io/nightscout/charts` with `enableOCI: "true"`. Anonymous read works once the published package is set to Public on GitHub.

## Prerequisites

- Kubernetes 1.27+
- Helm 3.10+
- A reachable PostgreSQL 17 server (managed or self-hosted) that you can either:
  - **Bootstrap automatically:** provide superuser credentials and let the chart's pre-install Job run [`bootstrap-roles.sql`](https://github.com/nightscout/nocturne/blob/main/docs/postgres/bootstrap-roles.sql) for you, or
  - **Bootstrap manually:** run the SQL yourself ahead of time and disable the Job (`bootstrap.enabled: false`) — necessary on managed services where superuser is unavailable
- An empty database on that server. The chart does not create it
- Kubernetes Secrets with the passwords of the three roles, the `INSTANCE_KEY` (shared HMAC between API and Web for JWT signing) and the `DATA_PROTECTION_KEY`. The chart does not generate them
- For the ingress: a certificate for the base domain, `*.` and `*.share.` under it. See [Ingress](#ingress)

## Why three Postgres roles?

Nocturne enforces multi-tenant isolation via PostgreSQL Row-Level Security. The schema is owned by `nocturne_migrator` (which runs DDL/migrations), the API runs as `nocturne_app` (`NOBYPASSRLS`, owns nothing — so a compromised API cannot disable RLS), and the SvelteKit web container's bot-framework state is stored under `nocturne_web`. Collapsing to a single role removes the isolation guarantee. **The chart requires all three.**

See [`docs/postgres/bootstrap-roles.sql`](https://github.com/nightscout/nocturne/blob/main/docs/postgres/bootstrap-roles.sql) for the full rationale.

### Role names

`databaseRoles` names the three roles, for a database that does not allow the default names. Crunchy PGO, for example, allows no underscore:

```yaml
databaseRoles:
  app: nocturne-app
  migrator: nocturne-migrator
  web: nocturne-web
```

The bootstrap Job creates the roles under these names, and the API and the web app connect as them. The API checks at startup that the role in its migrator connection string owns the tables. If you run `bootstrap-roles.sql` yourself, replace the names in it first.

Choose the names before the first install. To change them later, stop the API and the web app, rename each role as a superuser (`ALTER ROLE nocturne_migrator RENAME TO "nocturne-migrator";`), then run `helm upgrade` with the new values. A renamed role keeps its tables and privileges, but PostgreSQL clears an MD5 password on a rename: if you run without the bootstrap Job, set each password again. If you change only the values, the API refuses to start, because the old migrator role still owns the tables.

## Quickstart (external Postgres, bootstrap Job enabled)

1. Create the database, as an administrator of the server: `CREATE DATABASE nocturne;`

2. Put the password of that administrator, here `postgres`, in `ADMIN_PASSWORD`. Type it and press Enter; the terminal shows nothing:

   ```bash
   read -rs ADMIN_PASSWORD
   ```

   Then create the Secrets:

   ```bash
   kubectl create namespace nocturne
   kubectl -n nocturne create secret generic nocturne-keys \
     --from-literal=instance-key="$(openssl rand -hex 32)" \
     --from-literal=data-protection-key="$(openssl rand -hex 32)"
   kubectl -n nocturne create secret generic nocturne-db \
     --from-literal=admin-username=postgres \
     --from-literal=admin-password="$ADMIN_PASSWORD" \
     --from-literal=app-password="$(openssl rand -hex 24)" \
     --from-literal=migrator-password="$(openssl rand -hex 24)" \
     --from-literal=web-password="$(openssl rand -hex 24)"
   ```

   Keep a copy of `nocturne-keys` somewhere other than the database backups. Without the instance key, Nocturne cannot read the connector passwords that it stores. Without the data protection key, the API does not start.

3. Write `my-values.yaml`:

```yaml
# The domain that Nocturne answers on. Each site gets a subdomain of it.
baseDomain: nocturne.example.com

instanceKey:
  existingSecret: nocturne-keys
dataProtectionKey:
  existingSecret: nocturne-keys

externalDatabase:
  host: postgres.example.com
  port: 5432
  database: nocturne
  appSecret:
    existingSecret: nocturne-db
    existingSecretKey: app-password
  migratorSecret:
    existingSecret: nocturne-db
    existingSecretKey: migrator-password
  webSecret:
    existingSecret: nocturne-db
    existingSecretKey: web-password

# Makes the three database roles that Nocturne uses.
bootstrap:
  adminSecret:
    existingSecret: nocturne-db
    existingSecretUsernameKey: admin-username
    existingSecretPasswordKey: admin-password

ingress:
  enabled: true
  className: traefik # the name of your ingress controller's class
  annotations:
    cert-manager.io/cluster-issuer: letsencrypt-dns # your issuer with DNS-01
  tls:
    enabled: true
    secretName: nocturne-tls
```

4. Install:

   ```bash
   helm upgrade --install nocturne oci://ghcr.io/nightscout/charts/nocturne \
     --namespace nocturne -f my-values.yaml
   ```

   If it does not finish, read the logs, correct the cause and run the same command again. The first pod is the bootstrap Job, which waits for the database and signs in to it. Its log stays for five minutes after a failure:

   ```bash
   kubectl -n nocturne logs -l app.kubernetes.io/instance=nocturne --all-containers --tail=50
   ```

## Update

A chart starts the images of its own version, so an update is one command:

```bash
helm upgrade --install nocturne oci://ghcr.io/nightscout/charts/nocturne \
  --namespace nocturne -f my-values.yaml
```

Without `--version`, Helm takes the newest release. Each release upgrades only from the release before it. If you are more than one release behind, run the command with `--version` for each release in order, and wait until the API is ready between them.

**From chart `0.4.1` or older:** those charts started the `latest` images, so a restart could bring a new version. Now only `helm upgrade` does.

## Ingress

With `ingress.enabled: true` and neither `ingress.host` nor `ingress.hosts`, the Ingress has the three hosts that Nocturne answers on: `baseDomain`, `*.baseDomain` for the sites, and `*.share.baseDomain` for public share links. A wildcard in a certificate or an Ingress matches one label, so the last one is not covered by the second. If you set `ingress.host` or `ingress.hosts`, the Ingress has only those.

`ingress.tls.secretName` names one certificate for all of the hosts. Certificate authorities issue wildcards only with a DNS-01 challenge, for which cert-manager needs access to your DNS provider.

The web app gets every path except the ones that the API serves itself: `/.well-known`, `/api/auth/oidc`, `/api/auth/platform-access`, `/api/oauth`, `/hubs`, `/openapi`, `/pebble` and `/scalar`. If you do not use the chart's Ingress, route those to the `<release>-api` Service and the rest to `<release>-web`. Do not send all of `/api` to the API: chat bot webhooks under `/api` are served by the web app.

Some versions of ingress-nginx, such as 1.12.0, 1.12.1 and 1.13.0, refuse a path with a dot: `path /.well-known cannot be used with pathType Prefix`. Update ingress-nginx, or set `ingress.api.pathType: ImplementationSpecific`, which ingress-nginx also reads as a prefix. Do not set it for a controller that reads such a path as an exact match, such as the AWS Load Balancer Controller.

The API and the web app take the caller's address from the rightmost `X-Forwarded-For` entry, so the ingress controller must set or append it. If a CDN or another proxy is in front of the controller, the rightmost entry must still be the visitor. ingress-nginx does this with `use-forwarded-headers`. A controller that adds the address of the proxy to the end does not, and the limits that Nocturne keeps for each address then count all visitors as one.

## Developing the chart

If you're iterating on the chart itself rather than consuming it:

```bash
git clone https://github.com/nightscout/nocturne.git
cd nocturne
helm dependency update deploy/helm/nocturne   # resolves Bitnami postgresql subchart
helm install nocturne ./deploy/helm/nocturne -f my-values.yaml
```

The path-source install requires `helm dependency update` because the Bitnami `postgresql` subchart isn't checked into git. The published OCI artifact has it bundled, so consumers don't need to run dep update.

## Database passwords

Any password works as it is in its Secret: the API and the web app escape it, so do not encode it yourself. Newlines at the end of one of these three passwords are ignored.

**When you upgrade from a chart without `databaseRoles`:**

- The API now takes its passwords as settings of their own (`PostgreSql__AppPassword`, `PostgreSql__MigratorPassword`). An older API image does not read them and cannot sign in to the database. A node can hold an older `latest` image, so pin `api.image.tag` or `api.image.digest`, or set `image.pullPolicy: Always`.
- If you percent-encoded the web role's password in its Secret, put the plain password there.

## Managed Postgres (RDS / Cloud SQL / Neon)

Disable the bootstrap Job and run [`bootstrap-roles.sql`](https://github.com/nightscout/nocturne/blob/main/docs/postgres/bootstrap-roles.sql) yourself with whatever admin tooling your provider gives you. Then `bootstrap.enabled: false` in your values.

## Bundled Postgres (quickstart, not for production)

For evaluation or homelab use, the chart can deploy an in-cluster PostgreSQL via the [Bitnami `postgresql` subchart](https://github.com/bitnami/charts/tree/main/bitnami/postgresql):

```yaml
postgresql:
  enabled: true
  primary:
    persistence:
      size: 10Gi
```

What happens:
- Bitnami creates a `<release>-postgresql` StatefulSet, Service, and an auto-generated auth Secret holding `postgres-password`.
- The chart creates `<release>-nocturne-db` containing the three Nocturne role passwords (`app-password`, `migrator-password`, `web-password`), generated via Helm's `lookup` so they remain stable across `helm upgrade`.
- After install, a **post-install hook Job** runs `bootstrap-roles.sql` against the new Postgres using the postgres superuser password from Bitnami's Secret.
- The API Deployment has a `wait-for-postgres` initContainer that loops `pg_isready` and then a strict `psql` probe as the app role until the bootstrap Job completes.

Caveats:
- **Not recommended for production.** Single replica, no backups, no managed failover. Use a managed Postgres or a Postgres operator (CloudNativePG, Zalando) for serious deployments.
- **`helm template | kubectl apply` is non-idempotent in bundled mode** because the password Secret uses `lookup`, which returns nothing during offline rendering and re-randomizes on every render. **GitOps users (Argo CD / Flux): pre-create your own Secret** with all three role passwords and set `postgresql.auth.existingSecret: <name>` (along with the Bitnami auth keys). See the [Open question](#open-question--gitops-byo-secret) section below.
- **PVC retention.** `postgresql.persistence.retainOnUninstall: true` (default) keeps the PVC behind on `helm uninstall`. Set to `false` to delete with the release.
- **Toggling `postgresql.enabled` in either direction** requires `postgresql.uninstallAcknowledge: true` to avoid silent data loss.

## Configuration

The full set of configurable values is in [`values.yaml`](./values.yaml). Highlights:

| Key | Description |
|---|---|
| `baseDomain` | Public base domain the deployment is reachable at (bare host, no scheme; HTTPS is assumed at the edge). Drives tenant subdomains, the WebAuthn RP ID, OIDC redirects, and invite links. **Required.** |
| `instanceKey.existingSecret` | Secret containing the shared HMAC key. **Required.** |
| `dataProtectionKey.existingSecret` | Secret with the key that encrypts the keys Nocturne stores in the database. You can add it to a running release. Without it, they are stored as they are. See [the operator guide](https://github.com/nightscout/nocturne/blob/main/docs/api-descriptions/nocturne/guides/guide-operator-usage.md#keep-the-data-protection-key-apart-from-database-backups). |
| `externalDatabase.host` / `.port` / `.database` / `.sslMode` | Postgres connection details. |
| `externalDatabase.{app,migrator,web}Secret.existingSecret` | Secret with each role's password under key `password` (override with `existingSecretKey`). |
| `databaseRoles.app` / `.migrator` / `.web` | Names of the three Postgres roles. Default `nocturne_app`, `nocturne_migrator`, `nocturne_web`. See [Role names](#role-names). |
| `bootstrap.enabled` | If true, runs `bootstrap-roles.sql` as a Helm pre-install hook against your Postgres using `bootstrap.adminSecret`. |
| `ingress.enabled` / `.host` / `.hosts` / `.className` / `.tls` | Ingress for the web app and the API. See [Ingress](#ingress). Optional `ingress.api.externalPath` sends one more path to the API. |
| `web.replicaCount` / `web.pdb` | Web replicas (default 1) and an optional PodDisruptionBudget (with the default `minAvailable: 1`, needs 2 or more replicas). See [Web replicas](#web-replicas). The API has no replica setting: see [Single API process](#single-api-process). |
| `telemetry.pageCounts.enabled` | Count how often each page of the app is opened per day, summed across all tenants, with nothing about who opened it. Unset, the server counts until an administrator opts out of usage tracking; `false` never counts; `true` keeps counting on the server after an opt-out. See [page counts](https://getnocturne.dev/docs/page-counts) and the [usage report](https://getnocturne.dev/docs/usage-report). |
| `{api,web,bootstrap}.image.digest` | Pin the image to an immutable content digest (see "Image pinning" below). |

### Image pinning

For deterministic pulls — useful when consuming a mutable tag like `:latest` in production, or when the chart's default `pullPolicy: IfNotPresent` would cause nodes to serve stale cached layers across rebuilds — set the component's `image.digest`:

```yaml
api:
  image:
    digest: "sha256:0fe69ae9befcbb09fddc59cc28cfa8c2453ec0dd4b6426e1ab7918e5f300d479"
```

When `digest` is set, `tag` is ignored and the rendered image reference is `<registry>/<repository>@<digest>`. Get the current `:latest` digest from the Packages UI (`https://github.com/orgs/nightscout/packages/container/nocturne%2Fnocturne-api/<version>?tag=latest`) or `docker buildx imagetools inspect`.

## Single API process

The API runs as exactly one pod per release ([#2279](https://github.com/nightscout/nocturne/issues/2279)). Its background services (connector syncs, alert sweeps, job runners) and several guards are in-process: per-tenant connector and migration runs are serialised by an in-memory lock, and tenant and data caches are evicted only in the process that made the write. A second API pod would duplicate every scheduled sync and serve stale tenant state.

The chart therefore pins `replicas: 1` with no autoscaler or PodDisruptionBudget, and fails the render if `api.replicaCount` is set to anything but 1 or `api.autoscaling` or `api.pdb` is enabled. Upgrades use the `Recreate` strategy, because a rolling update briefly runs the old and new pods together, which is the same overlap. The cost is downtime on every upgrade or restart: the API is unavailable from the old pod stopping until the new one passes its readiness probe, including any database migrations it runs before it starts listening. A startup probe allows those migrations up to an hour, their command timeout, before liveness checks begin.

`Recreate` covers rollouts only. When a pod is evicted or its node drained or deleted, Kubernetes starts the replacement while the old pod is still shutting down, so the two can overlap for up to the termination grace period (longer if a node is lost without the old pod being confirmed dead). The overlap is short and rare, but the duplicate work described above can happen inside it.

Running more than one API process would need: background work split out to a single worker (or elected per job), the connector and migration run guard moved to a Postgres lock, job recovery that only reclaims jobs whose owner is gone, cross-process cache eviction, and a SignalR backplane.

### Web replicas

The web pods hold no state another pod needs, so `web.replicaCount` may be raised, with one catch. The realtime bridge in each web pod is a Socket.IO server, and every request of a Socket.IO long-polling session must reach the pod that opened it. That includes the handshake of any client that starts on polling before upgrading to WebSocket (the Socket.IO default, and legacy Nightscout clients such as LoopFollow on Engine.IO v3), not only clients whose WebSocket is blocked. Above one replica, configure session affinity on your ingress controller: cookie affinity covers browsers and other clients that keep cookies, and source-IP affinity covers clients that do not. The Kubernetes Service's `sessionAffinity` does not help, because ingress controllers route to pod endpoints directly. Without affinity, clients that connect straight over WebSocket are unaffected and polling sessions fail.

`web.pdb` keeps pods available through voluntary disruptions such as node drains. A budget whose `minAvailable` is not below `web.replicaCount` would block every drain, so the chart refuses to render one; with the default `minAvailable: 1` that means at least 2 replicas. Raise Postgres `max_connections` by 10 per extra web replica.

## Observability

Nocturne's API uses Aspire ServiceDefaults' OpenTelemetry plumbing and exports metrics, traces, and logs over **OTLP push** when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. There is no Prometheus `/metrics` endpoint, so direct scrape is not supported.

The web container has its own Node OpenTelemetry SDK (server-side HTTP auto-instrumentation plus client-error spans), gated on the same variable. A single `observability.otlp.enabled` switch wires up both the API and web containers.

### Three scenarios

**1. You already run an OTLP collector.** Point the chart at it:

```yaml
observability:
  otlp:
    enabled: true
    endpoint: http://otel-collector.observability.svc.cluster.local:4317
    protocol: grpc       # grpc (default, port 4317) or http/protobuf (port 4318)
```

If the collector requires auth (e.g. SaaS like Grafana Cloud, Honeycomb), put headers in a Secret and reference it:

```bash
kubectl create secret generic nocturne-otel-headers \
  --from-literal=headers='x-api-key=...,x-tenant-id=...'
```

```yaml
observability:
  otlp:
    enabled: true
    endpoint: https://otlp.example.com:4317
    headersSecretRef: { name: nocturne-otel-headers, key: headers }
```

**2. You only run Prometheus + Grafana, no OTLP.** Deploy the [OpenTelemetry Collector](https://github.com/open-telemetry/opentelemetry-collector) with an `otlp` receiver and a `prometheus` (scrape target) or `prometheusremotewrite` exporter. Then point the chart at the collector as in scenario 1. The chart does not bundle a collector.

**3. Nothing.** Default. `observability.otlp.enabled: false` registers no exporter; in-process telemetry is collected and dropped with negligible overhead.

### Resource attributes

The chart automatically sets:
- `service.name` → `<release>-nocturne-api` for the API (override via `observability.otlp.serviceName`) and `<release>-nocturne-web` for the web app
- `service.version` → image tag
- `k8s.namespace.name`, `k8s.pod.name` → via downward API

Add custom attributes via `observability.otlp.resourceAttributes` (a map merged into `OTEL_RESOURCE_ATTRIBUTES`).

### Reserved keys

`observability.prometheus.serviceMonitor.enabled` is reserved and currently emits nothing — it will become functional if upstream Nocturne adds a `/metrics` endpoint. No `PrometheusRule` or Grafana dashboard ConfigMap is shipped because there are no stable scrape-derived metric names yet.

## Roadmap

The chart is intentionally minimal in v0. Planned for v1:

- [x] README + NOTES.txt
- [x] PodDisruptionBudget toggle (web)
- [x] CI: `helm lint` + `kubeconform` + SHA256 drift check on `bootstrap-roles.sql`
- [x] OTLP observability env wiring
- [x] Bundled-Postgres quickstart via Bitnami `postgresql` subchart with auto-bootstrap
- [x] Distribution: OCI publish to `oci://ghcr.io/nightscout/charts/nocturne`
- [ ] NetworkPolicy toggle
- [ ] `values.schema.json` for editor autocomplete

## Known limitations / things to verify

- **Web container has no documented HTTP health endpoint** — TCP probe used for now.
- `containerSecurityContext.readOnlyRootFilesystem: false` — both containers may tolerate `true` but this hasn't been verified.
- The docstring in `docs/postgres/bootstrap-roles.sql` references env var names (`ConnectionStrings__NocturneDb`, `ConnectionStrings__NocturneDbMigrator`) that do not match the actual code (`ConnectionStrings__nocturne-postgres[-migrator]`). Documentation fix tracked separately.

### Open question — GitOps BYO Secret

When `postgresql.auth.existingSecret` is set, Bitnami expects keys `postgres-password`, `password`, `replication-password`. The chart additionally needs `app-password`, `migrator-password`, `web-password` for the three Nocturne roles. The current expectation is that a single Secret holds all six keys; this is not yet validated against a real Argo deployment.
