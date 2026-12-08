#!/usr/bin/env bash
# Deploys crm-mcp-gateway's Salesforce metadata to the admin org (alias `demo`) and gives the shared
# integration user (the `ai-demos` External Client App's Run-As user) the CRM MCP Gateway permission set.
#
#   ./infra/salesforce/deploy.sh            # validate, then deploy
#   ./infra/salesforce/deploy.sh --check    # validate only (check-only deploy, writes nothing)
#
# Everything is additive and safe to re-run:
# - Gateway_Seed_Id__c (Account, Contact, Case): this demo's upsert key.
# - Vulnerable__c (Contact): shared with support-triage; deployed only if it doesn't exist yet.
# - Case Status gets "On Hold", Case Type gets the Calora categories. The org's current value sets are
#   retrieved and only missing values are added, so values other demos rely on are never removed.
# - Permission set CRM_MCP_Gateway, assigned to the integration user.
#
# Set SF_INTEGRATION_USERNAME if the org has more than one API-only integration user.
set -euo pipefail

ORG="${SF_ORG:-demo}"
HERE="$(cd "$(dirname "$0")" && pwd)"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
cp -r "$HERE/sfdx-project.json" "$HERE/force-app" "$WORK/"
cd "$WORK"

sf org display --target-org "$ORG" >/dev/null || { echo "Org alias '$ORG' is not connected."; exit 1; }

if sf sobject describe --sobject Contact --target-org "$ORG" --json \
    | python3 -c 'import json,sys; sys.exit(0 if any(f["name"]=="Vulnerable__c" for f in json.load(sys.stdin)["result"]["fields"]) else 1)'; then
  echo "Contact.Vulnerable__c exists (support-triage); keeping it as is."
  rm force-app/main/default/objects/Contact/fields/Vulnerable__c.field-meta.xml
fi

echo "Merging Case Status and Case Type values…"
sf project retrieve start --metadata StandardValueSet:CaseStatus --metadata StandardValueSet:CaseType \
  --target-org "$ORG" --output-dir retrieved >/dev/null
python3 "$HERE/merge_values.py" retrieved force-app/main/default/standardValueSets

echo "Validating (check-only)…"
sf project deploy start --source-dir force-app --target-org "$ORG" --dry-run --wait 10
[ "${1:-}" = "--check" ] && exit 0

echo "Deploying…"
sf project deploy start --source-dir force-app --target-org "$ORG" --wait 10

USERNAME="${SF_INTEGRATION_USERNAME:-}"
if [ -z "$USERNAME" ]; then
  USERNAME="$(sf data query --target-org "$ORG" --json --query \
    "SELECT Username FROM User WHERE IsActive = true AND Profile.Name = 'Minimum Access - API Only Integrations'" \
    | python3 -c 'import json,sys; r=json.load(sys.stdin)["result"]["records"]; print(r[0]["Username"] if len(r)==1 else "")')"
fi
[ -n "$USERNAME" ] || { echo "Set SF_INTEGRATION_USERNAME: found zero or several integration users."; exit 1; }
sf org assign permset --name CRM_MCP_Gateway --on-behalf-of "$USERNAME" --target-org "$ORG" \
  || echo "(already assigned?)"
echo "Done."
