{{/*
Expand the name of the chart.
*/}}
{{- define "halopsa-mcp.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Create a default fully qualified app name.
*/}}
{{- define "halopsa-mcp.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{/*
Create chart name and version as used by the chart label.
*/}}
{{- define "halopsa-mcp.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Container image reference. Prefer image.digest (sha256:...) in production;
falls back to repository:tag or Chart.AppVersion when digest is unset.
*/}}
{{- define "halopsa-mcp.image" -}}
{{- if .Values.image.digest -}}
{{- printf "%s@%s" .Values.image.repository .Values.image.digest -}}
{{- else -}}
{{- printf "%s:%s" .Values.image.repository (.Values.image.tag | default .Chart.AppVersion) -}}
{{- end -}}
{{- end -}}

{{/*
Common labels
*/}}
{{- define "halopsa-mcp.labels" -}}
helm.sh/chart: {{ include "halopsa-mcp.chart" . }}
{{ include "halopsa-mcp.selectorLabels" . }}
{{- if .Chart.AppVersion }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
{{- end }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{/*
Selector labels
*/}}
{{- define "halopsa-mcp.selectorLabels" -}}
app.kubernetes.io/name: {{ include "halopsa-mcp.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{/*
Create the name of the service account to use
*/}}
{{- define "halopsa-mcp.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "halopsa-mcp.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- default "default" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{/*
Fails the render when nothing would encrypt the DataProtection key ring, since the server refuses to start then.
*/}}
{{- define "halopsa-mcp.dataProtectionCheck" -}}
{{- $dp := .Values.halopsa.dataProtection }}
{{- $viaEnv := false }}
{{- range .Values.extraEnv }}
{{- if has .name (list "HALOPSA_DPKEY_SECRET" "HALOPSA_DPKEY_SECRET_FILE" "HALOPSA_DPKEY_CERT_FILE") }}
{{- $viaEnv = true }}
{{- end }}
{{- end }}
{{- if not (or $dp.secret.existingSecret $dp.certificate.existingSecret $dp.unencrypted $viaEnv) }}
{{- fail "halopsa.dataProtection.secret.existingSecret (or halopsa.dataProtection.certificate.existingSecret) is required: the server refuses to start with an unencrypted key ring" }}
{{- end }}
{{- end }}

{{/*
Stop an upgrade that still sets features removed in 4.0, which would otherwise be dropped silently.
*/}}
{{- define "halopsa-mcp.removedValuesCheck" -}}
{{- range $name := list "workflow" "proposals" "triggers" "clientCredentials" "playbooks" }}
{{- if dig $name "enabled" false $.Values.halopsa }}
{{- fail (printf "halopsa.%s was removed in 4.0. Take it out of your values; see docs/MIGRATION-4.0.md." $name) }}
{{- end }}
{{- end }}
{{- end }}
