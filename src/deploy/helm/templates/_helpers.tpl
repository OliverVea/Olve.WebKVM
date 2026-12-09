{{/*
The bundled Dex runs when auth.mode is dex, unless auth.bundled is false (an existing Dex at auth.issuer).
*/}}
{{- define "app.dexEnabled" -}}
{{- $auth := .Values.auth | default dict -}}
{{- and (eq ($auth.mode | default "") "dex") (ne (toString $auth.bundled) "false") -}}
{{- end -}}

{{/*
The Secret holding the bundled Dex's GitHub app credentials: the chart's own from dex.github, else dex.githubSecret.
*/}}
{{- define "app.dexGitHubSecret" -}}
{{- if .Values.dex.github -}}{{ .Release.Name }}-dex-github{{- else -}}{{ .Values.dex.githubSecret }}{{- end -}}
{{- end -}}

{{/*
The server's settings: .Values.config, with .Values.auth (when set) mapped onto Auth__*. As YAML, for fromYaml.
  mode: none                       # Auth__Disable=true: every endpoint is anonymous
  mode: dex, issuer, bundled?, clientId?, frontendClientId?, allow: { subjects, users, orgs, emails }
*/}}
{{- define "app.config" -}}
{{- $c := deepCopy (.Values.config | default dict) -}}
{{- if .Values.persistence.enabled -}}
{{- $_ := set $c "Storage__Mode" "Persistent" -}}
{{- $_ := set $c "Storage__Directory" .Values.persistence.mountPath -}}
{{- end -}}
{{- with .Values.auth -}}
{{- $mode := .mode | default "" -}}
{{- if eq $mode "none" -}}
{{- $_ := set $c "Auth__Disable" "true" -}}
{{- else if eq $mode "dex" -}}
{{- if not .issuer -}}
{{- fail "auth.mode dex needs auth.issuer (https://<host>/dex)" -}}
{{- end -}}
{{- $clientId := .clientId | default $.Chart.Name -}}
{{- $_ := set $c "Auth__Authority" .issuer -}}
{{- $_ := set $c "Auth__Audience" $clientId -}}
{{- $_ := set $c "Auth__FrontendAuthority" .issuer -}}
{{- $_ := set $c "Auth__FrontendAudience" (.frontendClientId | default $clientId) -}}
{{- if hasPrefix "http://" .issuer -}}
{{- $_ := set $c "Auth__RequireHttpsMetadata" "false" -}}
{{- end -}}
{{- $allow := .allow | default dict -}}
{{- if not (or $allow.subjects $allow.users $allow.orgs $allow.emails) -}}
{{- fail "auth.mode dex needs auth.allow (subjects, users, orgs or emails): an upstream such as GitHub lets anyone sign in" -}}
{{- end -}}
{{- range $kind := list "subjects" "users" "orgs" "emails" -}}
{{- range $i, $v := (get $allow $kind | default list) -}}
{{- $_ := set $c (printf "Auth__Allow__%s__%d" (title $kind) $i) $v -}}
{{- end -}}
{{- end -}}
{{- else if $mode -}}
{{- fail (printf "auth.mode must be none or dex, got %q" $mode) -}}
{{- end -}}
{{- end -}}
{{- range $name, $token := (.Values.machineTokens | default dict) -}}
{{- if $token -}}
{{- $_ := set $c (printf "Auth__Tokens__%s" $name) (sha256sum $token) -}}
{{- end -}}
{{- end -}}
{{- if not (or (get $c "Auth__Authority") (get $c "Auth__SigningKey") (eq (toString (get $c "Auth__Disable")) "true")) -}}
{{- fail "auth is not configured: set auth (mode none or dex) or config.Auth__*" -}}
{{- end -}}
{{- toYaml $c -}}
{{- end -}}
