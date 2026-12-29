# Nocturne Helm Chart

Helm chart for deploying [Nocturne](https://github.com/nightscout/nocturne) on Kubernetes.

> **Status:** alpha (v0.1.x). Opinionated defaults; the API always runs as [one pod](#single-api-process); many production-grade toggles are not yet implemented. See [Roadmap](#roadmap) below.

## Install

The [Kubernetes guide](https://getnocturne.dev/docs/installation/kubernetes) goes through a first install step by step. This file has the same steps and everything else.

The chart is published to GitHub Container Registry as an OCI artifact. Each Nocturne release publishes a chart with the same version, and that chart starts that release. Chart `0.5.0` and older start the `latest` images instead, as development builds of the chart do. Versions such as `0.1.0-alpha.14` are development builds.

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

**From chart `0.5.0` or older:** those charts started the `latest` images, so a restart could bring a new version. Now only `helm upgrade` does.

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
helm install nocturne ./deploy/helm/nocturne -f my-values.yaml
```

The chart has no dependencies. `bash scripts/test-helm-bundled-postgres.sh` installs and upgrades it on the cluster that `kubectl` points to, in namespaces that it makes and deletes.

## Database passwords

Any password works as it is in its Secret: the API and the web app escape it, so do not encode it yourself. Newlines at the end of one of these three passwords are ignored.

**When you upgrade from a chart without `databaseRoles`:**

- The API now takes its passwords as settings of their own (`PostgreSql__AppPassword`, `PostgreSql__MigratorPassword`). An older API image does not read them and cannot sign in to the database. A node can hold an older `latest` image, so pin `api.image.tag` or `api.image.digest`, or set `image.pullPolicy: Always`.
- If you percent-encoded the web role's password in its Secret, put the plain password there.

## Managed Postgres (RDS / Cloud SQL / Neon)

Disable the bootstrap Job and run [`bootstrap-roles.sql`](https://github.com/nightscout/nocturne/blob/main/docs/postgres/bootstrap-roles.sql) yourself with whatever admin tooling your provider gives you. Then `bootstrap.enabled: false` in your values.

## Bundled Postgres (quickstart, not for production)

For evaluation or homelab use, the chart can run PostgreSQL in the cluster, with the official `postgres` image:

```yaml
postgresql:
  enabled: true
  primary:
    persistence:
      size: 10Gi
```

What happens:
- The chart creates a `<release>-postgres` StatefulSet of one pod, with a Service, a ConfigMap and a volume of its own (`data-<release>-postgres-0`).
- It creates a `<release>-postgres` Secret with four generated passwords (`postgres-password`, `app-password`, `migrator-password`, `web-password`). Helm's `lookup` keeps them the same across `helm upgrade`.
- The bootstrap Job runs `bootstrap-roles.sql` as the `postgres` superuser.
- The API Deployment has a `wait-for-postgres` initContainer that loops `pg_isready` and then a strict `psql` probe as the app role until the bootstrap Job completes.

Caveats:
- **Not recommended for production.** Single replica, no backups, no managed failover. Use a managed Postgres or a Postgres operator (CloudNativePG, Zalando) for serious deployments.
- **Argo CD and `helm template | kubectl apply` render the chart without the cluster.** They cannot find the Secret that exists, so each render makes new passwords, and the database keeps the first one. Create a Secret with the four keys yourself and set `postgresql.auth.existingSecret: <name>`. Such a tool also cannot see an old database, so the two stops below do not work there.
- **The chart never deletes the volume**, also not on `helm uninstall`. An install with the same release name uses it again, together with the Secret, which also stays. To delete the data for good: `kubectl delete pvc data-<release>-postgres-0`.

### Moving from the Bitnami database

In the chart versions `0.5.0` and older, and `0.1.0-alpha.13` and older, `postgresql.enabled` installed the Bitnami chart. Its image is no longer on Docker Hub. The database is now a new one with a new volume, and your data does not move by itself. An upgrade or install that finds the old database or its volume stops before it changes anything. For this check, the account that runs Helm needs the right to read StatefulSets, Deployments and PersistentVolumeClaims.

**With Argo CD, or another tool that renders the chart without the cluster, nothing stops the upgrade.** Before you change the chart version:

- Turn automatic sync off, and do steps 1 and 2.
- Create the Secret for `postgresql.auth.existingSecret`, if you do not have one.
- Do not use `helm upgrade` in steps 3 and 5. In step 3, set the new chart version and `web.replicaCount: 0`, `web.pdb.enabled: false` and `ingress.enabled: false` in the application, and sync it. In step 5, put your own values back, and sync again.
- For a rollback, sync the old chart version again.

**Do not uninstall the old release before the export**: that deletes the superuser password. See [After an uninstall](#after-an-uninstall-of-the-old-release) if you did.

Nocturne is not available during these steps. They are for a release and a Deployment name of `nocturne`, in the current namespace, with the database `nocturne`.

**Find out first which release Nocturne runs.** The chart version does not tell you: chart `0.5.0` and older start the `latest` images. Open `/api/v1/status.json` on the address of your site and read `nocturneVersion`.

- **Newer than `0.5.0`:** `<version>` in the commands is that release. An older one would run on a database that is too new for it.
- **`0.5.0`:** `<version>` is the release after it.
- **Older than `0.5.0`:** update to `0.5.0` first, with `helm upgrade nocturne oci://ghcr.io/nightscout/charts/nocturne --version 0.5.0 -f my-values.yaml --set api.image.tag=0.5.0 --set web.image.tag=0.5.0`. If the database pod does not start after that, do the image commands of step 1. Then `<version>` is the release after `0.5.0`.

1. Stop Nocturne, so that no new data arrives:

   ```bash
   kubectl scale deployment nocturne-api nocturne-web --replicas=0
   kubectl wait --for=delete pod --timeout=5m \
     -l 'app.kubernetes.io/instance=nocturne,app.kubernetes.io/component in (api,web)'
   ```

   If the pod `nocturne-postgresql-0` does not run because its image cannot be pulled, take the archived copy of the image:

   ```bash
   kubectl set image statefulset/nocturne-postgresql \
     postgresql=docker.io/bitnamilegacy/postgresql:17.6.0-debian-12-r4
   kubectl delete pod nocturne-postgresql-0
   kubectl rollout status statefulset/nocturne-postgresql
   ```

2. Export the data. Go on only if the second command prints `The export is complete`:

   ```bash
   kubectl exec nocturne-postgresql-0 -c postgresql -- sh -c \
     'PGPASSWORD="$(cat "$POSTGRES_POSTGRES_PASSWORD_FILE")" pg_dump -U postgres -Fc nocturne' > nocturne.dump
   kubectl exec -i nocturne-postgresql-0 -c postgresql -- pg_restore -f /dev/null < nocturne.dump \
     && echo "The export is complete"
   ```

   The file holds all health data of this site. Keep it in a safe place.

3. Remove values for the Bitnami chart, such as `postgresql.image`, from your values file: the chart reads only the values in [`values.yaml`](./values.yaml). Then upgrade, with the web app off, because Nocturne is empty until the import:

   ```bash
   helm upgrade nocturne oci://ghcr.io/nightscout/charts/nocturne --version <version> \
     -f my-values.yaml --set postgresql.bitnamiDataExported=true \
     --set web.replicaCount=0 --set web.pdb.enabled=false --set ingress.enabled=false
   kubectl rollout status statefulset/nocturne-postgres
   kubectl wait --for=condition=complete job --timeout=5m -l app.kubernetes.io/instance=nocturne
   ```

4. Stop the API again, and import the data. This replaces the empty database:

   ```bash
   kubectl scale deployment nocturne-api --replicas=0
   kubectl wait --for=delete pod --timeout=5m \
     -l app.kubernetes.io/instance=nocturne,app.kubernetes.io/component=api
   kubectl exec -i nocturne-postgres-0 -- sh -c 'PGPASSWORD="$POSTGRES_PASSWORD" pg_restore \
     -U postgres -d postgres --clean --if-exists --create --exit-on-error' < nocturne.dump \
     && echo "The import is complete"
   ```

5. Start Nocturne with your own values:

   ```bash
   helm upgrade nocturne oci://ghcr.io/nightscout/charts/nocturne --version <version> -f my-values.yaml
   ```

6. Sign in and look at your data. The old volume is still there: until you delete it, `helm rollback` to the revision before step 3 brings the old database back, with the data up to the export. The rollback also brings back the old image name, so do the image commands of step 1 again if the pod does not start. Until you delete the old volume, a new install after `helm uninstall` also stops, and needs `postgresql.bitnamiDataExported=true`. Do not import the file again then: the import replaces the data that Nocturne has now. To delete it for good:

   ```bash
   kubectl delete pvc data-nocturne-postgresql-0
   kubectl delete secret -l app.kubernetes.io/instance=nocturne --field-selector metadata.name=nocturne-db
   ```

   The second command deletes only the Secret that the old chart made, not one of the same name that you made for an external database.

#### After an uninstall of the old release

If only the volume `data-nocturne-postgresql-0` is left, install the old chart version again with the same release name and your old values. The old database starts, but with a new password that it does not accept. After step 1, let it accept connections without a password, and then go on with step 2:

```bash
kubectl exec nocturne-postgresql-0 -c postgresql -- sh -c \
  'sed -i "s/\(md5\|scram-sha-256\)$/trust/" /opt/bitnami/postgresql/conf/pg_hba.conf; kill -HUP 1'
```

Until step 3 removes this pod, everything in the cluster that reaches it can read the data. Do step 3 immediately after the export.

### Changing between the bundled and an external database

The data does not move when `postgresql.enabled` changes, so such an upgrade stops until you set `postgresql.uninstallAcknowledge=true`. Set it back to `false` after the change. If such an upgrade fails, go back with `helm rollback`, not with another `helm upgrade`: only the rollback removes what the failed one made. Do not change `fullnameOverride` in the same upgrade, because the chart then does not find the API that runs now.

- **To an external database:** stop Nocturne and export the data as in steps 1 and 2, from the pod `nocturne-postgres-0` with `PGPASSWORD="$POSTGRES_PASSWORD"`. On the new server, create the database, run [`bootstrap-roles.sql`](https://github.com/nightscout/nocturne/blob/main/docs/postgres/bootstrap-roles.sql) and import the file with `pg_restore`. Then upgrade.
- **To the bundled database:** stop Nocturne and export the data with `pg_dump -Fc`. Then do steps 3 to 5 with `<version>` from [the same list](#moving-from-the-bitnami-database), and with `postgresql.uninstallAcknowledge=true` in step 3 and also in step 5. A volume that an earlier bundled database left is used again, and the import replaces what is on it.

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
| `postgresql.enabled` | Run PostgreSQL in the cluster instead of `externalDatabase`. See [Bundled Postgres](#bundled-postgres-quickstart-not-for-production). |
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
- [x] Bundled-Postgres quickstart with auto-bootstrap
- [x] Distribution: OCI publish to `oci://ghcr.io/nightscout/charts/nocturne`
- [ ] NetworkPolicy toggle
- [ ] `values.schema.json` for editor autocomplete

## Known limitations / things to verify

- **Web container has no documented HTTP health endpoint** — TCP probe used for now.
- `containerSecurityContext.readOnlyRootFilesystem: false` — both containers may tolerate `true` but this hasn't been verified.
- The docstring in `docs/postgres/bootstrap-roles.sql` references env var names (`ConnectionStrings__NocturneDb`, `ConnectionStrings__NocturneDbMigrator`) that do not match the actual code (`ConnectionStrings__nocturne-postgres[-migrator]`). Documentation fix tracked separately.
