{{/*
The name of the bundled database's objects and of its Secret. It follows the release and not
fullnameOverride, so that a new override does not start an empty database beside the old one. A
StatefulSet's name has at most 52 characters: its pods carry it in a label, with a hash.
*/}}
{{- define "nocturne.postgres.fullname" -}}
{{- printf "%s-postgres" (.Release.Name | trunc 43 | trimSuffix "-") -}}
{{- end -}}

{{/* Fixed for the life of the StatefulSet, so without the chart's name, which nameOverride changes. */}}
{{- define "nocturne.postgres.selectorLabels" -}}
app.kubernetes.io/instance: {{ .Release.Name }}
app.kubernetes.io/component: postgres
{{- end -}}

{{/*
The image of the bundled database. `helm upgrade --reuse-values` brings the values of the previous
chart instead of this chart's defaults, and with them the Bitnami image, which cannot run here.
*/}}
{{- define "nocturne.postgres.image" -}}
{{- $image := .Values.postgresql.image | default dict -}}
{{- if or (not $image.repository) (contains "bitnami" (toString $image.repository)) -}}
{{- fail "postgresql.image must name the official postgres image or a copy of it. Remove postgresql.image from your values, and pass your values file with -f, or use --reset-then-reuse-values (Helm 3.14) instead of --reuse-values." -}}
{{- end -}}
{{- if $image.digest -}}
{{- printf "%s/%s@%s" $image.registry $image.repository $image.digest -}}
{{- else -}}
{{- printf "%s/%s:%s" $image.registry $image.repository (toString $image.tag) -}}
{{- end -}}
{{- end -}}

{{/*
Stops an install or upgrade that would put the API on another database than the one with the data.
`lookup` finds nothing when the chart is rendered without a cluster (helm template, Argo CD), so
nothing is stopped there; the README says so.
*/}}
{{- define "nocturne.postgres.guard" -}}
{{- $readme := "https://github.com/nightscout/nocturne/blob/main/deploy/helm/nocturne/README.md" -}}
{{- $ns := .Release.Namespace -}}
{{- $pg := .Values.postgresql -}}
{{- if and $pg.enabled .Values.externalDatabase.host -}}
{{- fail "Set EITHER postgresql.enabled OR externalDatabase.host, not both" -}}
{{- end -}}

{{- $name := include "nocturne.postgres.fullname" . -}}
{{- $oldName := printf "%s-postgresql" .Release.Name -}}
{{- $set := lookup "apps/v1" "StatefulSet" $ns $name -}}
{{- $oldSet := lookup "apps/v1" "StatefulSet" $ns $oldName -}}
{{- $hasSet := eq (dig "metadata" "labels" "app.kubernetes.io/instance" "" $set) .Release.Name -}}
{{- $hasOldSet := eq (dig "metadata" "labels" "app.kubernetes.io/instance" "" $oldSet) .Release.Name -}}

{{- /* The StatefulSets are found also when fullnameOverride changes the Deployment's name. */ -}}
{{- $api := lookup "apps/v1" "Deployment" $ns (include "nocturne.api.fullname" .) -}}
{{- if and (or $api $hasSet $hasOldSet) (not $pg.uninstallAcknowledge) -}}
{{- $wasBundled := or $hasSet $hasOldSet -}}
{{- range (dig "spec" "template" "spec" "initContainers" list $api) -}}
{{- if eq .name "wait-for-postgres" -}}{{- $wasBundled = true -}}{{- end -}}
{{- end -}}
{{- if and $wasBundled (not $pg.enabled) -}}
{{- fail (printf "\n\nNothing was changed. This release uses the database in the cluster, and postgresql.enabled is now false: Nocturne would start on externalDatabase, without the data it has now.\nMove the data first, then upgrade with postgresql.uninstallAcknowledge=true.\n%s#changing-between-the-bundled-and-an-external-database\n" $readme) -}}
{{- else if and $pg.enabled (not $wasBundled) -}}
{{- fail (printf "\n\nNothing was changed. This release uses an external database, and postgresql.enabled is now true: Nocturne would start on the database in the cluster, without the data it has now.\nTo do this, upgrade with postgresql.uninstallAcknowledge=true, then move the data.\n%s#changing-between-the-bundled-and-an-external-database\n" $readme) -}}
{{- end -}}
{{- end -}}

{{- if and $pg.enabled (not $pg.bitnamiDataExported) -}}
{{- /* The new volume proves nothing: it is there too after a rollback to the old database. */ -}}
{{- $old := "" -}}
{{- $oldClaim := lookup "v1" "PersistentVolumeClaim" $ns (printf "data-%s-0" $oldName) -}}
{{- if $hasOldSet -}}
{{- $old = printf "StatefulSet %s" $oldName -}}
{{- else if and (eq (dig "metadata" "labels" "app.kubernetes.io/instance" "" $oldClaim) .Release.Name) (not $hasSet) -}}
{{- $old = printf "PersistentVolumeClaim data-%s-0" $oldName -}}
{{- end -}}
{{- if and $old (not $hasOldSet) (lookup "v1" "PersistentVolumeClaim" $ns (printf "data-%s-0" $name)) -}}
{{- fail (printf "\n\nNothing was changed. Both the volume of the old Bitnami database (%s) and the volume of the new one (PersistentVolumeClaim data-%s-0) are in namespace %s, and this chart uses the new one.\nIf you finished the move to the new database, upgrade with postgresql.bitnamiDataExported=true and import nothing: an import replaces the data that Nocturne has now.\nIf you went back to the old database after the move, export it again first.\n%s#moving-from-the-bitnami-database\n" $old $name $ns $readme) -}}
{{- else if $old -}}
{{- fail (printf "\n\nNothing was changed. Your data is in the old Bitnami database of this release (%s in namespace %s). This chart has a new database, which starts empty and does not read the old one.\nExport the data first, then upgrade with postgresql.bitnamiDataExported=true and import it.\n%s#moving-from-the-bitnami-database\n" $old $ns $readme) -}}
{{- end -}}
{{- end -}}

{{- if $pg.enabled -}}
{{- $primary := $pg.primary | default dict -}}
{{- if or (eq (toString $pg.architecture) "replication")
      (include "nocturne.removedToggleOn" ($pg.metrics | default dict))
      (dig "persistence" "existingClaim" "" $primary) -}}
{{- fail (printf "postgresql.architecture, postgresql.metrics and postgresql.primary.persistence.existingClaim have been removed: the chart's database is one pod with a volume of its own, and reads only the values in values.yaml (%s#bundled-postgres-quickstart-not-for-production)." $readme) -}}
{{- end -}}
{{- end -}}
{{- end -}}
