#!/usr/bin/env bash
# Case tests for infra/scripts/smoke.sh and infra/scripts/api-signin-mode.sh (ADR-022 section 2).
# Nothing here touches Azure, GitHub or Google: the site is infra/scripts/tests/fake-site.mjs on localhost with a
# throwaway certificate, and `az` is infra/scripts/tests/fake-az.sh reading fixture files.
#
# Needs: bash, jq, curl, openssl, node. On a machine without jq (Git Bash on Windows), run it in a container, for example:
#   docker run --rm --network none -v "<repo>:/repo:ro" -w /repo <an image with bash, jq, curl, openssl and node> \
#     bash infra/scripts/tests/smoke-cases.sh
# Exit code 0 when every case behaves as expected, 1 otherwise. Takes about two minutes (the retry cases wait on purpose).
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
scripts="$here/.."
for tool in jq curl openssl node; do
  command -v "$tool" > /dev/null || { echo "smoke-cases.sh needs $tool"; exit 1; }
done

port="${SMOKE_TEST_PORT:-18443}"
tmp="$(mktemp -d)"
site_pid=""
stop_site() { if [ -n "$site_pid" ]; then kill "$site_pid" 2>/dev/null; wait "$site_pid" 2>/dev/null; site_pid=""; fi; }
trap 'stop_site; rm -rf "$tmp"' EXIT

openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=localhost" -addext "subjectAltName=DNS:localhost" \
  -keyout "$tmp/key.pem" -out "$tmp/cert.pem" 2>/dev/null || { echo "could not create the throwaway certificate"; exit 1; }
mkdir -p "$tmp/bin"
cp "$here/fake-az.sh" "$tmp/bin/az"
chmod +x "$tmp/bin/az"

API_IMAGE="ghcr.io/example/tether-api:1111111111111111111111111111111111111111"
WEB_IMAGE="ghcr.io/example/tether-web:1111111111111111111111111111111111111111"
ENTRA_ID="12345678-90ab-4cde-8f01-234567890abc"
pass=0
fail=0

# write_azure <dir> [key=value ...]   Fixture set for the fake az. Keys and defaults:
#   env=Production  devlogin=no|yes|lower  active=1|2  ready=yes|no  auth=off|on|missing|other-client  image=<ref>  api=yes|no
#   web=external|internal|no-ingress|missing (the web app's ingress, for close-web.sh)
#   apiingress=internal|external|none|text|portmap|portmap-internal (the API app's live ingress; text = "false" as a string; portmap = an external additional port)  webtrust=no|yes|switch|unreadable (GLS-01)
#   mark=<file>[,<file>...]  empty marker files the fake az reacts to: az-down, auth-unreadable, patch-refused, patch-ignored, cli-refused, cli-ignored
write_azure() {
  local dir="$1"; shift
  local env=Production devlogin=no active=1 ready=yes auth=off image="$API_IMAGE" api=yes web=external mark="" apiingress=internal webtrust=no kv
  for kv in "$@"; do
    case "${kv%%=*}" in
      env) env="${kv#*=}" ;; devlogin) devlogin="${kv#*=}" ;; active) active="${kv#*=}" ;; ready) ready="${kv#*=}" ;;
      auth) auth="${kv#*=}" ;; image) image="${kv#*=}" ;; api) api="${kv#*=}" ;; web) web="${kv#*=}" ;; mark) mark="${kv#*=}" ;;
      apiingress) apiingress="${kv#*=}" ;; webtrust) webtrust="${kv#*=}" ;;
    esac
  done
  rm -rf "$dir"; mkdir -p "$dir"
  local sub="/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/Microsoft.App/containerApps"
  local extra_env='[]'
  case "$devlogin" in
    yes) extra_env='[{"name":"Auth__DevLogin__Enabled","value":"false"}]' ;;
    lower) extra_env='[{"name":"auth__devlogin__enabled","value":"true"}]' ;;
  esac
  local ready_name="tether-api--r2"
  [ "$ready" = "yes" ] || ready_name="tether-api--r1"
  : > "$dir/names.txt"
  if [ "$api" = "yes" ]; then
    printf 'tether-api\n' >> "$dir/names.txt"
    local api_ingress='{"external":false,"targetPort":8080}'
    case "$apiingress" in external) api_ingress='{"external":true,"targetPort":8080}' ;; none) api_ingress='null' ;; text) api_ingress='{"external":"false"}' ;;
      portmap) api_ingress='{"external":false,"targetPort":8080,"additionalPortMappings":[{"external":false,"targetPort":9000},{"external":true,"targetPort":9001}]}' ;;
      portmap-internal) api_ingress='{"external":false,"targetPort":8080,"additionalPortMappings":[{"external":false,"targetPort":9000}]}' ;; esac
    jq -n --arg id "$sub/tether-api" --arg ready "$ready_name" --argjson ingress "$api_ingress" \
      '{id:$id, properties:{latestRevisionName:"tether-api--r2", latestReadyRevisionName:$ready, configuration:{ingress:$ingress},
        template:{scale:{minReplicas:1}, containers:[{name:"api", env:[{name:"ASPNETCORE_ENVIRONMENT", value:"Production"}, {name:"Security__TrustedProxyNetworks__0", value:"10.0.0.0/8"}]}]}}}' > "$dir/app-tether-api.json"
    jq -n --arg env "$env" --arg image "$image" --argjson extra "$extra_env" --argjson two "$([ "$active" = "2" ] && echo true || echo false)" '
      def rev($name; $active): {name:$name, properties:{active:$active, provisioningState:"Provisioned", healthState:"Healthy", runningState:"Running", replicas:1,
        template:{containers:[{name:"api", image:$image, env:([{name:"ASPNETCORE_ENVIRONMENT", value:$env}, {name:"ConnectionStrings__Default", secretRef:"db-connection"}] + $extra)}]}}};
      {value:[rev("tether-api--r1"; $two), rev("tether-api--r2"; true)]}' > "$dir/revisions-tether-api.json"
  fi
  if [ "$web" != "missing" ]; then
    printf 'tether-web\n' >> "$dir/names.txt"
    local ingress='{"external":true,"targetPort":3000}'
    case "$web" in internal) ingress='{"external":false,"targetPort":3000}' ;; no-ingress) ingress='null' ;; esac
    local web_env='[]'
    case "$webtrust" in yes) web_env='[{"name":"security__trustedproxies__0","value":"10.0.0.5"}]' ;; switch) web_env='[{"name":"ASPNETCORE_FORWARDEDHEADERS_ENABLED","value":"true"}]' ;; esac
    local web_template='{"scale":{"minReplicas":0},"containers":[{"name":"web","env":'"$web_env"'}]}'
    [ "$webtrust" != "unreadable" ] || web_template='{"scale":{"minReplicas":0}}'
    jq -n --arg id "$sub/tether-web" --argjson ingress "$ingress" --argjson template "$web_template" \
      '{id:$id, properties:{latestRevisionName:"tether-web--r1", latestReadyRevisionName:"tether-web--r1", configuration:{ingress:$ingress},
        environmentId:"/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg/providers/Microsoft.App/managedEnvironments/env",
        template:$template}}' > "$dir/app-tether-web.json"
    jq -n --arg image "$WEB_IMAGE" '{value:[{name:"tether-web--r1", properties:{active:true, provisioningState:"Provisioned", healthState:"Healthy", runningState:"Running", replicas:0,
        template:{containers:[{name:"web", image:$image, env:[]}]}}}]}' > "$dir/revisions-tether-web.json"
  fi
  local marker
  local -a markers=()
  IFS=',' read -r -a markers <<< "$mark"
  for marker in "${markers[@]}"; do [ -z "$marker" ] || touch "$dir/$marker"; done
  case "$auth" in
    on) jq -n --arg id "$ENTRA_ID" '{properties:{platform:{enabled:true}, globalValidation:{unauthenticatedClientAction:"RedirectToLoginPage"}, identityProviders:{azureActiveDirectory:{enabled:true, registration:{clientId:$id}}}}}' > "$dir/auth.json" ;;
    other-client) jq -n '{properties:{platform:{enabled:true}, globalValidation:{unauthenticatedClientAction:"RedirectToLoginPage"}, identityProviders:{azureActiveDirectory:{enabled:true, registration:{clientId:"99999999-9999-4999-8999-999999999999"}}}}}' > "$dir/auth.json" ;;
    off) jq -n '{properties:{platform:{enabled:false}, globalValidation:{unauthenticatedClientAction:"AllowAnonymous"}, identityProviders:{}}}' > "$dir/auth.json" ;;
    missing) ;;
  esac
}

start_site() { # $1 = scenario
  stop_site
  PORT="$port" SCENARIO="$1" TLS_KEY="$tmp/key.pem" TLS_CERT="$tmp/cert.pem" node "$here/fake-site.mjs" > "$tmp/site.log" 2>&1 &
  site_pid=$!
  for _ in $(seq 1 50); do
    if [ "$(curl --silent --cacert "$tmp/cert.pem" --output /dev/null --write-out '%{http_code}' "https://localhost:${port}/ready" 2>/dev/null)" != "000" ]; then return 0; fi
    sleep 0.1
  done
  echo "the fake site did not start"; cat "$tmp/site.log"; return 1
}

report() { # $1 name, $2 problems, $3 output
  if [ -z "$2" ]; then pass=$((pass + 1)); echo "ok    $1"
  else
    fail=$((fail + 1)); echo "FAIL  $1: $2"
    local line
    while IFS= read -r line; do echo "        | $line"; done <<< "$3"
  fi
}

# smoke_case "<name>" <scenario> <gate> <web_public> <want exit> <want gate_verified yes|no|closed> <want breach yes|no> [azure key=value ...] [-- VAR=value ...]
#   The wait for the Microsoft layer needs ONE clear answer here (fast); the cases about that wait ask for the real three.
smoke_case() {
  local name="$1" scenario="$2" gate="$3" web_public="$4" want_rc="$5" want_verified="$6" want_breach="$7"
  shift 7
  local -a azure=() extra=()
  while [ "$#" -gt 0 ] && [ "$1" != "--" ]; do azure+=("$1"); shift; done
  [ "$#" -gt 0 ] && shift
  extra=("$@")
  write_azure "$tmp/az" "${azure[@]}"
  start_site "$scenario" || { report "$name" "fake site failed to start" ""; return; }
  : > "$tmp/github-output"
  local output rc=0
  output="$(env PATH="$tmp/bin:$PATH" FAKE_AZ_DIR="$tmp/az" CURL_CA_BUNDLE="$tmp/cert.pem" GITHUB_OUTPUT="$tmp/github-output" \
    RESOURCE_GROUP=rg API_APP_NAME=tether-api WEB_APP_NAME=tether-web WEB_FQDN="localhost:${port}" WEB_PUBLIC="$web_public" GATE="$gate" \
    EXPECTED_API_IMAGE="$API_IMAGE" TETHER_EASYAUTH_CLIENT_ID="$ENTRA_ID" \
    SMOKE_WAIT_SECONDS=2 SMOKE_GATE_WAIT_SECONDS=4 SMOKE_POLL_SECONDS=1 SMOKE_ENTRA_CLEAR_ANSWERS=1 "${extra[@]}" bash "$scripts/smoke.sh" 2>&1)" || rc=$?
  stop_site
  local problems="" verified=no breached=no
  grep -q -x 'gate_verified=true' "$tmp/github-output" && verified=yes
  # closed: nothing is public, so no gate is verified; smoke.sh says closed_verified instead.
  if [ "$verified" = "no" ] && grep -q -x 'closed_verified=true' "$tmp/github-output"; then verified=closed; fi
  grep -q -x 'breach=true' "$tmp/github-output" && breached=yes
  [ "$rc" -eq "$want_rc" ] || problems="exit code $rc, expected $want_rc"
  [ "$verified" = "$want_verified" ] || problems="${problems:+$problems; }gate_verified written: $verified, expected $want_verified"
  [ "$breached" = "$want_breach" ] || problems="${problems:+$problems; }breach written: $breached, expected $want_breach"
  # The log is public: no web address, URL, cookie or identifier may be printed.
  if grep -q -E 'localhost|https?://|__Host-cc\.signin=|state=|'"$ENTRA_ID" <<< "$output"; then problems="${problems:+$problems; }an address, URL, cookie or identifier was printed"; fi
  report "$name" "$problems" "$output"
}

# mode_case "<name>" "<expected output>" <query> <app> [azure key=value ...] [-- down]
mode_case() {
  local name="$1" want="$2" query="$3" app="$4"
  shift 4
  local -a azure=()
  while [ "$#" -gt 0 ] && [ "$1" != "--" ]; do azure+=("$1"); shift; done
  write_azure "$tmp/az" "${azure[@]}"
  if [ "${2-}" = "down" ]; then touch "$tmp/az/az-down"; fi
  local got rc=0
  got="$(env PATH="$tmp/bin:$PATH" FAKE_AZ_DIR="$tmp/az" bash "$scripts/api-signin-mode.sh" rg "$app" "$query" 2>&1)" || rc=$?
  local problems=""
  [ "$rc" -eq 0 ] || problems="exit code $rc"
  [ "$got" = "$want" ] || problems="${problems:+$problems; }printed '$got', expected '$want'"
  report "$name" "$problems" "$got"
}

# close_case "<name>" <want exit> "<text the output must contain>" <calls: changed|unchanged> [azure key=value ...]
#   changed   = it must have tried to change the web ingress;  unchanged = it must not have sent any change at all.
close_case() {
  local name="$1" want_rc="$2" want_text="$3" want_calls="$4"
  shift 4
  write_azure "$tmp/az" "$@"
  local output rc=0
  output="$(env PATH="$tmp/bin:$PATH" FAKE_AZ_DIR="$tmp/az" CLOSE_WAIT_SECONDS=2 CLOSE_POLL_SECONDS=1 \
    bash "$scripts/close-web.sh" rg tether-web "$tmp/close.err" 2>&1)" || rc=$?
  local problems="" calls=""
  [ -f "$tmp/az/calls.log" ] && calls="$(cat "$tmp/az/calls.log")"
  [ "$rc" -eq "$want_rc" ] || problems="exit code $rc, expected $want_rc"
  grep -q -F -- "$want_text" <<< "$output" || problems="${problems:+$problems; }output lacks '$want_text'"
  # Azure's own error text goes to the file the caller masks, never straight to the (public) log.
  if grep -q -F 'leaky-domain' <<< "$output"; then problems="${problems:+$problems; }Azure error text was printed"; fi
  # The emergency stop touches the web app only: never the API, never a deployment.
  if grep -q -E 'tether-api|deployment' <<< "$calls"; then problems="${problems:+$problems; }it called something about the API or a deployment"; fi
  local changed=unchanged
  if grep -q -E ' patch |containerapp ingress update' <<< "$calls"; then changed=changed; fi
  [ "$changed" = "$want_calls" ] || problems="${problems:+$problems; }change calls: $changed, expected $want_calls"
  report "$name" "$problems" "$output"
}

echo "== close-web.sh (the emergency stop and the first move of fail-closed) =="
close_case "public ingress -> made internal by the one-field PATCH"        0 "no public address"           changed   web=external
close_case "already internal -> nothing is changed"                        0 "already internal"            unchanged web=internal
close_case "no ingress at all -> nothing is changed"                       0 "has no ingress"              unchanged web=no-ingress
close_case "the web app does not exist -> nothing to close"                0 "does not exist"              unchanged web=missing
close_case "works with no API app at all"                                  0 "no public address"           changed   web=external api=no
close_case "PATCH refused -> the second way closes it"                     0 "no public address"           changed   web=external mark=patch-refused
close_case "PATCH accepted but nothing changed -> the second way closes it" 0 "no public address"          changed   web=external mark=patch-ignored
close_case "both ways refused -> fails loudly with the portal step"        1 "COULD NOT BE CONFIRMED"      changed   web=external mark=patch-refused,cli-refused
close_case "both ways accepted but nothing changed -> fails loudly"        1 "COULD NOT BE CONFIRMED"      changed   web=external mark=patch-ignored,cli-ignored
close_case "Azure cannot be read -> fails loudly"                          1 "COULD NOT BE CONFIRMED"      changed   web=external mark=az-down

# live_case "<name>" <want exit> "<text the output must contain>" <images: as-given|adopted-live|-> ACCESS GATE_ONLY RELEASE_SHA <commit: live|ahead> [azure key=value ...]
#   commit=live: the run's images are the ones that are live. commit=ahead: main has moved on, the run's images are newer.
live_case() {
  local name="$1" want_rc="$2" want_text="$3" want_images="$4" access="$5" gate_only="$6" release="$7" commit="$8"
  shift 8
  write_azure "$tmp/az" "$@"
  local api_image="$API_IMAGE" web_image="$WEB_IMAGE"
  if [ "$commit" = "ahead" ]; then
    api_image="ghcr.io/example/tether-api:3333333333333333333333333333333333333333"
    web_image="ghcr.io/example/tether-web:3333333333333333333333333333333333333333"
  fi
  : > "$tmp/github-output"; : > "$tmp/github-env"
  local output rc=0
  output="$(env PATH="$tmp/bin:$PATH" FAKE_AZ_DIR="$tmp/az" GITHUB_OUTPUT="$tmp/github-output" GITHUB_ENV="$tmp/github-env" \
    ACCESS="$access" GATE_ONLY="$gate_only" RELEASE_SHA="$release" BUILT_IN_THIS_RUN=false RESOURCE_GROUP=rg \
    TETHER_API_APP_NAME=tether-api TETHER_WEB_APP_NAME=tether-web TETHER_API_IMAGE="$api_image" TETHER_WEB_IMAGE="$web_image" \
    TETHER_EASYAUTH_CLIENT_ID="$ENTRA_ID" bash "$scripts/live-rules.sh" 2>&1)" || rc=$?
  local problems="" images="-"
  grep -q -x 'images=as-given' "$tmp/github-output" && images=as-given
  grep -q -x 'images=adopted-live' "$tmp/github-output" && images=adopted-live
  [ "$rc" -eq "$want_rc" ] || problems="exit code $rc, expected $want_rc"
  grep -q -F -- "$want_text" <<< "$output" || problems="${problems:+$problems; }output lacks '$want_text'"
  [ "$images" = "$want_images" ] || problems="${problems:+$problems; }images: $images, expected $want_images"
  if [ "$want_images" = "adopted-live" ]; then
    # The later steps must deploy exactly what is live, for both apps.
    grep -q -x "TETHER_API_IMAGE=$API_IMAGE" "$tmp/github-env" && grep -q -x "TETHER_WEB_IMAGE=$WEB_IMAGE" "$tmp/github-env" \
      || problems="${problems:+$problems; }the live images were not handed to the later steps"
  elif [ -s "$tmp/github-env" ]; then
    problems="${problems:+$problems; }images were changed although nothing was adopted"
  fi
  if grep -q -E 'ghcr\.io|leaky-domain|'"$ENTRA_ID" <<< "$output"; then problems="${problems:+$problems; }an image reference, Azure error text or identifier was printed"; fi
  report "$name" "$problems" "$output"
}

echo "== live-rules.sh (what a run may do, given what is live) =="
live_case "invited: Production API, Entra off -> allowed"                         0 "Live API sign-in mode: google" as-given     invited false "" live auth=off
live_case "invited: no auth settings at all (404) counts as off -> allowed"       0 "Microsoft sign-in on the web app: off" as-given invited false "" live auth=missing
live_case "invited: the live API is Development -> refused"                       1 "not a Production API without dev login" -   invited true  "" live env=Development auth=on
live_case "invited: Entra on and not gate_only -> refused"                        1 "take the Microsoft gate off AND deploy code" - invited false "" live auth=on
live_case "invited: Entra on, gate_only, live images are this commit -> allowed"  0 "Only the access mode changes" as-given       invited true  "" live auth=on
live_case "invited: the auth settings cannot be read -> unknown -> refused"       1 "could not say whether the Microsoft gate is on or off" - invited true "" live auth=on mark=auth-unreadable
live_case "invited: unreadable settings refuse even without gate_only"            1 "could not say whether the Microsoft gate is on or off" - invited false "" live auth=off mark=auth-unreadable
live_case "invited: gate_only but main has moved on -> refused (strict)"          1 "gate_only was refused" -                      invited true  "" ahead auth=on
live_case "team rollback: gate_only, main has moved on, live API Production -> keeps the live images" 0 "the images that are LIVE are kept" adopted-live team true "" ahead auth=off
live_case "team rollback: same, with Entra already on -> keeps the live images"   0 "the images that are LIVE are kept" adopted-live team true "" ahead auth=on
live_case "team rollback: live API is Development -> refused, nothing adopted"    1 "gate_only was refused" -                      team    true  "" ahead env=Development auth=off
live_case "team rollback: a dev-login variable on the live API -> refused"        1 "gate_only was refused" -                      team    true  "" ahead devlogin=yes auth=off
live_case "team rollback: a release_sha was given and is not what is live -> refused" 1 "gate_only was refused" -                  team    true  "0123456789abcdef0123456789abcdef01234567" ahead auth=off
live_case "team rollback: two revisions active (live image unknown) -> refused"   1 "gate_only was refused" -                      team    true  "" ahead active=2 auth=off
live_case "team: gate_only and the live images are this commit -> nothing adopted" 0 "Only the access mode changes" as-given       team    true  "" live auth=off
live_case "team: an ordinary run is not held to the live images"                  0 "Live API sign-in mode: google" as-given       team    false "" ahead auth=on
live_case "team: unreadable auth settings do not block putting the gate back"     0 "Microsoft sign-in on the web app: unknown" as-given team false "" live auth=on mark=auth-unreadable

# guard_case "<name>" <want exit> "<text>" <file>
guard_case() {
  local name="$1" want_rc="$2" want_text="$3" file="$4" output rc=0 problems=""
  output="$(bash "$scripts/release-guard.sh" "$file" "the template" 2>&1)" || rc=$?
  [ "$rc" -eq "$want_rc" ] || problems="exit code $rc, expected $want_rc"
  grep -q -F -- "$want_text" <<< "$output" || problems="${problems:+$problems; }output lacks '$want_text'"
  report "$name" "$problems" "$output"
}
env_line="{ name: 'ASPNETCORE_ENVIRONMENT', value: 'Production' }"
printf '%s\n' "// never sets Auth__DevLogin__Enabled" "  // 'Auth__DevLogin__Enabled' and 'Development' in a comment are fine" "env: [" "  $env_line" "]" > "$tmp/good.bicep"
printf '%s\n' "env: [" "  $env_line" "  { name: 'Auth__DevLogin__Enabled', value: 'true' }" "]" > "$tmp/devlogin.bicep"
printf '%s\n' "env: [" "  $env_line" "  { name: 'AUTH__DEVLOGIN__ENABLED', value: 'false' }" "]" > "$tmp/devlogin-upper.bicep"
printf '%s\n' "env: [" "  { name: 'ASPNETCORE_ENVIRONMENT', value: 'Development' }" "]" > "$tmp/development.bicep"
printf '%s\n' "var e = googleOn ? 'Production' : 'Development'" "env: [" "  { name: 'ASPNETCORE_ENVIRONMENT', value: e }" "]" > "$tmp/branch.bicep"
printf '%s\n' "env: [" "  $env_line" "  $env_line" "]" > "$tmp/twice.bicep"
: > "$tmp/empty.bicep"
# GLS-01 (review F3): forwarded-header trust only in a container app whose ingress is literally internal, and nothing that may be public
# can be given a setting the guard cannot read. app <name> <ingress lines> <container lines> prints one container-app block.
app() {
  printf '%s\n' "resource $1 'Microsoft.App/containerApps@2025-01-01' = {" "  name: '$1'" "  properties: {" "    configuration: {" "$2" "    }" \
    "    template: {" "      containers: [" "        {" "$3" "        }" "      ]" "    }" "  }" "}"
}
ing() { local line; printf '      ingress: {\n'; for line in "$@"; do printf '        %s\n' "$line"; done; printf '      }'; }
trust_line="{ name: 'Security__TrustedProxyNetworks__0', value: '10.0.0.0/8' }"
envs() { local line; printf '          env: [\n'; for line in "$@"; do printf '            %s\n' "$line"; done; printf '          ]'; }
internal="$(ing 'external: false' 'targetPort: 8080')"
api_trusting="$(envs "$env_line" "$trust_line")"
web_plain="$(envs "{ name: 'PORT', value: '3000' }")"
public_web() { app web "$(ing 'external: true')" "${1:-$web_plain}"; }
app api "$(ing 'external: false // internal only' 'targetPort: 8080')" "$api_trusting" > "$tmp/trust-internal.bicep"
{ app api "$internal" "$api_trusting"; public_web; } > "$tmp/trust-web-public.bicep"
app api "$(ing 'external: true')" "$api_trusting" > "$tmp/trust-external.bicep"
app api "$(ing 'external: apiExternal')" "$api_trusting" > "$tmp/trust-ext-param.bicep"
app api "$(ing "transport: 'auto'")" "$api_trusting" > "$tmp/trust-no-ext.bicep"
app api "$(ing 'external: false' 'external: true')" "$api_trusting" > "$tmp/trust-two-ext.bicep"
app api "$(ing 'external: true')" "$(envs "$env_line" "{ name: 'SECURITY__TRUSTEDPROXIES__0', value: '10.0.0.5' }")" > "$tmp/trust-upper.bicep"
app api "$(ing 'external: true')" "$(envs "$env_line" "{ name: 'Security:TrustedProxyNetworks:0', value: '10.0.0.0/8' }")" > "$tmp/trust-colon.bicep"
{ printf '%s\n' "var trustEnv = [" "  $trust_line" "]"; app api "$internal" "$(envs "$env_line")"; } > "$tmp/trust-variable.bicep"
app api "$(ing 'external: true')" "$(envs "$env_line" "// $trust_line in a comment")" > "$tmp/trust-comment.bicep"
# The reviewer's bypasses (2026-11-28), each a template the earlier guard passed.
app api "      ingress: makePublic ? publicIngress : {
        external: false
      }" "$api_trusting" > "$tmp/f3-conditional.bicep"
app api "      ingress: union({
        external: false
      }, ingressOverride)" "$api_trusting" > "$tmp/f3-union.bicep"
app api "$(ing 'external: false' 'additionalPortMappings: [ { external: true, targetPort: 8080, exposedPort: 8080 } ]')" "$api_trusting" > "$tmp/f3-portmap.bicep"
app api "$(ing 'external: false' 'additionalPortMappings: []')" "$api_trusting" > "$tmp/f3-portmap-empty.bicep"
{ app api "$internal" "$api_trusting"; app web2 "$(ing 'external: true')" "          env: api.properties.template.containers[0].env"; } > "$tmp/f3-second-app.bicep"
app api "$(ing 'external: true')" "          env: concat(apiExtraEnv, [
            $env_line
          ])" > "$tmp/f3-param-env.bicep"
app api "$(ing 'external: true')" "$(envs "$env_line" "{ name: 'Security__\${'TrustedProxyNetworks'}__0', value: '10.0.0.0/8' }")" > "$tmp/f3-interpolated.bicep"
mkdir -p "$tmp/mod-missing" "$tmp/mod-app/modules" "$tmp/mod-ok/modules"
for d in mod-missing mod-app mod-ok; do
  { app api "$internal" "$api_trusting"; printf '%s\n' "module pub 'modules/extra.bicep' = {" "  name: 'pub'" "}"; } > "$tmp/$d/main.bicep"
done
printf '%s\n' "resource pub 'Microsoft.App/containerApps@2025-01-01' = {" "  name: 'pub'" "}" > "$tmp/mod-app/modules/extra.bicep"
printf '%s\n' "resource rule 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = {" "  name: 'r'" "}" > "$tmp/mod-ok/modules/extra.bicep"
{ app api "$internal" "$(envs "$env_line")"; printf '%s\n' "module reg 'br:example.azurecr.io/bicep/app:v1' = {" "  name: 'reg'" "}"; } > "$tmp/mod-registry.bicep"
app api "$(ing "'external': true")" "$api_trusting" > "$tmp/f3-quoted-key.bicep"
app api "      ingress: {
        /* was:
        external: false
        */
        targetPort: 8080, external: true
      }" "$api_trusting" > "$tmp/f3-block-comment.bicep"
app api "$(ing 'external: false ? false : true')" "$api_trusting" > "$tmp/f3-ternary.bicep"
app api "      ingress: apiIngress" "$api_trusting" > "$tmp/f3-ingress-var.bicep"
app api "$(ing 'external: true')" "$(envs "$env_line" "{ name: 'ASPNETCORE_FORWARDEDHEADERS_ENABLED', value: 'true' }")" > "$tmp/f3-forwarding-switch.bicep"
app api "$(ing 'external: false')" "$api_trusting" | sed 's/^        external: false$/\texternal:\tfalse/' > "$tmp/f3-tab.bicep"
# More shapes the rules close.
{ app api "$internal" "$api_trusting"; public_web "$(envs "{ name: webVarName, value: '1' }")"; } > "$tmp/f3-name-var.bicep"
{ app api "$internal" "$api_trusting"; public_web "$(envs "...extraEnv")"; } > "$tmp/f3-spread.bicep"
{ app api "$internal" "$api_trusting"; printf '%s\n' "resource nested 'Microsoft.Resources/deployments@2022-09-01' = {" "  name: 'n'" "  properties: { template: { resources: [ { type: 'Microsoft.App/containerApps' } ] } }" "}"; } > "$tmp/f3-nested.bicep"
{ app api "$internal" "$(envs "$env_line")"; printf '%s\n' "resource old 'Microsoft.App/containerApps@2025-01-01' existing = {" "  name: 'old'" "  // $trust_line" "  tags: { note: 'TrustedProxyNetworks' }" "}"; } > "$tmp/f3-existing.bicep"
stamp_def="var stampEnv = empty(deploymentStamp) ? [] : [{ name: 'TETHER_DEPLOY_STAMP', value: deploymentStamp }]"
{ printf '%s\n' "param deploymentStamp string = ''" "$stamp_def"; app api "$internal" "$api_trusting"; public_web "          env: stampEnv"; } > "$tmp/f3-stamp-ok.bicep"
{ printf '%s\n' "param deploymentStamp string = ''" "var stampEnv = concat(extraEnv, [])"; app api "$internal" "$api_trusting"; public_web "          env: stampEnv"; } > "$tmp/f3-stamp-changed.bicep"
{ app api "$internal" "$api_trusting"; public_web "          env: []"; } > "$tmp/f3-empty-env.bicep"
app api "$internal" "$api_trusting" | sed 's/^  properties: {$/  properties: union({/' > "$tmp/f3-properties-union.bicep"
# Second pass (review R3) and QA D1: shapes the line reader cannot follow.
app api "$(ing 'external: true')" "$(envs "$env_line" "{ name: 'Security__\\u{54}rustedProxyNetworks__0', value: '10.0.0.0/8' }")" > "$tmp/d1-unicode-escape.bicep"
app api "$(ing 'external: true')" "$(envs "$env_line" "{ name: 'ASPNETCORE_\\u{46}ORWARDEDHEADERS_ENABLED', value: 'true' }")" > "$tmp/d1-unicode-switch.bicep"
{ printf '%s\n' "@description('the Lead\\'s note')" "param note string = ''"; app api "$internal" "$api_trusting"; } > "$tmp/d1-escaped-quote.bicep"
app api "$internal" "$(envs "$env_line" "$trust_line" "{ name: 'X', value: 'a\\nb' }")" > "$tmp/d1-newline-escape.bicep"
mkdir -p "$tmp/mod-indented/modules" "$tmp/mod-backslash/modules"
{ app api "$internal" "$api_trusting"; printf '%s\n' "  module pub 'modules/extra.bicep' = {" "    name: 'pub'" "  }"; } > "$tmp/mod-indented/main.bicep"
printf '%s\n' "resource pub 'Microsoft.App/containerApps@2025-01-01' = {" "  name: 'pub'" "}" > "$tmp/mod-indented/modules/extra.bicep"
{ app api "$internal" "$api_trusting"; printf '%s\n' "$(printf '\t')module pub 'modules/extra.bicep' = {" "  name: 'pub'" "}"; } > "$tmp/r3-tab-module.bicep"
{ app api "$internal" "$api_trusting"; printf '%s\n' "module pub 'modules/extra.bicep' = {" "  name: 'pub'" "}"; } > "$tmp/mod-backslash/main.bicep"
printf '%s\n' "var n = 'a\\u{41}'" > "$tmp/mod-backslash/modules/extra.bicep"
{ printf '%s\n' "param extraSetting object"; app api "$internal" "$api_trusting"; public_web "$(envs "{ name: 'A', value: 'b' }" "extraSetting")"; } > "$tmp/r3-element-param.bicep"
{ app api "$internal" "$api_trusting"; printf '%s\n' "resource nested 'Microsoft.Resources/deployments@2022-09-01' = {" "  name: 'nested'" "  properties: {" "    templateLink: { uri: 'https://example.invalid/x.json' }" "  }" "}"; } > "$tmp/r3-templatelink.bicep"
{ printf '%s\n' "import { trustItem } from 'shared.bicep'"; app api "$internal" "$api_trusting"; } > "$tmp/r3-import.bicep"
{ printf '%s\n' "  import { trustItem } from 'shared.bicep'"; app api "$internal" "$api_trusting"; } > "$tmp/r3-import-indented.bicep"
{ printf '%s\n' "var webContainer = { name: 'c', env: [] }"; app api "$internal" "$api_trusting"; printf '%s\n' "resource web 'Microsoft.App/containerApps@2025-01-01' = {" "  name: 'web'" "  properties: {" "    configuration: {" "$(ing 'external: true')" "    }" "    template: {" "      containers: [" "        webContainer" "      ]" "    }" "  }" "}"; } > "$tmp/r3-container-var.bicep"
{ printf '%s\n' "param extraEnv array = []"; app api "$internal" "$api_trusting"; public_web "          'env': extraEnv"; } > "$tmp/r3-quoted-env-key.bicep"
{ app api "$internal" "$api_trusting"; public_web "$(envs "loadJsonContent('trust.json')")"; } > "$tmp/r3-loadjson.bicep"
{ printf '%s\n' "var t = loadTextContent('trust.txt')"; app api "$internal" "$(envs "$env_line")"; } > "$tmp/r3-loadtext.bicep"
{ app api "$internal" "$api_trusting"; printf '%s\n' "resource flip 'Microsoft.Resources/deploymentScripts@2023-08-01' = {" "  name: 'flip'" "}"; } > "$tmp/r3-deployscript.bicep"
{ app api "$internal" "$api_trusting"; public_web "$(envs "{ name: 'NOTE', value: '''" "external: false" "''' }")"; } > "$tmp/r3-multiline.bicep"

echo "== release-guard.sh (the template itself must be free of dev login) =="
guard_case "this repository's infra/main.bicep passes"                   0 "runs the API as Production" "$scripts/../main.bicep"
guard_case "a minimal Production template passes; comments do not count" 0 "runs the API as Production" "$tmp/good.bicep"
guard_case "a dev-login variable fails"                                  1 "declares a dev-login variable" "$tmp/devlogin.bicep"
guard_case "a dev-login variable in another letter case fails"           1 "declares a dev-login variable" "$tmp/devlogin-upper.bicep"
guard_case "Development as the environment fails"                        1 "does not set ASPNETCORE_ENVIRONMENT to the literal 'Production'" "$tmp/development.bicep"
guard_case "an environment chosen by a condition fails"                  1 "does not set ASPNETCORE_ENVIRONMENT to the literal 'Production'" "$tmp/branch.bicep"
guard_case "the environment set twice fails"                             1 "does not set ASPNETCORE_ENVIRONMENT to the literal 'Production'" "$tmp/twice.bicep"
guard_case "an empty or unreadable template fails"                       1 "could not be read" "$tmp/empty.bicep"
guard_case "a missing file fails"                                        1 "could not be read" "$tmp/no-such-file.bicep"
echo "== release-guard.sh (GLS-01: forwarded headers are trusted only behind a literally internal ingress) =="
not_internal="whose ingress is not literally internal"
public_open="that is not literally internal takes its properties"
guard_case "this repository's infra/main.bicep trusts the hop only for an internal app" 0 "literally internal ingress (1 of 2 container apps; 1 modules checked)" "$scripts/../main.bicep"
guard_case "a template that trusts no proxy passes"                      0 "no container app trusts forwarded headers" "$tmp/good.bicep"
guard_case "trust in an app with external: false and a trailing comment passes" 0 "literally internal ingress (1 of 1" "$tmp/trust-internal.bicep"
guard_case "a public web app with a literal env that trusts nothing passes" 0 "literally internal ingress (1 of 2" "$tmp/trust-web-public.bicep"
guard_case "trust in an app with external: true fails"                   1 "$not_internal" "$tmp/trust-external.bicep"
guard_case "trust in an app whose ingress comes from a parameter fails"  1 "$not_internal" "$tmp/trust-ext-param.bicep"
guard_case "trust in an app with no external line fails"                 1 "$not_internal" "$tmp/trust-no-ext.bicep"
guard_case "trust in an app with two external lines fails"               1 "$not_internal" "$tmp/trust-two-ext.bicep"
guard_case "trusted proxies in another letter case are seen"             1 "$not_internal" "$tmp/trust-upper.bicep"
guard_case "trusted networks spelled with colons are seen"               1 "$not_internal" "$tmp/trust-colon.bicep"
guard_case "trust set in a variable outside the app fails"               1 "outside a container app's own block" "$tmp/trust-variable.bicep"
guard_case "a trust setting in a whole-line comment does not count"      0 "no container app trusts forwarded headers" "$tmp/trust-comment.bicep"
guard_case "F3: a conditional ingress with a literal external: false below fails" 1 "$not_internal" "$tmp/f3-conditional.bicep"
guard_case "F3: ingress: union({ external: false }, override) fails"     1 "$not_internal" "$tmp/f3-union.bicep"
guard_case "F3: external: false plus a public additionalPortMappings entry on one line fails" 1 "$not_internal" "$tmp/f3-portmap.bicep"
guard_case "F3: any additionalPortMappings in a trusting app fails"      1 "$not_internal" "$tmp/f3-portmap-empty.bicep"
guard_case "F3: a second public app copying the API's env fails"         1 "$public_open" "$tmp/f3-second-app.bicep"
guard_case "F3: env merged in from a parameter array fails"              1 "$public_open" "$tmp/f3-param-env.bicep"
guard_case "F3: an interpolated trust setting name fails"                1 "builds a trusted-proxy setting name" "$tmp/f3-interpolated.bicep"
guard_case "F3: a module file that is not there fails"                   1 "could not be read next to the template" "$tmp/mod-missing/main.bicep"
guard_case "F3: a module that declares a container app fails"            1 "the module modules/extra.bicep names a container app" "$tmp/mod-app/main.bicep"
guard_case "F3: a module from a registry fails"                          1 "not a plain relative file path" "$tmp/mod-registry.bicep"
guard_case "a module with no container app passes"                       0 "1 modules checked" "$tmp/mod-ok/main.bicep"
guard_case "F3: a quoted 'external': true fails"                         1 "$not_internal" "$tmp/f3-quoted-key.bicep"
guard_case "F3: a block comment fails"                                   1 "has a block comment" "$tmp/f3-block-comment.bicep"
guard_case "F3: external: false ? false : true fails"                    1 "$not_internal" "$tmp/f3-ternary.bicep"
guard_case "F3: ingress from a variable fails"                           1 "$not_internal" "$tmp/f3-ingress-var.bicep"
guard_case "F3: ASPNETCORE_FORWARDEDHEADERS_ENABLED fails"               1 "names ASPNETCORE_FORWARDEDHEADERS_ENABLED" "$tmp/f3-forwarding-switch.bicep"
guard_case "F3: tabs around external: false do not count as the literal"  1 "$not_internal" "$tmp/f3-tab.bicep"
guard_case "an env name from a variable fails"                           1 "name: that is not a plain quoted literal" "$tmp/f3-name-var.bicep"
guard_case "a spread into a public app's env fails"                      1 "$public_open" "$tmp/f3-spread.bicep"
guard_case "a container app inside a nested deployment fails"            1 "nested deployment or a deployment script" "$tmp/f3-nested.bicep"
guard_case "a trust mention in an existing app's block fails"            1 "outside a container app's own block" "$tmp/f3-existing.bicep"
guard_case "env: stampEnv with today's definition passes"               0 "literally internal ingress (1 of 2" "$tmp/f3-stamp-ok.bicep"
guard_case "env: stampEnv with another definition fails"                 1 "stampEnv or deploymentStamp is not defined exactly" "$tmp/f3-stamp-changed.bicep"
guard_case "an empty literal env on a public app passes"                 0 "literally internal ingress (1 of 2" "$tmp/f3-empty-env.bicep"
guard_case "properties: union(...) in a trusting app fails"              1 "$not_internal" "$tmp/f3-properties-union.bicep"
backslash="has a backslash other than the escaped quote"
guard_case "D1: a \\u{} escape spelling a trusted-proxy name fails"      1 "$backslash" "$tmp/d1-unicode-escape.bicep"
guard_case "D1: a \\u{} escape spelling the forwarding switch fails"     1 "$backslash" "$tmp/d1-unicode-switch.bicep"
guard_case "D1: another escape (\\n) fails"                              1 "$backslash" "$tmp/d1-newline-escape.bicep"
guard_case "D1: the escaped quote \\' in a description passes"           0 "literally internal ingress (1 of 1" "$tmp/d1-escaped-quote.bicep"
guard_case "D1: a backslash in a module fails"                           1 "the module modules/extra.bicep has a backslash" "$tmp/mod-backslash/main.bicep"
guard_case "R3: an indented module fails"                                1 "indented module declaration" "$tmp/mod-indented/main.bicep"
guard_case "R3: a module after a tab fails"                              1 "indented module declaration" "$tmp/r3-tab-module.bicep"
guard_case "R3: a parameter used as an env element in a public app fails" 1 "$public_open" "$tmp/r3-element-param.bicep"
guard_case "R3: a nested deployment with a templateLink fails"           1 "nested deployment or a deployment script" "$tmp/r3-templatelink.bicep"
guard_case "R3: import fails"                                            1 "imports from another file" "$tmp/r3-import.bicep"
guard_case "R3: an indented import fails"                                1 "imports from another file" "$tmp/r3-import-indented.bicep"
guard_case "R3: a container from a variable in a public app fails"       1 "$public_open" "$tmp/r3-container-var.bicep"
guard_case "R3: a quoted 'env': key in a public app fails"               1 "$public_open" "$tmp/r3-quoted-env-key.bicep"
guard_case "R3: loadJsonContent fails"                                   1 "loads content from a file" "$tmp/r3-loadjson.bicep"
guard_case "R3: loadTextContent fails"                                   1 "loads content from a file" "$tmp/r3-loadtext.bicep"
guard_case "R3: a deployment script fails"                               1 "nested deployment or a deployment script" "$tmp/r3-deployscript.bicep"
guard_case "R3: a multi-line string inside an app fails"                 1 "multi-line string" "$tmp/r3-multiline.bicep"

echo "== api-signin-mode.sh =="
mode_case "Production, no dev-login variable, one ready revision -> google"   google mode tether-api
mode_case "Development -> other"                                              other  mode tether-api env=Development
mode_case "lower-case production -> other"                                    other  mode tether-api env=production
mode_case "a dev-login variable, even set to false -> other"                  other  mode tether-api devlogin=yes
mode_case "a dev-login variable in another letter case -> other"              other  mode tether-api devlogin=lower
mode_case "two active revisions -> other"                                     other  mode tether-api active=2
mode_case "newest revision not ready yet -> other"                            other  mode tether-api ready=no
mode_case "the app does not exist -> none"                                    none   mode tether-api api=no
mode_case "Azure cannot be read -> other"                                     other  mode tether-api -- down
mode_case "image of the live revision"                                        "$API_IMAGE" image tether-api
mode_case "image is empty while two revisions are active"                     ""     image tether-api active=2
mode_case "image is empty when the app does not exist"                        ""     image tether-api api=no
mode_case "GLS-01 ingress: external is false -> internal"                     internal ingress tether-api
mode_case "GLS-01 ingress: external is true -> external"                      external ingress tether-api apiingress=external
mode_case "GLS-01 ingress: no ingress at all -> none"                         none     ingress tether-api apiingress=none
mode_case "GLS-01 ingress: an external additional port mapping -> external" external ingress tether-api apiingress=portmap
mode_case "GLS-01 ingress: internal additional port mappings only -> internal" internal ingress tether-api apiingress=portmap-internal
mode_case "GLS-01 ingress: external as the string \"false\" -> unknown"       unknown  ingress tether-api apiingress=text
mode_case "GLS-01 ingress: the app does not exist -> unknown"                 unknown  ingress tether-api api=no
mode_case "GLS-01 ingress: Azure cannot be read -> unknown"                   unknown  ingress tether-api -- down
mode_case "GLS-01 trust: the API's own trusted networks -> yes"               yes      trust tether-api
mode_case "GLS-01 trust: the web app has none -> no"                          no       trust tether-web
mode_case "GLS-01 trust: trusted proxies in lower case on the web app -> yes" yes      trust tether-web webtrust=yes
mode_case "GLS-01 trust: the ASP.NET forwarding switch -> yes"                yes      trust tether-web webtrust=switch
mode_case "GLS-01 trust: no readable container list -> unknown"               unknown  trust tether-web webtrust=unreadable
mode_case "GLS-01 trust: Azure cannot be read -> unknown"                     unknown  trust tether-web -- down

echo "== smoke.sh: invited (google), the six outside probes =="
smoke_case "all six probes pass"                                 ok                     google true 0 yes no
smoke_case "scope encoded with plus signs passes"                ok-plus-encoding       google true 0 yes no
smoke_case "probe 1: dev login answers 204 -> breach"            devlogin-204           google true 2 no yes
smoke_case "probe 1: 401 unauthenticated, no cookie -> pass"     devlogin-401           google true 0 yes no
smoke_case "probe 1: 401 with another problem code -> breach"    devlogin-401-other-code google true 2 no yes
smoke_case "probe 1: 401 with no problem code -> tried again, then fails closed (not a breach)" devlogin-401-not-json google true 1 no no
smoke_case "probe 1: 401 with no problem code twice, then the API's 401 -> pass" devlogin-401-nobody-then-ok google true 0 yes no
smoke_case "probe 1: 401 that sets a cookie -> breach"           devlogin-401-set-cookie google true 2 no yes
smoke_case "probe 1: dev login answers 400 -> breach"            devlogin-400           google true 2 no yes
smoke_case "probe 1: 429 twice, then 404 -> pass after retry"    devlogin-429-then-404  google true 0 yes no
smoke_case "probe 1: 503 once, then 404 -> pass after retry"     devlogin-503-then-404  google true 0 yes no
smoke_case "probe 1: 429 until the deadline -> fails closed"     devlogin-429-forever   google true 1 no no
smoke_case "probe 1: 403 (proves nothing) -> fails closed"       devlogin-403           google true 1 no no
smoke_case "probe 2: devLogin true -> breach"                    methods-devlogin-true  google true 2 no yes
smoke_case "probe 2: google false -> fails"                      methods-google-false   google true 1 no no
smoke_case "probe 2: not JSON -> fails"                          methods-not-json       google true 1 no no
smoke_case "probe 2: route missing -> fails closed"              methods-404            google true 1 no no
smoke_case "probe 3: /me answers 200 -> breach"                  me-200                 google true 2 no yes
smoke_case "probe 3: hub negotiate answers 200 -> breach"        negotiate-200          google true 2 no yes
smoke_case "probe 4: URL on another host -> breach"              start-other-host       google true 2 no yes
smoke_case "probe 4: redirect_uri of another site -> fails"      start-wrong-redirect   google true 1 no no
smoke_case "probe 4: response_type not code -> fails"            start-token-response   google true 1 no no
smoke_case "probe 4: challenge method plain -> fails"            start-plain-challenge  google true 1 no no
smoke_case "probe 4: an extra scope -> fails"                    start-extra-scope      google true 1 no no
smoke_case "probe 4: no authorizationUrl -> fails"               start-no-url           google true 1 no no
smoke_case "probe 4: no binder cookie -> fails"                  start-no-cookie        google true 1 no no
smoke_case "probe 4: binder without the __Host- name -> fails"   start-cookie-wrong-name google true 1 no no
smoke_case "probe 4: binder without Secure -> fails"             start-cookie-no-secure google true 1 no no
smoke_case "probe 4: binder without HttpOnly -> fails"           start-cookie-no-httponly google true 1 no no
smoke_case "probe 4: binder SameSite=None -> fails"              start-cookie-samesite-none google true 1 no no
smoke_case "probe 4: binder with a Domain -> fails"              start-cookie-domain    google true 1 no no
smoke_case "probe 4: 429 once, then ok -> pass after retry"      start-429-then-ok      google true 0 yes no
smoke_case "probe 5: callback answers 200 -> breach"             callback-200           google true 2 no yes
smoke_case "probe 5: absolute Location -> fails"                 callback-absolute-location google true 1 no no
smoke_case "probe 5: another outcome -> fails"                   callback-other-outcome google true 1 no no
smoke_case "probe 5: binder not expired -> fails"                callback-binder-kept   google true 1 no no
smoke_case "probe 5: rate_limited once, then ok -> pass"         callback-rate-limited-then-ok google true 0 yes no
smoke_case "probe 6: page without HSTS -> fails"                 signin-no-hsts         google true 1 no no
smoke_case "probe 6: page still redirects -> fails closed"       signin-302             google true 1 no no
smoke_case "Microsoft sign-in still answering -> fails closed"   gate-entra-302         google true 1 no no
smoke_case "Microsoft sign-in layer answers 401 -> waits, then fails closed (not a breach)" gate-entra-401 google true 1 no no

echo "== smoke.sh: invited, the wait for the Microsoft layer to go (three clear answers in a row) =="
smoke_case "three clear answers in a row -> the probes run and pass"            ok                    google true 0 yes no -- SMOKE_ENTRA_CLEAR_ANSWERS=3 SMOKE_GATE_WAIT_SECONDS=8
smoke_case "one answer from the layer in between -> the count starts again, then passes" entra-flap-then-clear google true 0 yes no -- SMOKE_ENTRA_CLEAR_ANSWERS=3 SMOKE_GATE_WAIT_SECONDS=10
smoke_case "the layer keeps answering every other time -> never three in a row, fails closed" entra-flap-forever google true 1 no no -- SMOKE_ENTRA_CLEAR_ANSWERS=3 SMOKE_GATE_WAIT_SECONDS=6

echo "== smoke.sh: invited, the reads from Azure =="
smoke_case "probes pass but the live API is Development -> not verified"   ok google true 1 no no env=Development
smoke_case "probes pass but a dev-login variable exists -> not verified"   ok google true 1 no no devlogin=yes
smoke_case "probes pass but the live image is another one -> not verified" ok google true 1 no no image=ghcr.io/example/tether-api:2222222222222222222222222222222222222222
smoke_case "probes pass but Entra is still reported ON -> not verified"    ok google true 1 no no auth=on
smoke_case "no built-in authentication settings at all (404) counts as off" ok google true 0 yes no auth=missing
smoke_case "the settings cannot be read (not a 404) -> unknown, not verified" ok google true 1 no no auth=off mark=auth-unreadable
smoke_case "GLS-01: probes pass but the live API ingress is external -> not verified" ok google true 1 no no apiingress=external
smoke_case "GLS-01: probes pass but an API additional port is external -> not verified" ok google true 1 no no apiingress=portmap
smoke_case "GLS-01: probes pass but the API ingress cannot be read as a boolean -> not verified" ok google true 1 no no apiingress=text
smoke_case "GLS-01: probes pass but the web app has a trusted-proxy setting -> not verified" ok google true 1 no no webtrust=yes
smoke_case "GLS-01: probes pass but the web app's settings cannot be read -> not verified" ok google true 1 no no webtrust=unreadable
smoke_case "GLS-01: team, API ingress external -> not verified"     gate-entra-302 entra true 1 no no auth=on apiingress=external
smoke_case "GLS-01 F4 probe 3: the API's health reached through the web proxy -> fails" health-reachable google true 1 no no
smoke_case "invited asked for but the web app is not public -> not verified" gate-404 google false 1 no no
smoke_case "team asked for but the web app is not public -> not verified"    gate-404 entra false 1 no no auth=on

echo "== smoke.sh: team (entra), closed and the IP layer =="
smoke_case "team: 302 to the Microsoft sign-in passes"           gate-entra-302  entra true 0 yes no auth=on
smoke_case "team: 401 passes"                                    gate-entra-401  entra true 0 yes no auth=on
smoke_case "team: page still public at the deadline -> breach"   ok              entra true 2 no yes auth=on
smoke_case "team: public page and API not Production -> breach"  ok              entra true 2 no yes auth=on env=Development
smoke_case "team: Azure reports Entra off -> not verified"       gate-entra-302  entra true 1 no no auth=off
smoke_case "team: Entra on with another app registration -> not verified" gate-entra-302 entra true 1 no no auth=other-client
smoke_case "team + IP layer: 403 passes"                         gate-403        entra+ip true 0 yes no auth=on
smoke_case "team + IP layer: page reachable -> breach"           gate-open-200   entra+ip true 2 no yes auth=on
smoke_case "invited + IP layer: 403 passes"                      gate-403        google+ip true 0 yes no
smoke_case "closed: 404 passes (closed_verified, never gate_verified)" gate-404  closed false 0 closed no
smoke_case "closed: page still reachable -> breach"              gate-open-200   closed false 2 no yes
smoke_case "closed: passes with no API app at all (health is not looked at)" gate-404 closed false 0 closed no api=no
smoke_case "closed: passes when Azure cannot be read (only the outside check counts)" gate-404 closed false 0 closed no mark=az-down
smoke_case "closed: page reachable and Azure unreadable -> still a breach" gate-open-200 closed false 2 no yes mark=az-down
smoke_case "an unknown gate verifies nothing"                    ok              public true 1 no no

echo "== smoke.sh: local rehearsal mode =="
smoke_case "rehearsal passes the six probes and writes NO output"   ok           google true 0 no no -- SMOKE_LOCAL_REHEARSAL=1
smoke_case "rehearsal reports a breach but writes NO output"        devlogin-204 google true 2 no no -- SMOKE_LOCAL_REHEARSAL=1
smoke_case "rehearsal refuses any gate but google"                  gate-404     closed false 1 no no -- SMOKE_LOCAL_REHEARSAL=1
smoke_case "rehearsal: the API's health reached through the proxy -> fails" health-reachable google true 1 no no -- SMOKE_LOCAL_REHEARSAL=1

echo ""
echo "smoke cases: $pass passed, $fail failed"
[ "$fail" -eq 0 ]
