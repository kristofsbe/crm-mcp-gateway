#!/usr/bin/env bash
# Creates the two Entra app registrations for crm-mcp-gateway. Run it yourself after
# `az login --allow-no-subscriptions` in a browser, signed in with the Customer Service trial tenant's
# admin account (the --use-device-code variant may be blocked by the tenant's security defaults).
# It prints the values to put in configuration; it never grants admin consent.
#
#   ./infra/entra.sh [public-base-url]     # default http://localhost:8300
#
# 1. crm-mcp-gateway        the API: app roles, a delegated scope, a web sign-in for the pages,
#                           and permission to call Dataverse on behalf of the user (OBO).
# 2. crm-mcp-gateway-client a public client for MCP clients that use a pre-registered client
#                           (Claude Code, the eval harness), with a localhost redirect.
set -euo pipefail

BASE_URL="${1:-http://localhost:8300}"
TENANT_ID="$(az account show --query tenantId -o tsv)"
uuid() { if [ -r /proc/sys/kernel/random/uuid ]; then cat /proc/sys/kernel/random/uuid; else uuidgen | tr '[:upper:]' '[:lower:]'; fi; }

DYNAMICS_CRM="00000007-0000-0000-c000-000000000000"                # Dataverse (Dynamics CRM) resource
DYNAMICS_USER_IMPERSONATION="78ce3f0f-a1ce-49c2-8cde-64b5c0896db4" # its user_impersonation scope
VSCODE_CLIENT="aebc6443-996d-45c2-90f0-388ff96faa56"               # VS Code's Microsoft sign-in client

if [ -n "$(az ad app list --display-name crm-mcp-gateway --query '[].appId' -o tsv)" ]; then
  echo "An app named crm-mcp-gateway already exists; delete it first or reuse its values." >&2
  exit 1
fi

echo "Creating crm-mcp-gateway in tenant ${TENANT_ID:0:8}…"
API_APP_ID="$(az ad app create --display-name crm-mcp-gateway --sign-in-audience AzureADMyOrg \
  --web-redirect-uris $(printf '%s\n' "$BASE_URL/signin-oidc" "http://localhost:8300/signin-oidc" \
      "$BASE_URL/signout-callback-oidc" "http://localhost:8300/signout-callback-oidc" | sort -u) \
  --enable-id-token-issuance true --query appId -o tsv)"
API_OBJECT_ID="$(az ad app show --id "$API_APP_ID" --query id -o tsv)"

role() { # value, description
  printf '{"allowedMemberTypes":["User"],"description":"%s","displayName":"%s","id":"%s","isEnabled":true,"value":"%s"}' "$2" "$1" "$(uuid)" "$1"
}
ROLES="[$(role Cases.Read 'Read service cases'),$(role Cases.ProposeWrite 'Propose notes and follow-ups'),$(role Contacts.Unmask 'See unmasked phone numbers and emails'),$(role Audit.Read 'Read the audit log')]"
SCOPE_ID="$(uuid)"

az rest --method PATCH --uri "https://graph.microsoft.com/v1.0/applications/$API_OBJECT_ID" --headers Content-Type=application/json --body "{
  \"identifierUris\": [\"api://$API_APP_ID\"],
  \"appRoles\": $ROLES,
  \"api\": {
    \"requestedAccessTokenVersion\": 2,
    \"oauth2PermissionScopes\": [{
      \"id\": \"$SCOPE_ID\", \"value\": \"Cases.Access\", \"type\": \"User\", \"isEnabled\": true,
      \"adminConsentDisplayName\": \"Use the CRM gateway\", \"adminConsentDescription\": \"Lets an AI assistant use the CRM gateway as you.\",
      \"userConsentDisplayName\": \"Use the CRM gateway\", \"userConsentDescription\": \"Lets an AI assistant use the CRM gateway as you.\"
    }]
  },
  \"requiredResourceAccess\": [{
    \"resourceAppId\": \"$DYNAMICS_CRM\",
    \"resourceAccess\": [{ \"id\": \"$DYNAMICS_USER_IMPERSONATION\", \"type\": \"Scope\" }]
  }]
}"

# VS Code may ask for the scope without a consent prompt.
az rest --method PATCH --uri "https://graph.microsoft.com/v1.0/applications/$API_OBJECT_ID" --headers Content-Type=application/json --body "{
  \"api\": { \"preAuthorizedApplications\": [{ \"appId\": \"$VSCODE_CLIENT\", \"delegatedPermissionIds\": [\"$SCOPE_ID\"] }] }
}"

az ad sp create --id "$API_APP_ID" >/dev/null
API_SECRET="$(az ad app credential reset --id "$API_APP_ID" --display-name gateway --years 1 --query password -o tsv)"

echo "Creating crm-mcp-gateway-client…"
CLIENT_APP_ID="$(az ad app create --display-name crm-mcp-gateway-client --sign-in-audience AzureADMyOrg \
  --public-client-redirect-uris "http://localhost" "http://localhost:33418/callback" --is-fallback-public-client true \
  --query appId -o tsv)"
CLIENT_OBJECT_ID="$(az ad app show --id "$CLIENT_APP_ID" --query id -o tsv)"
az rest --method PATCH --uri "https://graph.microsoft.com/v1.0/applications/$CLIENT_OBJECT_ID" --headers Content-Type=application/json --body "{
  \"requiredResourceAccess\": [{ \"resourceAppId\": \"$API_APP_ID\", \"resourceAccess\": [{ \"id\": \"$SCOPE_ID\", \"type\": \"Scope\" }] }]
}"
az ad sp create --id "$CLIENT_APP_ID" >/dev/null

# The gateway's own names (GATEWAY_*): never DATAVERSE_CLIENT_ID/_SECRET, which belong to the
# shared ai-demos-crm app. Re-running replaces the lines instead of appending duplicates.
ENV_FILE="${ENV_FILE:-$HOME/.config/ai-demos/.env}"
setvalue() { touch "$ENV_FILE"; sed -i "/^$1=/d" "$ENV_FILE"; printf '%s=%s\n' "$1" "$2" >> "$ENV_FILE"; }
setvalue GATEWAY_ENTRA_TENANT_ID "$TENANT_ID"
setvalue GATEWAY_ENTRA_CLIENT_ID "$API_APP_ID"
setvalue GATEWAY_ENTRA_CLIENT_SECRET "$API_SECRET"
setvalue GATEWAY_ENTRA_PUBLIC_CLIENT_ID "$CLIENT_APP_ID"
unset API_SECRET

cat <<DONE

Done. GATEWAY_ENTRA_* values were written to $ENV_FILE (the secret is not printed).

Still to do by hand:
  1. Entra admin center → Enterprise applications → crm-mcp-gateway → Users and groups: assign yourself the roles
     Cases.Read, Cases.ProposeWrite (and Contacts.Unmask, Audit.Read for the team-lead view).
  2. Entra admin center → App registrations → crm-mcp-gateway → API permissions → Grant admin consent
     (Dynamics CRM user_impersonation).
  3. Power Platform admin center → the Customer Service trial → Application users → New app user:
     crm-mcp-gateway, root business unit, System Administrator (seeding sets created-on dates,
     closes cases and adds the cal_vulnerable column if support-triage hasn't yet).
DONE
