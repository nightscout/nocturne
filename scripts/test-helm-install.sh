#!/usr/bin/env bash
# Installs the Helm chart the way the Kubernetes guide of the docs site says: with the guide's values
# file (deploy/helm/nocturne/ci/guide-values.yaml), an existing PostgreSQL server and an ingress
# controller, on the cluster that kubectl points to. It asserts:
#
#   - the README shows the same values file
#   - a first install finishes: the bootstrap Job makes the roles, and every pod gets ready
#   - the base domain, a site and a share link answer over HTTPS, on a certificate for the three names
#     of the Ingress and no others
#   - the paths that the API serves itself reach it, and an app's OAuth form post is not refused
#   - chart 0.4.1 upgrades, with its old values and with the guide's, and keeps the host that it was given
#
# The images are :develop, which main publishes; NOCTURNE_TEST_TAG names another tag. It makes the
# namespaces nocturne, databases and ingress, the class traefik and a cluster role, so it is meant for a
# throwaway cluster. Requires helm, kubectl, openssl and curl.
# Run from anywhere: bash scripts/test-helm-install.sh
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
chart="$repo_root/deploy/helm/nocturne"
values="$chart/ci/guide-values.yaml"
tag="${NOCTURNE_TEST_TAG:-develop}"
domain="$(sed -n 's/^baseDomain: //p' "$values")"
port=18443
work="$(mktemp -d)"
forward=""
cleanup() {
  [ -z "$forward" ] || kill "$forward" 2>/dev/null || true
  rm -rf "$work"
}
trap cleanup EXIT

fail() {
  echo "FAIL: $*" >&2
  kubectl -n nocturne get pods,jobs,ingress >&2 || true
  kubectl -n nocturne get events --sort-by=.lastTimestamp 2>/dev/null | tail -20 >&2 || true
  kubectl -n nocturne logs -l app.kubernetes.io/instance=nocturne --all-containers --tail 40 --prefix >&2 || true
  exit 1
}

awk 'NR == FNR { want = want $0 "\n"; next } { have = have $0 "\n" } END { exit index(have, want) == 0 }' \
  "$values" "$chart/README.md" || fail "the README does not show ci/guide-values.yaml as it is"

if grep -q '^dependencies:' "$chart/Chart.yaml" && ! ls "$chart"/charts/*/Chart.yaml >/dev/null 2>&1; then
  (cd "$chart" && helm dependency build . >/dev/null && for tgz in charts/*.tgz; do tar xzf "$tgz" -C charts/; done)
fi

# --- What the guide expects to find -----------------------------------------------

for namespace in databases ingress nocturne; do kubectl create namespace "$namespace" >/dev/null; done

secret() { openssl rand -hex 24; }
admin_password="$(secret)"
kubectl -n databases apply -f - >/dev/null <<YAML
apiVersion: v1
kind: Pod
metadata: { name: postgres, labels: { app: postgres } }
spec:
  containers:
    - name: postgres
      image: postgres:17.12
      env:
        - { name: POSTGRES_PASSWORD, value: "$admin_password" }
        - { name: POSTGRES_DB, value: nocturne }
      args: ["-c", "max_connections=130"]
      readinessProbe: { exec: { command: [pg_isready, -h, 127.0.0.1] }, periodSeconds: 2 }
---
apiVersion: v1
kind: Service
metadata: { name: postgres }
spec: { selector: { app: postgres }, ports: [{ port: 5432 }] }
YAML

kubectl apply -f - >/dev/null <<'YAML'
apiVersion: v1
kind: ServiceAccount
metadata: { name: traefik, namespace: ingress }
---
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRole
metadata: { name: nocturne-test-traefik }
rules:
  - { apiGroups: [""], resources: [services, secrets, nodes], verbs: [get, list, watch] }
  - { apiGroups: [discovery.k8s.io], resources: [endpointslices], verbs: [get, list, watch] }
  - { apiGroups: [networking.k8s.io], resources: [ingresses, ingressclasses], verbs: [get, list, watch] }
---
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRoleBinding
metadata: { name: nocturne-test-traefik }
roleRef: { apiGroup: rbac.authorization.k8s.io, kind: ClusterRole, name: nocturne-test-traefik }
subjects: [{ kind: ServiceAccount, name: traefik, namespace: ingress }]
---
apiVersion: networking.k8s.io/v1
kind: IngressClass
metadata: { name: traefik }
spec: { controller: traefik.io/ingress-controller }
---
apiVersion: v1
kind: Pod
metadata: { name: traefik, namespace: ingress }
spec:
  serviceAccountName: traefik
  containers:
    - name: traefik
      image: traefik:v3.5
      args:
        - --providers.kubernetesingress
        - --entrypoints.websecure.address=:8443
        - --entrypoints.websecure.http.tls=true
YAML

openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=$domain" \
  -addext "subjectAltName=DNS:$domain,DNS:*.$domain,DNS:*.share.$domain" \
  -keyout "$work/tls.key" -out "$work/tls.crt" 2>/dev/null
kubectl -n nocturne create secret tls nocturne-tls --cert "$work/tls.crt" --key "$work/tls.key" >/dev/null

kubectl -n nocturne create secret generic nocturne-keys \
  --from-literal=instance-key="$(secret)" --from-literal=data-protection-key="$(secret)" >/dev/null
kubectl -n nocturne create secret generic nocturne-db \
  --from-literal=admin-username=postgres --from-literal=admin-password="$admin_password" \
  --from-literal=app-password="$(secret)" --from-literal=migrator-password="$(secret)" \
  --from-literal=web-password="$(secret)" >/dev/null
kubectl -n databases wait --for=condition=ready pod/postgres --timeout=120s >/dev/null || fail "the test database does not start"
kubectl -n ingress wait --for=condition=ready pod/traefik --timeout=120s >/dev/null || fail "the test ingress controller does not start"

# --- Install and ask --------------------------------------------------------------

deploy() { # chart, helm arguments
  local source="$1"
  shift
  helm upgrade --install nocturne "$source" -n nocturne "$@" --set externalDatabase.host=postgres.databases.svc \
    --set api.image.tag="$tag" --set web.image.tag="$tag" --wait --timeout 6m >/dev/null || fail "helm did not finish: $source $*"
}
reply="$work/reply"
ask() { # host path, curl arguments
  local host="$1" path="$2"
  shift 2
  curl -sS --noproxy '*' --max-time 20 --cacert "$work/tls.crt" --resolve "$host:$port:127.0.0.1" \
    -o "$reply" "$@" "https://$host:$port$path"
}
answers() { # text of the reply, host path, curl arguments
  local expected="$1" deadline=$((SECONDS + 60))
  shift
  until ask "$@" && grep -q "$expected" "$reply"; do
    ((SECONDS < deadline)) || { head -c 400 "$reply" >&2; fail "$1$2 does not answer with $expected"; }
    sleep 2
  done
}
status=/api/v1/status.json
new_instance='"setupRequired":true'
# The API's own answer for a site or a share link that does not exist.
unknown_site='"title":"Not Found"'

kubectl -n ingress port-forward pod/traefik "$port:8443" >/dev/null &
forward=$!

every_host_and_path_answers() {
  answers "$new_instance" "$domain" "$status"
  answers "$unknown_site" "anna.$domain" "$status"
  answers "$unknown_site" "token.share.$domain" "$status"
  answers '<!doctype html' "$domain" /setup
  # The web app would answer the first three with a page, and refuse the last as a cross-site form.
  answers "$new_instance" "$domain" /pebble
  answers "$new_instance" "$domain" /.well-known/openid-configuration
  answers "$new_instance" "$domain" /hubs/data/negotiate
  answers "$new_instance" "$domain" /api/oauth/token -d grant_type=refresh_token
  local names
  names="$(kubectl -n nocturne get ingress nocturne -o 'jsonpath={.spec.tls[*].hosts[*]}')"
  [ "$names" = "$domain *.$domain *.share.$domain" ] || fail "the Ingress asks for a certificate for: $names"
}

# --- Upgrade from the last chart before this one ----------------------------------

# Chart 0.4.1 needs a host, and an account that exists before its bootstrap Job. It does not know the
# data protection key.
awk '/^dataProtectionKey:/ { skip = 2 } skip-- > 0 { next } { print }' "$values" > "$work/old-values.yaml"
if grep -q dataProtectionKey "$work/old-values.yaml"; then fail "the old values name the data protection key"; fi
deploy "oci://ghcr.io/nightscout/charts/nocturne" --version 0.4.1 -f "$work/old-values.yaml" \
  --set ingress.host="$domain" --set serviceAccount.create=false
answers "$new_instance" "$domain" "$status"

deploy "$chart" --reuse-values --set dataProtectionKey.existingSecret=nocturne-keys
answers "$new_instance" "$domain" "$status"
answers "$new_instance" "$domain" /pebble
answers "$new_instance" "$domain" /api/oauth/token -d grant_type=refresh_token
names="$(kubectl -n nocturne get ingress nocturne -o 'jsonpath={.spec.rules[*].host}')"
[ "$names" = "$domain" ] || fail "an upgrade changed the hosts that the values name: $names"

deploy "$chart" --reset-values -f "$values"
every_host_and_path_answers

# --- A first install, on an empty database ----------------------------------------

helm uninstall nocturne -n nocturne --wait >/dev/null
kubectl -n databases exec postgres -- dropdb -U postgres --force nocturne
kubectl -n databases exec postgres -- createdb -U postgres nocturne
deploy "$chart" -f "$values"
every_host_and_path_answers

echo "OK: the guide's values install Nocturne and upgrade chart 0.4.1, and each host and API path answers"
