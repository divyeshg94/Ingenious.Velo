#!/usr/bin/env bash
# Turns on Velo On-Call in the existing velo App Service, with every secret kept in Key Vault.
#
#   1. checks the app and its plan (one instance, a tier that supports Always On),
#   2. turns on WebSockets (ConversationRelay needs them) and Always On (no cold start on a call),
#   3. gives the app a system-assigned identity that can read secrets from your Key Vault,
#   4. asks for each secret the settings file names with "@kv:<secret-name>" and isn't in the vault yet,
#   5. writes the settings as Voice__* app settings, secrets as Key Vault references,
#   6. checks the voice endpoints answer.
#
# Settings are only added or updated, never removed. Saving app settings restarts the app, so
# run it at a quiet time. Running it again changes nothing that's already in place.
#
# Needs: bash, az (signed in, with rights to the app and to grant roles on the vault), jq, curl.
# Environment:
#   RESOURCE_GROUP   the app's resource group
#   KEY_VAULT_NAME   an existing Key Vault for the voice secrets (this script creates no resources)
#   WEBAPP_NAME      the App Service, "velo" by default
#   SETTINGS_FILE    the "Voice" section as JSON, infra/voice/voice.settings.json by default
#                    (copy voice.settings.example.json; that path is git-ignored)
set -euo pipefail
shopt -s inherit_errexit

here="$(cd "$(dirname "$0")" && pwd)"
: "${RESOURCE_GROUP:?Set RESOURCE_GROUP}"
: "${KEY_VAULT_NAME:?Set KEY_VAULT_NAME}"
WEBAPP_NAME="${WEBAPP_NAME:-velo}"
SETTINGS_FILE="${SETTINGS_FILE:-$here/voice.settings.json}"
for tool in az jq curl; do command -v "$tool" >/dev/null || { echo "$tool is required" >&2; exit 1; }; done
fail() { echo "Stopped: $*" >&2; exit 1; }

# --- Check the settings before anything changes -------------------------------------------------
[ -f "$SETTINGS_FILE" ] || fail "no settings file at $SETTINGS_FILE (copy voice.settings.example.json)"
settings=$(jq -e 'if type == "object" then . else error("not an object") end' "$SETTINGS_FILE") \
  || fail "$SETTINGS_FILE isn't a JSON object"

problems=$(jq -r '
  # .NET binds configuration keys case-insensitively, so secrets are matched the same way.
  def secret_keys: ["twilioauthtoken","clientsecret","pin","adoworkitemtoken","adopipelinetoken"];
  def leaves: paths(type | . == "string" or . == "number" or . == "boolean");
  def e164: type == "string" and test("^\\+[0-9]{8,15}$");
  [ ([paths | .[] | strings | select(test("^[A-Za-z0-9]+$") | not)] | unique | .[]
      | "key \"\(.)\" may only use letters and digits; nest objects instead of using __ or :"),
    (if .Enabled != true then "Enabled must be true" else empty end),
    (if ((.PublicBaseUrl // "") | test("^https://[^<>]+$")) then empty else "PublicBaseUrl must be the https address Twilio calls" end),
    (if ((.Lines // []) | length) == 0 then "Lines is empty" else empty end),
    ((.Lines // []) | to_entries[] | .key as $i | .value |
      (if (.PhoneNumber | e164) then empty else "Lines[\($i)].PhoneNumber must be E.164, like +15551234567" end),
      (if .OnCallNumber == null or (.OnCallNumber | e164) then empty else "Lines[\($i)].OnCallNumber must be E.164" end),
      ((.AllowedCallers // []) | to_entries[] | select(.value | e164 | not) | "Lines[\($i)].AllowedCallers[\(.key)] must be E.164"),
      ((.Contacts // []) | to_entries[] | select(.value.PhoneNumber | e164 | not) | "Lines[\($i)].Contacts[\(.key)].PhoneNumber must be E.164"),
      (if (.OrgId // "") == "" or (.ProjectId // "") == "" then "Lines[\($i)] needs OrgId and ProjectId" else empty end),
      (if .AllowAnyCaller != true and ((.Pin // "") == "") then "Lines[\($i)] needs a Pin unless AllowAnyCaller is true" else empty end)),
    (if (.JudgePage.PhoneNumber // "") == "" or (.JudgePage.PhoneNumber | e164) then empty else "JudgePage.PhoneNumber must be E.164" end),
    (leaves as $p | select(($p[-1] | tostring | ascii_downcase) as $k | secret_keys | index($k))
      | getpath($p) as $v | select(($v | tostring | startswith("@kv:")) | not)
      | "\($p | map(tostring) | join(".")) is a secret: write it as \"@kv:<secret-name>\", not the value"),
    (paths(strings) as $p | select(getpath($p) | test("[<>]"))
      | "\($p | map(tostring) | join(".")) still has a <placeholder>"),
    ((.Lines // []) | to_entries[] | select(.value.RollbackPipelineId != null and (.value.RollbackPipelineId | type != "number" or . < 1))
      | "Lines[\(.key)].RollbackPipelineId must be the pipeline id from setup-demo-org.sh, or left out"),
    ([.. | strings | select(startswith("@kv:")) | ltrimstr("@kv:") | select(test("^[0-9A-Za-z-]{1,127}$") | not)]
      | .[] | "Key Vault secret name \"\(.)\" may only use letters, digits and dashes")
  ] | .[]' <<<"$settings" 2>/dev/null) || fail "couldn't read $SETTINGS_FILE"
judge=$(jq -r '.JudgePage.PhoneNumber // ""' <<<"$settings")
if [ -n "$judge" ] && ! jq -e --arg n "$judge" '[.Lines[] | select(.AllowAnyCaller == true) | .PhoneNumber] | index($n)' <<<"$settings" >/dev/null; then
  problems+=$'\n'"JudgePage.PhoneNumber must be a line with AllowAnyCaller, or the page stays a 404"
fi
problems=$(sed '/^$/d' <<<"$problems")
[ -z "$problems" ] || fail $'the settings file needs fixing:\n'"$problems"

az account show -o none 2>/dev/null || fail "az isn't signed in (run az login)"

# --- 1. The app and its plan ---------------------------------------------------------------------
echo "1/6 App ${WEBAPP_NAME}"
app=$(az webapp show -g "$RESOURCE_GROUP" -n "$WEBAPP_NAME" -o json) || fail "can't find the app"
plan=$(az appservice plan show --ids "$(jq -r '.appServicePlanId' <<<"$app")" -o json)
tier=$(jq -r '.sku.tier' <<<"$plan")
workers=$(jq -r '.sku.capacity // 1' <<<"$plan")
echo "   plan $(jq -r '.name' <<<"$plan"), tier ${tier}, ${workers} instance(s)"
if [ "$workers" -gt 1 ]; then
  echo "   WARNING: call state is kept in memory, so voice needs a single instance. Calls can fail while" >&2
  echo "   this plan runs ${workers}. Scale it to 1 (and check autoscale rules) before the demo." >&2
fi

# --- 2. WebSockets and Always On -----------------------------------------------------------------
echo "2/6 WebSockets and Always On"
case "$tier" in
  Free|Shared|Dynamic)
    az webapp config set -g "$RESOURCE_GROUP" -n "$WEBAPP_NAME" --web-sockets-enabled true -o none
    echo "   WebSockets on. Always On isn't available on the ${tier} tier, so the first call after a quiet spell may be slow." ;;
  *)
    az webapp config set -g "$RESOURCE_GROUP" -n "$WEBAPP_NAME" --web-sockets-enabled true --always-on true -o none
    echo "   both on" ;;
esac

# --- 3. Identity and Key Vault access ------------------------------------------------------------
echo "3/6 Key Vault ${KEY_VAULT_NAME}"
principal=$(az webapp identity assign -g "$RESOURCE_GROUP" -n "$WEBAPP_NAME" --query principalId -o tsv)
kv=$(az keyvault show -n "$KEY_VAULT_NAME" -o json) || fail "can't find Key Vault ${KEY_VAULT_NAME}; this script doesn't create one"
kv_id=$(jq -r '.id' <<<"$kv")
vault_uri=$(jq -r '.properties.vaultUri' <<<"$kv")
if [ "$(jq -r '.properties.enableRbacAuthorization // false' <<<"$kv")" = "true" ]; then
  if [ -z "$(az role assignment list --assignee "$principal" --scope "$kv_id" --role "Key Vault Secrets User" --query '[0].id' -o tsv)" ]; then
    az role assignment create --assignee-object-id "$principal" --assignee-principal-type ServicePrincipal \
      --role "Key Vault Secrets User" --scope "$kv_id" -o none
    echo "   granted the app Key Vault Secrets User (can take a few minutes to apply)"
  else
    echo "   the app can already read secrets"
  fi
else
  az keyvault set-policy -n "$KEY_VAULT_NAME" --object-id "$principal" --secret-permissions get -o none
  echo "   access policy: the app can get secrets"
fi

# --- 4. Secrets ----------------------------------------------------------------------------------
echo "4/6 Secrets"
secret_names=$(jq -r '[.. | strings | select(startswith("@kv:")) | ltrimstr("@kv:")] | unique | .[]' <<<"$settings")
for name in $secret_names; do
  if lookup_err=$(az keyvault secret show --vault-name "$KEY_VAULT_NAME" -n "$name" --query id -o tsv 2>&1 >/dev/null); then
    echo "   ${name}: already in the vault, kept"
    continue
  fi
  # Only a confirmed "not found" may write a new secret; anything else (no permission, a network
  # error) could otherwise replace a secret that's already there.
  grep -q "SecretNotFound" <<<"$lookup_err" || fail "couldn't check ${name} in the vault: ${lookup_err}"
  [ -r /dev/tty ] || fail "secret ${name} isn't in the vault and there's no terminal to ask for it"
  printf '   %s: paste the value (not shown), then Enter: ' "$name" > /dev/tty
  IFS= read -rs value < /dev/tty; echo > /dev/tty
  [ -n "$value" ] || fail "no value given for ${name}"
  tmp=$(umask 077 && mktemp)
  trap 'rm -f -- "$tmp"' EXIT
  trap 'exit 130' INT TERM
  printf '%s' "$value" > "$tmp"; unset value
  az keyvault secret set --vault-name "$KEY_VAULT_NAME" -n "$name" --file "$tmp" --encoding utf-8 -o none \
    || fail "couldn't save ${name}"
  rm -f -- "$tmp"
  trap - EXIT INT TERM
  echo "   ${name}: saved"
done

# --- 5. App settings -----------------------------------------------------------------------------
echo "5/6 App settings"
# NUL-separated, so a value with a line break stays one setting. false is written too, so turning
# a flag like AllowAnyCaller off replaces the old true.
mapfile -d '' -t pairs < <(jq -j --arg uri "$vault_uri" '
  paths(type | . == "string" or . == "number" or . == "boolean") as $p | getpath($p) as $v
  | "Voice__" + ($p | map(tostring) | join("__")) + "="
    + (if ($v | type) == "string" and ($v | startswith("@kv:"))
       then "@Microsoft.KeyVault(SecretUri=" + $uri + "secrets/" + ($v | ltrimstr("@kv:")) + "/)"
       else ($v | tostring) end) + "\u0000"' <<<"$settings")
new_keys=$(printf '%s\n' "${pairs[@]}" | cut -d= -f1 | sort)
old_keys=$(az webapp config appsettings list -g "$RESOURCE_GROUP" -n "$WEBAPP_NAME" \
  --query "[?starts_with(name, 'Voice__')].name" -o tsv | sort)
az webapp config appsettings set -g "$RESOURCE_GROUP" -n "$WEBAPP_NAME" --settings "${pairs[@]}" -o none
echo "   ${#pairs[@]} Voice settings saved; the app is restarting"
stale=$(comm -23 <(printf '%s\n' "$old_keys" | sed '/^$/d') <(printf '%s\n' "$new_keys"))
if [ -n "$stale" ]; then
  echo "   These Voice settings are on the app but not in your file, and were left as they are:"
  sed 's/^/     /' <<<"$stale"
fi

# --- 6. Check ------------------------------------------------------------------------------------
echo "6/6 Check"
base=$(jq -r '.PublicBaseUrl' <<<"$settings" | sed 's#/*$##')
code=000
for _ in $(seq 1 24); do
  # An unsigned POST with no form gets 400 once voice is on, and 404 while it's off.
  code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "${base}/api/voice/twiml" || true)
  [ "$code" = "400" ] && break
  sleep 5
done
check_failed=""
if [ "$code" = "400" ]; then echo "   voice endpoints are answering"
else echo "   voice endpoints answered ${code}, expected 400; check the app's logs" >&2; check_failed=1; fi
if [ -n "$judge" ]; then
  page=$(curl -s -o /dev/null -w '%{http_code}' "${base}/voice/try" || true)
  if [ "$page" = "200" ]; then echo "   judge page is up at ${base}/voice/try"
  else echo "   judge page ${base}/voice/try answered ${page}, expected 200" >&2; check_failed=1; fi
fi

cat <<NEXT

Next, in the Twilio console, set each number's voice webhook (HTTP POST) to:
  ${base}/api/voice/twiml
Key Vault references can take a few minutes to resolve after a new role assignment; if a call
says the line isn't set up, wait and restart the app once.
NEXT
[ -z "$check_failed" ] || exit 1
