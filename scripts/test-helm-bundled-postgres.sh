#!/usr/bin/env bash
# End-to-end test for the Helm chart's bundled database (postgresql.enabled).
#
# Installs and upgrades the chart on the cluster kubectl points to, in namespaces of its own, which it
# deletes at the end. The API and web images are names that cannot be pulled: only the database, the
# bootstrap Job and what Helm refuses are under test. It asserts:
#
#   - an install or upgrade that would leave a Bitnami database of an older chart behind is refused
#     before it changes anything, until postgresql.bitnamiDataExported says that the data is safe
#   - a change of postgresql.enabled is refused until postgresql.uninstallAcknowledge, both ways
#   - a wrong database image can be corrected with the next upgrade
#   - the database runs the release and the settings that the values name, and the roles sign in
#   - data and passwords outlive an upgrade with a restart, an uninstall and a new install
#   - values that only the Bitnami chart understood are refused
#
# Requires helm, kubectl and a cluster that can pull the postgres image and has a default storage class.
# Run from anywhere: bash scripts/test-helm-bundled-postgres.sh
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
chart="$repo_root/deploy/helm/nocturne"
work="$(mktemp -d)"
ns="nocturne-pg-test-$$" ext="nocturne-pg-test-$$-external"
cleanup() {
  kubectl delete namespace "$ns" "$ext" --ignore-not-found --wait=false >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

fail() {
  echo "FAIL: $*" >&2
  kubectl -n "$ns" get pods,statefulset,pvc,job >&2 || true
  exit 1
}

common=(--set baseDomain=nocturne.example.com --set instanceKey.value=k
  --set image.registry=registry.invalid --set api.image.tag=t --set web.image.tag=t)
bundled=("${common[@]}" --set postgresql.enabled=true --set postgresql.primary.persistence.size=1Gi)
external=("${common[@]}" --set externalDatabase.host=db.invalid --set bootstrap.enabled=false
  --set externalDatabase.appSecret.existingSecret=s --set externalDatabase.migratorSecret.existingSecret=s
  --set externalDatabase.webSecret.existingSecret=s)

chart_do() { # namespace, helm arguments
  local namespace="$1"; shift
  helm upgrade --install t "$chart" -n "$namespace" "$@" > "$work/out" 2>&1
}
accepts() { # label namespace, helm arguments
  local label="$1"; shift
  chart_do "$@" || { cat "$work/out" >&2; fail "$label: refused"; }
}
refuses() { # label expected namespace, helm arguments
  local label="$1" expected="$2"; shift 2
  if chart_do "$@"; then fail "$label: not refused"; fi
  grep -qF "$expected" "$work/out" || { cat "$work/out" >&2; fail "$label: refused for another reason"; }
}
db_image() { kubectl -n "$ns" get pod t-postgres-0 -o 'jsonpath={.spec.containers[0].image}'; }
objects() { kubectl -n "$1" get statefulset,deployment,service,secret,pvc,job -o name | sort; }

kubectl create namespace "$ns" >/dev/null
kubectl create namespace "$ext" >/dev/null

# --- 1. The Bitnami database of an older chart ---------------------------------

old_set() { # instance label
  kubectl -n "$ns" apply -f - >/dev/null <<YAML
apiVersion: apps/v1
kind: StatefulSet
metadata:
  name: t-postgresql
  labels: { app.kubernetes.io/instance: $1, app.kubernetes.io/name: postgresql }
spec:
  serviceName: t-postgresql
  replicas: 0
  selector: { matchLabels: { app: old } }
  template:
    metadata: { labels: { app: old } }
    spec: { containers: [{ name: postgresql, image: registry.invalid/old:1 }] }
YAML
}
old_claim() { # instance label
  kubectl -n "$ns" apply -f - >/dev/null <<YAML
apiVersion: v1
kind: PersistentVolumeClaim
metadata:
  name: data-t-postgresql-0
  labels: { app.kubernetes.io/instance: $1, app.kubernetes.io/name: postgresql }
spec:
  accessModes: [ReadWriteOnce]
  resources: { requests: { storage: 1Gi } }
YAML
}

old_set other; old_claim other
accepts "a database of another release" "$ns" "${bundled[@]}" --dry-run=server

old_set t; old_claim t
objects "$ns" > "$work/before"
refuses "old database" "StatefulSet t-postgresql in namespace $ns" "$ns" "${bundled[@]}"
grep -q 'postgresql.bitnamiDataExported=true' "$work/out" || fail "old database: the message does not say how to go on"
grep -q 'README.md#moving-from-the-bitnami-database' "$work/out" || fail "old database: the message does not name the guide"
refuses "old database, another confirmation" "Your data is in the old Bitnami database" \
  "$ns" "${bundled[@]}" --set postgresql.uninstallAcknowledge=true
kubectl -n "$ns" delete statefulset t-postgresql >/dev/null
grep -v statefulset.apps/t-postgresql "$work/before" > "$work/before-claim"
refuses "old volume" "PersistentVolumeClaim data-t-postgresql-0 in namespace $ns" "$ns" "${bundled[@]}"
objects "$ns" | diff "$work/before-claim" - || fail "old volume: a refused install changed something"

# --- 2. The new database -------------------------------------------------------

sql() { # role password-key statement
  local password
  password="$(kubectl -n "$ns" get secret t-postgres -o "jsonpath={.data.$2}" | base64 -d)"
  kubectl -n "$ns" exec t-postgres-0 -- env PGPASSWORD="$password" \
    psql -h t-postgres -U "$1" -d nocturne -XtAc "$3"
}
admin() { sql postgres postgres-password "$1"; }
ready_database() { # revision
  kubectl -n "$ns" rollout status statefulset/t-postgres --timeout=180s >/dev/null || fail "revision $1: the database did not start"
}
ready() { # revision
  ready_database "$1"
  kubectl -n "$ns" wait --for=condition=complete "job/t-nocturne-bootstrap-$1" --timeout=120s >/dev/null \
    || fail "revision $1: the bootstrap Job did not finish"
}

accepts "exported" "$ns" "${bundled[@]}" --set postgresql.bitnamiDataExported=true --set postgresql.image.tag=wrong
for _ in $(seq 30); do [[ "$(db_image 2>/dev/null)" == *:wrong ]] && break; sleep 1; done
[[ "$(db_image)" == *:wrong ]] || fail "the database pod was not made"
accepts "a corrected image" "$ns" "${bundled[@]}"
ready 2
tag="$(awk '/^postgresql:/ { on = 1 } on && $1 == "tag:" { gsub(/"/, "", $2); print $2; exit }' "$chart/values.yaml")"
[ "$(admin 'show server_version' | cut -d' ' -f1)" = "$tag" ] || fail "the server is not Postgres $tag"
[ "$(admin 'show max_connections')" = 130 ] || fail "extendedConfiguration is not in effect"
if kubectl -n "$ns" exec t-postgres-0 -- env PGPASSWORD=wrong psql -U postgres -d nocturne -c 'select 1' >/dev/null 2>&1; then
  fail "the server accepts a wrong password on its socket"
fi
[ "$(sql nocturne_app app-password 'select current_user')" = nocturne_app ] || fail "the app role does not sign in"
[ "$(sql nocturne_web web-password 'select current_user')" = nocturne_web ] || fail "the web role does not sign in"
sql nocturne_migrator migrator-password "create table kept as select 42 as v" >/dev/null

secret_uid() { kubectl -n "$ns" get secret t-postgres -o 'jsonpath={.metadata.uid}'; }
password_before="$(kubectl -n "$ns" get secret t-postgres -o 'jsonpath={.data.postgres-password}')"
accepts "a second upgrade, with other settings" "$ns" "${bundled[@]}" \
  --set-string 'postgresql.primary.extendedConfiguration=max_connections = 140' --set postgresql.auth.secretKeys.adminPasswordKey=renamed
ready_database 3
[ "$(admin 'show max_connections')" = 140 ] || fail "a changed extendedConfiguration does not restart the database"
[ "$(sql nocturne_app app-password 'select v from kept')" = 42 ] || fail "the data did not outlive an upgrade"
[ "$(kubectl -n "$ns" get secret t-postgres -o 'jsonpath={.data.postgres-password}')" = "$password_before" ] \
  || fail "a new adminPasswordKey lost the only copy of the superuser password"
uid="$(secret_uid)"
accepts "a third upgrade" "$ns" "${bundled[@]}"
ready 4
[ "$(secret_uid)" = "$uid" ] || fail "an upgrade replaced the Secret with the only copy of the passwords"

old_set t
refuses "the old database runs beside the new one" "StatefulSet t-postgresql" "$ns" "${bundled[@]}"
kubectl -n "$ns" delete statefulset t-postgresql >/dev/null

# --- 3. A change of postgresql.enabled -----------------------------------------

refuses "bundled to external" "postgresql.enabled is now false" "$ns" "${external[@]}"
refuses "bundled to external, with another name" "postgresql.enabled is now false" "$ns" "${external[@]}" --set fullnameOverride=other
accepts "bundled to external, confirmed" "$ns" "${external[@]}" --set postgresql.uninstallAcknowledge=true --dry-run=server

accepts "external" "$ext" "${external[@]}"
accepts "external, no change" "$ext" "${external[@]}"
refuses "external to bundled" "postgresql.enabled is now true" "$ext" "${bundled[@]}"
accepts "external to bundled, confirmed" "$ext" "${bundled[@]}" --set postgresql.uninstallAcknowledge=true --dry-run=server

# --- 4. Uninstall, and a new install of the same name --------------------------

helm uninstall t -n "$ns" --wait >/dev/null
kubectl -n "$ns" get pvc data-t-postgres-0 data-t-postgresql-0 >/dev/null || fail "uninstall deleted a volume"
refuses "both volumes" "import nothing" "$ns" "${bundled[@]}"
if grep -q "starts empty" "$work/out"; then fail "both volumes: the message calls the database with the data empty"; fi
kubectl -n "$ns" delete pvc data-t-postgresql-0 --wait=false >/dev/null
kubectl -n "$ns" wait --for=delete pvc/data-t-postgresql-0 --timeout=60s >/dev/null
accepts "a new install" "$ns" "${bundled[@]}"
ready 1
[ "$(sql nocturne_app app-password 'select v from kept')" = 42 ] || fail "a new install does not use the volume again"

# --- 5. Values the chart refuses -----------------------------------------------

removed() { refuses "$1" "$2" "$ns" "${bundled[@]}" --set "$1"; }
removed postgresql.architecture=replication "have been removed"
removed postgresql.metrics.enabled=true "have been removed"
removed postgresql.primary.persistence.existingClaim=mine "have been removed"
removed postgresql.image.repository=bitnamilegacy/postgresql "must name the official postgres image"
removed postgresql.image=null "must name the official postgres image"
removed externalDatabase.host=db "Set EITHER"

echo "OK: helm bundled database (old database found, change of mode, upgrade, uninstall, removed values) with Postgres $tag"
