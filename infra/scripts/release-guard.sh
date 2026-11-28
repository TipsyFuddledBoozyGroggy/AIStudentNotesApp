#!/usr/bin/env bash
# A TEXT TRIPWIRE for infra/main.bicep, run before a deploy and in CI. It reads lines of text; it does not compile Bicep, evaluate
# expressions or know what Azure will run. It catches the mistakes we can foresee in our own template, and refuses outright the shapes
# it cannot read. The BACKSTOP is infra/scripts/smoke.sh: after every deploy it reads the LIVE apps from Azure and fails the run unless
# the API's ingress is internal (external false, no external additional port) and the web app has no trusted-proxy or forwarding setting.
# Used by the plan job of .github/workflows/deploy-azure-dev.yml on the template of the commit being deployed and on the template at
# the go-live tag; the plan job unpacks that commit's whole infra/ folder so modules can be read. Case tests: tests/smoke-cases.sh.
#
# A. No dev login (ADR-022 R1/R2). Passes only when, outside whole-line comments:
#   - the template sets the environment variable ASPNETCORE_ENVIRONMENT to the literal 'Production', exactly once;
#   - it nowhere names a variable 'Auth__DevLogin__Enabled' (any letter case);
#   - it nowhere holds the literal 'Development'.
#
# B. Forwarded-header trust only behind a literally internal ingress (GLS-01, LD-2026-11-28, review findings F3, R3, D1). Lower-cased,
#    outside whole-line comments. A container-app block is a top-level `resource <name> 'Microsoft.App/containerApps@...'` line up to the
#    next line that is a `}` in column 1; a "trust mention" is any text containing `trustedprox`.
#   Refused outright, in the template and in every module (shapes this check cannot read):
#     a block comment; any backslash except the escaped quote \' (that one only ever makes a quote character, and the template's
#     descriptions use it; any other escape, such as \u{54}, can spell a name this check cannot see); ASPNETCORE_FORWARDEDHEADERS_ENABLED;
#     `import`; any load*() function (loadJsonContent, loadYamlContent, loadTextContent, loadFileAsBase64, ...); Microsoft.Resources/
#     deployments and deploymentScripts; an indented `module` or `import`.
#   Modules: each `module` is a plain relative path to a readable file next to the template, and that file names no
#     Microsoft.App/containerApps, no trust mention and no further module.
#   Container apps:
#   - Microsoft.App/containerApps appears only on `resource` lines; a trust mention only inside a (non-existing) container-app block, never
#     on a line with ${...}; no multi-line string (''') inside a block.
#   - In every block, every `name:` after the block's first one (the resource's own name) is a plain quoted literal.
#   - A block with a trust mention must be LITERALLY INTERNAL: exactly one `properties: {` and one `configuration: {` line, exactly one
#     `ingress` token on a line that is `ingress: {`, exactly one `external` token on a line that is `external: false` (a trailing //
#     comment is allowed on those two lines; its words count), and no additionalPortMappings.
#   - A block that is not literally internal (it may be public): properties, template, containers, initContainers, env, args and command
#     (counted as tokens, quoted or not) must each be alone on their line as `key: {` or `key: [`; no `...` spread; no line that is a bare
#     value (an identifier or expression without a key, such as a variable used as an array element). The one exception is
#     `env: stampEnv`, accepted only while `var stampEnv` and `param deploymentStamp` read exactly as they do today.
#   NOT covered (the live smoke check is what catches these): values chosen at deploy time (parameter files, the workflow's inputs); a
#   portal or CLI edit; Bicep constructs not listed above that compute settings in ways a line reader cannot follow; the image's own
#   configuration files; anything between deploys.
#
# Anything else, including a file that cannot be read, fails (exit 1) with one line saying which rule.
#
# Usage: release-guard.sh <path to main.bicep, inside its infra/ folder> [label for messages]
set -uo pipefail

file="${1:?path to a main.bicep}"
label="${2:-the template}"
if [ ! -r "$file" ] || [ ! -s "$file" ]; then
  echo "::error::$label: infra/main.bicep could not be read, so it cannot be shown to be free of dev login."
  exit 1
fi

# Whole-line comments are dropped (they explain the rule and name the variable). Nothing else is removed: text after a
# `//` inside a line is kept, so a setting can never hide behind one.
body="$(grep -v -E '^[[:space:]]*//' "$file" | tr -d '\r')"
lower="$(printf '%s' "$body" | tr '[:upper:]' '[:lower:]')"

production="$(grep -c -E "name:[[:space:]]*'ASPNETCORE_ENVIRONMENT'[[:space:]]*,?[[:space:]]*value:[[:space:]]*'Production'" <<< "$body" || true)"
any_environment="$(grep -c -E "'ASPNETCORE_ENVIRONMENT'" <<< "$body" || true)"
if [ "$production" != "1" ] || [ "$any_environment" != "1" ]; then
  echo "::error::$label: infra/main.bicep does not set ASPNETCORE_ENVIRONMENT to the literal 'Production' exactly once. It may be a release from before go-live."
  exit 1
fi
if [[ "$lower" == *"'auth__devlogin__enabled'"* ]]; then
  echo "::error::$label: infra/main.bicep declares a dev-login variable. Releases with dev login are never deployed again (ADR-022)."
  exit 1
fi
if [[ "$lower" == *"'development'"* ]]; then
  echo "::error::$label: infra/main.bicep can run the API as Development. Releases like that are never deployed again (ADR-022)."
  exit 1
fi

# ---------------------------------------------------------------------------------------------------------------------
# B. Forwarded-header trust (see the header for the rules).
# ---------------------------------------------------------------------------------------------------------------------
fail_gls() { echo "::error::$label: $1 (GLS-01)."; exit 1; }

# Shapes a line reader cannot follow, refused outright. $1 = lower-cased text without whole-line comments, $2 = what it is.
refuse_unreadable() {
  local t="$1" what="$2" quote_escape="\\'"
  if [[ "$t" == *"/*"* ]]; then fail_gls "$what has a block comment. These checks read lines, and a block comment can hide one, so none is allowed"; fi
  # The one escape allowed is \' (it can only make a quote character, never a letter; the template's descriptions use it).
  if [[ "${t//"$quote_escape"/}" == *\\* ]]; then fail_gls "$what has a backslash other than the escaped quote \\'. An escape (such as \\u{54}) can spell a setting name these checks cannot see"; fi
  if [[ "$t" == *"forwardedheaders_enabled"* ]]; then fail_gls "$what names ASPNETCORE_FORWARDEDHEADERS_ENABLED. That switch makes ASP.NET Core trust forwarded headers from every peer"; fi
  if grep -q -E '(^|[^a-z0-9_])load[a-z0-9]*\(' <<< "$t"; then fail_gls "$what loads content from a file (loadJsonContent, loadYamlContent, loadTextContent and the like), which these checks cannot read"; fi
  if grep -q -E '^[[:space:]]*import[[:space:]]' <<< "$t"; then fail_gls "$what imports from another file, which these checks cannot read"; fi
  if [[ "$t" == *"microsoft.resources/deployments"* ]] || [[ "$t" == *"deploymentscripts"* ]]; then
    fail_gls "$what declares a nested deployment or a deployment script, which can create or change apps these checks cannot see"
  fi
  if grep -q -E '^[[:space:]]+module[[:space:]]' <<< "$t"; then fail_gls "$what has an indented module declaration; modules must start in column 1 so they can be read"; fi
}
refuse_unreadable "$lower" "infra/main.bicep"

dir="$(cd "$(dirname "$file")" && pwd)"
modules=0
while IFS= read -r line; do
  [ -n "$line" ] || continue
  modules=$((modules + 1))
  path="$(sed -n -E "s/^module[[:space:]]+[A-Za-z_][A-Za-z0-9_]*[[:space:]]+'([^']*)'.*/\1/p" <<< "$line")"
  if [ -z "$path" ] || [[ "$path" == *:* ]] || [[ "$path" == *..* ]] || [[ "$path" == /* ]]; then
    fail_gls "infra/main.bicep declares a module that is not a plain relative file path, so the module cannot be read and checked"
  fi
  if [ ! -r "$dir/$path" ] || [ ! -s "$dir/$path" ]; then
    fail_gls "a module of infra/main.bicep ($path) could not be read next to the template, so it cannot be shown to declare no container app"
  fi
  module_lower="$(grep -v -E '^[[:space:]]*//' "$dir/$path" | tr -d '\r' | tr '[:upper:]' '[:lower:]')"
  refuse_unreadable "$module_lower" "the module $path"
  if [[ "$module_lower" == *"microsoft.app/containerapps"* ]] || [[ "$module_lower" == *"trustedprox"* ]] || grep -q -E '^[[:space:]]*module[[:space:]]' <<< "$module_lower"; then
    fail_gls "the module $path names a container app or a trusted-proxy setting, or nests a module; only infra/main.bicep's own container apps can be checked"
  fi
done <<< "$(grep -E '^[[:space:]]*module[[:space:]]' <<< "$body" || true)"

# The container apps of infra/main.bicep itself. One line of output: "ok <trusting apps> <apps>" or "fail <rule>".
# shellcheck disable=SC2016 # the awk program is single-quoted on purpose
verdict="$(awk -v q="'" '
  function count(s, re,   n) { n = 0; while (match(s, re)) { n++; s = substr(s, RSTART + RLENGTH) } return n }
  # A key `k:` on this line is accepted only as the one key on it, written exactly `k: [` or `k: {` (or the empty `k: []`, `k: {}`).
  function literal_key(s, k, open,   n, shut) {
    shut = (open == "[") ? "]" : "}"
    n = count(s, "(^|[^a-z0-9_])" q "?" k q "?[ \t]*:") # quoted or not: a quoted env key counts too
    return n == 0 || (n == 1 && s ~ ("^[ \t]*" k ": \\" open "(\\" shut ")?$"))
  }
  function finish() {
    if (inapp && !existing) {
      internal = (props == 1 && conf == 1 && ingress == 1 && ingress_lit == 1 && external == 1 && external_lit == 1 && portmap == 0)
      if (trust > 0) { trusting++; if (!internal) bad_trust++ }
      if (!internal && (open_value > 0 || spread > 0)) bad_public++
      if (badname > 0) bad_name++
      apps++
    } else if (inapp && existing && trust > 0) stray++
    inapp = 0
  }
  {
    low = tolower($0)
    has_trust = index(low, "trustedprox") > 0
    if (has_trust && index(low, "${") > 0) interp++
    if (index(low, "microsoft.app/containerapps") > 0 && low !~ /^resource[ \t]/) hidden++
    if (low == "var stampenv = empty(deploymentstamp) ? [] : [{ name: " q "tether_deploy_stamp" q ", value: deploymentstamp }]") stamp_def++
    else if (low ~ /^var[ \t]+stampenv([^a-z0-9_]|$)/) stamp_other++
    if (low ~ /^param[ \t]+deploymentstamp([^a-z0-9_]|$)/) { if (low ~ ("^param deploymentstamp string( = " q "[^" q "]*" q ")?$")) stamp_param++; else stamp_other++ }
    if (low ~ /^resource[ \t]+[a-z_][a-z0-9_]*[ \t]+.microsoft\.app\/containerapps@/) {
      finish(); inapp = 1; existing = (low ~ /[ \t]existing[ \t]*=/)
      trust = 0; props = 0; conf = 0; ingress = 0; ingress_lit = 0; external = 0; external_lit = 0; portmap = 0
      open_value = 0; spread = 0; badname = 0; seen_name = 0
      next
    }
    if (!inapp) { if (has_trust) stray++; next }
    if ($0 ~ /^}/) { finish(); next }
    if (has_trust) trust++
    if (index(low, q q q) > 0) multiline++
    # A line that is only a value (no key), such as a variable used as an array element, cannot be read: counted against an app that
    # may be public. Punctuation alone and a plain quoted literal are fine.
    if (low !~ /:/ && low !~ /^[ \t]*[][{}(),]*[ \t]*$/ && low !~ ("^[ \t]*" q "[^" q "$]*" q "[ \t]*,?$")) open_value++
    n = count(low, "(^|[^a-z0-9_])" q "?properties" q "?[ \t]*:"); if (n > 0) { props += n; if (!(n == 1 && low ~ /^[ \t]*properties: \{$/)) props += 10 }
    n = count(low, "(^|[^a-z0-9_])" q "?configuration" q "?[ \t]*:"); if (n > 0) { conf += n; if (!(n == 1 && low ~ /^[ \t]*configuration: \{$/)) conf += 10 }
    # A trailing // comment is accepted on these two lines (it cannot change a literal); its words still count as tokens.
    n = count(low, "ingress"); ingress += n; if (n == 1 && low ~ /^[ \t]*ingress: \{([ \t]*\/\/.*)?$/) ingress_lit++
    n = count(low, "external"); external += n; if (n == 1 && low ~ /^[ \t]*external: false([ \t]*\/\/.*)?$/) external_lit++
    portmap += count(low, "additionalportmappings")
    spread += count(low, "\\.\\.\\.")
    if (!literal_key(low, "properties", "{") || !literal_key(low, "template", "{") || !literal_key(low, "containers", "[") \
      || !literal_key(low, "initcontainers", "[") || !literal_key(low, "args", "[") || !literal_key(low, "command", "[")) open_value++
    if (low ~ /^[ \t]*env: stampenv$/) uses_stamp++
    else if (!literal_key(low, "env", "[")) open_value++
    s = low
    while (match(s, "(^|[^a-z0-9_])" q "?name" q "?[ \t]*:")) {
      s = substr(s, RSTART + RLENGTH)
      if (seen_name && s !~ ("^[ \t]*" q "[^" q "$]*" q)) badname++
      seen_name = 1
    }
  }
  END {
    finish()
    if (stray > 0) print "fail stray"
    else if (multiline > 0) print "fail multiline"
    else if (interp > 0) print "fail interpolated"
    else if (hidden > 0) print "fail hidden"
    else if (bad_name > 0) print "fail name"
    else if (bad_trust > 0) print "fail trust_not_internal"
    else if (bad_public > 0) print "fail public_env"
    else if (uses_stamp > 0 && (stamp_def != 1 || stamp_param != 1 || stamp_other > 0)) print "fail stamp"
    else printf "ok %d %d\n", trusting, apps
  }
' <<< "$body")"
case "$verdict" in
  "fail multiline") fail_gls "a container app in infra/main.bicep holds a multi-line string (''') whose lines these checks would read as settings" ;;
  "fail stray") fail_gls "infra/main.bicep names a trusted-proxy setting outside a container app's own block (a variable, a parameter, an existing app), so it cannot be tied to an internal ingress" ;;
  "fail interpolated") fail_gls "infra/main.bicep builds a trusted-proxy setting name with \${...}, so it cannot be read" ;;
  "fail hidden") fail_gls "infra/main.bicep names Microsoft.App/containerApps outside a resource line (a nested deployment or a string), so that app cannot be checked" ;;
  "fail name") fail_gls "a container app in infra/main.bicep has a name: that is not a plain quoted literal (a variable, a parameter or \${...}), so its settings cannot be read" ;;
  "fail trust_not_internal") fail_gls "infra/main.bicep trusts forwarded headers in a container app whose ingress is not literally internal (one properties: { and configuration: {, exactly one ingress: { and one external: false on lines of their own, no additionalPortMappings). With public ingress any client could choose its own address" ;;
  "fail public_env") fail_gls "a container app in infra/main.bicep that is not literally internal takes its properties, template, containers, env, args or command from an expression, or spreads one in (...), so a trusted-proxy setting could reach a public app unseen" ;;
  "fail stamp") fail_gls "a public container app uses env: stampEnv, but stampEnv or deploymentStamp is not defined exactly as this check knows them" ;;
  ok\ *) ;;
  *) fail_gls "the container-app check could not run" ;;
esac
read -r _ trusting apps <<< "$verdict"
echo "$label: the template runs the API as Production and declares no dev-login variable."
if [ "$trusting" = "0" ]; then
  echo "$label: no container app trusts forwarded headers ($apps container apps, $modules modules checked)."
else
  echo "$label: forwarded headers are trusted only by container apps with literally internal ingress ($trusting of $apps container apps; $modules modules checked)."
fi
