{{/* Chart name (truncated to 63 chars) */}}
{{- define "nocturne.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{/* Fully qualified release name */}}
{{- define "nocturne.fullname" -}}
{{- if .Values.fullnameOverride -}}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" -}}
{{- else -}}
{{- $name := default .Chart.Name .Values.nameOverride -}}
{{- if contains $name .Release.Name -}}
{{- .Release.Name | trunc 63 | trimSuffix "-" -}}
{{- else -}}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" -}}
{{- end -}}
{{- end -}}
{{- end -}}

{{- define "nocturne.api.fullname" -}}
{{- printf "%s-api" (include "nocturne.fullname" .) | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "nocturne.web.fullname" -}}
{{- printf "%s-web" (include "nocturne.fullname" .) | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "nocturne.bootstrap.fullname" -}}
{{- printf "%s-bootstrap" (include "nocturne.fullname" .) | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "nocturne.demo.fullname" -}}
{{- printf "%s-demo" (include "nocturne.fullname" .) | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{- define "nocturne.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" -}}
{{- end -}}

{{/* Common labels */}}
{{- define "nocturne.labels" -}}
helm.sh/chart: {{ include "nocturne.chart" . }}
{{ include "nocturne.selectorLabels" . }}
{{- if .Chart.AppVersion }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
{{- end }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end -}}

{{- define "nocturne.selectorLabels" -}}
app.kubernetes.io/name: {{ include "nocturne.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end -}}

{{- define "nocturne.api.selectorLabels" -}}
{{ include "nocturne.selectorLabels" . }}
app.kubernetes.io/component: api
{{- end -}}

{{- define "nocturne.web.selectorLabels" -}}
{{ include "nocturne.selectorLabels" . }}
app.kubernetes.io/component: web
{{- end -}}

{{- define "nocturne.demo.selectorLabels" -}}
{{ include "nocturne.selectorLabels" . }}
app.kubernetes.io/component: demo
{{- end -}}

{{- define "nocturne.serviceAccountName" -}}
{{- if .Values.serviceAccount.create -}}
{{- default (include "nocturne.fullname" .) .Values.serviceAccount.name -}}
{{- else -}}
{{- default "default" .Values.serviceAccount.name -}}
{{- end -}}
{{- end -}}

{{/*
Image references.

When `<component>.image.digest` is set, the image is referenced as
`<registry>/<repository>@<digest>` (deterministic pull, immune to
node-cache staleness on mutable tags like `:latest`). Otherwise falls
back to `<registry>/<repository>:<tag>`.
*/}}
{{- define "nocturne.api.image" -}}
{{- $reg := .Values.image.registry -}}
{{- $repo := .Values.api.image.repository -}}
{{- if .Values.api.image.digest -}}
{{- printf "%s/%s@%s" $reg $repo .Values.api.image.digest -}}
{{- else -}}
{{- $tag := default .Chart.AppVersion .Values.api.image.tag -}}
{{- printf "%s/%s:%s" $reg $repo $tag -}}
{{- end -}}
{{- end -}}

{{- define "nocturne.web.image" -}}
{{- $reg := .Values.image.registry -}}
{{- $repo := .Values.web.image.repository -}}
{{- if .Values.web.image.digest -}}
{{- printf "%s/%s@%s" $reg $repo .Values.web.image.digest -}}
{{- else -}}
{{- $tag := default .Chart.AppVersion .Values.web.image.tag -}}
{{- printf "%s/%s:%s" $reg $repo $tag -}}
{{- end -}}
{{- end -}}

{{- define "nocturne.bootstrap.image" -}}
{{- if .Values.bootstrap.image.digest -}}
{{- printf "%s/%s@%s" .Values.bootstrap.image.registry .Values.bootstrap.image.repository .Values.bootstrap.image.digest -}}
{{- else -}}
{{- printf "%s/%s:%s" .Values.bootstrap.image.registry .Values.bootstrap.image.repository .Values.bootstrap.image.tag -}}
{{- end -}}
{{- end -}}

{{- define "nocturne.demo.image" -}}
{{- $reg := .Values.image.registry -}}
{{- $repo := .Values.demo.image.repository -}}
{{- if .Values.demo.image.digest -}}
{{- printf "%s/%s@%s" $reg $repo .Values.demo.image.digest -}}
{{- else -}}
{{- $tag := default .Chart.AppVersion .Values.demo.image.tag -}}
{{- printf "%s/%s:%s" $reg $repo $tag -}}
{{- end -}}
{{- end -}}

{{/* Name of the Secret holding the instance key */}}
{{- define "nocturne.instanceKeySecretName" -}}
{{- if .Values.instanceKey.existingSecret -}}
{{- .Values.instanceKey.existingSecret -}}
{{- else -}}
{{- printf "%s-instance-key" (include "nocturne.fullname" .) -}}
{{- end -}}
{{- end -}}

{{- define "nocturne.instanceKeySecretKey" -}}
{{- default "instance-key" .Values.instanceKey.existingSecretKey -}}
{{- end -}}

{{/* Internal API URL used by the web container */}}
{{- define "nocturne.api.internalUrl" -}}
{{- printf "http://%s.%s.svc.cluster.local:%d" (include "nocturne.api.fullname" .) .Release.Namespace (int .Values.api.service.port) -}}
{{- end -}}
{{/* Internal web URL the API uses for chat-bot dispatch (rationale: ChatBotProvider) */}}
{{- define "nocturne.web.internalUrl" -}}
{{- printf "http://%s.%s.svc.cluster.local:%d" (include "nocturne.web.fullname" .) .Release.Namespace (int .Values.web.service.port) -}}
{{- end -}}

{{/*
The hosts of the Ingress, one per line: the ones the values name, or else the three that Nocturne
answers on. A wildcard matches one label, so share links need one of their own.
*/}}
{{- define "nocturne.ingress.hosts" -}}
{{- $base := .Values.baseDomain -}}
{{- $named := .Values.ingress.hosts | default (list .Values.ingress.host) | compact -}}
{{- join "\n" ($named | default (list $base (printf "*.%s" $base) (printf "*.share.%s" $base))) -}}
{{- end -}}

{{/*
The paths that the API serves itself, one per line. The web app serves the rest, and forwards the
other /api paths. The gateway of the Compose bundle has the same list, and routes for requests without
a cookie, which an Ingress cannot match (HelmIngressPathsTests).
*/}}
{{- define "nocturne.ingress.apiPaths" -}}
/api/auth/oidc
/api/auth/platform-access
/api/oauth
/.well-known
/hubs
/openapi
/pebble
/scalar
{{- end -}}

{{/* ============================================================
     Database helpers
     ============================================================ */}}

{{- define "nocturne.db.mode" -}}
{{- if .Values.postgresql.enabled -}}bundled{{- else -}}external{{- end -}}
{{- end -}}

{{- define "nocturne.db.host" -}}
{{- if .Values.postgresql.enabled -}}
{{- printf "%s-postgresql" .Release.Name -}}
{{- else -}}
{{- .Values.externalDatabase.host -}}
{{- end -}}
{{- end -}}

{{- define "nocturne.db.port" -}}
{{- if .Values.postgresql.enabled -}}5432{{- else -}}{{ .Values.externalDatabase.port }}{{- end -}}
{{- end -}}

{{- define "nocturne.db.database" -}}
{{- if .Values.postgresql.enabled -}}
{{- default "nocturne" .Values.postgresql.auth.database -}}
{{- else -}}
{{- .Values.externalDatabase.database -}}
{{- end -}}
{{- end -}}

{{- define "nocturne.db.sslMode" -}}
{{- if .Values.postgresql.enabled -}}prefer{{- else -}}{{ .Values.externalDatabase.sslMode }}{{- end -}}
{{- end -}}

{{/*
Name of a Postgres role. Anything but a plain name is refused, as is a name two roles share: a
runtime role that owns the tables could turn Row Level Security off.
The defaults here are for `helm upgrade --reuse-values` from a chart without databaseRoles.
Usage: {{ include "nocturne.db.role" (dict "ctx" . "role" "app") }}
Roles: app | migrator | web
*/}}
{{- define "nocturne.db.role" -}}
{{- $roles := .ctx.Values.databaseRoles | default (dict "app" "nocturne_app" "migrator" "nocturne_migrator" "web" "nocturne_web") -}}
{{- range $role := list "app" "migrator" "web" -}}
{{- if not (regexMatch "^[A-Za-z_][A-Za-z0-9_-]{0,62}$" (toString (index $roles $role))) -}}
{{- fail (printf "databaseRoles.%s must be a role name of letters, digits, _ and -, at most 63 characters" $role) -}}
{{- end -}}
{{- end -}}
{{- if ne (len (uniq (list (lower $roles.app) (lower $roles.migrator) (lower $roles.web)))) 3 -}}
{{- fail "databaseRoles.app, databaseRoles.migrator and databaseRoles.web must be three different roles" -}}
{{- end -}}
{{- index $roles .role -}}
{{- end -}}

{{/*
A value for a container's `env`, where Kubernetes expands `$(NAME)` and reads `$$` as `$`.
*/}}
{{- define "nocturne.envValue" -}}
{{- toString . | replace "$" "$$" -}}
{{- end -}}

{{/*
The API's connection string for a role, without the password. Each value is quoted by the rule of a
.NET connection string, in which `"` is doubled.
Usage: {{ include "nocturne.db.connectionString" (dict "ctx" . "role" "app") }}
*/}}
{{- define "nocturne.db.connectionString" -}}
{{- $parts := list -}}
{{- range $pair := list
      (list "Host" (include "nocturne.db.host" .ctx))
      (list "Port" (include "nocturne.db.port" .ctx))
      (list "Database" (include "nocturne.db.database" .ctx))
      (list "Username" (include "nocturne.db.role" .))
      (list "SslMode" (include "nocturne.db.sslMode" .ctx)) -}}
{{- $parts = append $parts (printf "%s=\"%s\"" (index $pair 0) (index $pair 1 | replace "\"" "\"\"")) -}}
{{- end -}}
{{- include "nocturne.envValue" (join ";" $parts) -}}
{{- end -}}

{{/* Name of the chart-managed bundled-DB Secret (or user-provided existingSecret) */}}
{{- define "nocturne.bundledDb.secretName" -}}
{{- if and .Values.postgresql.enabled .Values.postgresql.auth.existingSecret -}}
{{- .Values.postgresql.auth.existingSecret -}}
{{- else -}}
{{- printf "%s-db" (include "nocturne.fullname" .) -}}
{{- end -}}
{{- end -}}

{{/*
Returns the Secret name holding a given role's password.
Usage: {{ include "nocturne.db.passwordSecret" (dict "ctx" . "role" "app") }}
Roles: app | migrator | web | postgres (postgres only valid in bundled mode)
*/}}
{{- define "nocturne.db.passwordSecret" -}}
{{- $ctx := .ctx -}}
{{- $role := .role -}}
{{- if $ctx.Values.postgresql.enabled -}}
{{- include "nocturne.bundledDb.secretName" $ctx -}}
{{- else -}}
{{- if eq $role "app" -}}{{ $ctx.Values.externalDatabase.appSecret.existingSecret }}
{{- else if eq $role "migrator" -}}{{ $ctx.Values.externalDatabase.migratorSecret.existingSecret }}
{{- else if eq $role "web" -}}{{ $ctx.Values.externalDatabase.webSecret.existingSecret }}
{{- end -}}
{{- end -}}
{{- end -}}

{{/*
Bitnami's own auth Secret name and key for the postgres superuser password.
Defaults to <release>-postgresql / postgres-password unless the user provided
postgresql.auth.existingSecret + custom secretKeys.
*/}}
{{- define "nocturne.bundledPostgresSuperSecret" -}}
{{- if .Values.postgresql.auth.existingSecret -}}
{{- .Values.postgresql.auth.existingSecret -}}
{{- else -}}
{{- printf "%s-postgresql" .Release.Name -}}
{{- end -}}
{{- end -}}

{{- define "nocturne.bundledPostgresSuperKey" -}}
{{- default "postgres-password" .Values.postgresql.auth.secretKeys.adminPasswordKey -}}
{{- end -}}

{{- define "nocturne.db.passwordKey" -}}
{{- $ctx := .ctx -}}
{{- $role := .role -}}
{{- if $ctx.Values.postgresql.enabled -}}
{{- printf "%s-password" $role -}}
{{- else -}}
{{- if eq $role "app" -}}{{ $ctx.Values.externalDatabase.appSecret.existingSecretKey }}
{{- else if eq $role "migrator" -}}{{ $ctx.Values.externalDatabase.migratorSecret.existingSecretKey }}
{{- else if eq $role "web" -}}{{ $ctx.Values.externalDatabase.webSecret.existingSecretKey }}
{{- end -}}
{{- end -}}
{{- end -}}

{{/*
"true" when a removed toggle (api.autoscaling, api.pdb, web.autoscaling) asks to
be on, whether given as a map with `enabled` or as a bare scalar, and whether
the value is a bool, 1, or "true" in any case.
*/}}
{{- define "nocturne.removedToggleOn" -}}
{{- $v := . -}}
{{- if kindIs "map" . -}}{{- $v = get . "enabled" -}}{{- end -}}
{{- if has (lower (toString $v)) (list "true" "1") -}}true{{- end -}}
{{- end -}}
