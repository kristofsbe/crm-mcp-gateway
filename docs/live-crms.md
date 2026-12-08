# Connecting the live CRMs

Without configuration the gateway uses the in-memory demo CRM for both prefixes. Each CRM switches to live as
soon as its settings are present (`src/Gateway/CrmSetup.cs`). The Calora demos share one
`~/.config/ai-demos/.env` with fixed names (see [`.env.example`](../.env.example)); `src/Gateway/SharedEnv.cs`
maps them to the gateway's settings.

The org-side clicks (integration user, External Client App `ai-demos`, the Dataverse trial and its shared app)
are in the combined Calora CRM setup checklist that covers all three demos. This page lists only what is
specific to this repo.

## Salesforce (Thermosambre)

Salesforce is called with the shared **integration user** through the shared External Client App `ai-demos`
(OAuth client credentials). Salesforce sharing is therefore not per person: the gateway's own scope (service
cases only, canonical fields only, masking, approvals) is the boundary. The README states this trade-off.

What this demo may touch is its own permission set, **CRM MCP Gateway**. Fields, picklist values and the
permission set are metadata in `infra/salesforce/`, deployed with `sf` to the admin org alias `demo`:

```bash
./infra/salesforce/deploy.sh --check   # check-only deploy: validates, writes nothing
./infra/salesforce/deploy.sh           # validate, deploy, assign the permission set to the integration user
```

- `Gateway_Seed_Id__c` (Text(20), External ID, unique) on Account, Contact and Case: the upsert key for seeding.
- `Vulnerable__c` (Checkbox) on Contact: shared with support-triage, deployed only if it doesn't exist yet.
- Case Status gains **On Hold**; Case Type gains Breakdown, Maintenance, Installation, Warranty, Billing question.
  The script retrieves the org's current value sets and only adds what's missing.
- Permission set `CRM_MCP_Gateway`: create/read/edit/delete on Account, Contact, Case and EmailMessage, Edit Tasks,
  and field access for the fields above. Unseed deletes only records with a `Gateway_Seed_Id__c`.

Mapping: Contact (+ Account.Name) → Customer · Case → Case · CaseComment (`IsPublished = false`) → note ·
Task with `WhatId` = case → follow-up. `CreatedDate` is the seed time (setting it needs "Set Audit Fields").

**Licence limit (found live, 2026-12-08):** the shared integration user has the *Salesforce Integration* licence,
which has no access to activities (Task) and, without Email-to-Case, none to EmailMessage. The adapter checks the
global describe once and then falls back to internal case comments: a follow-up becomes
`Follow-up due yyyy-MM-dd: subject`, and seeded task and email history becomes comments (subject, blank line, body).

## Dynamics 365 Customer Service (Dataverse)

The gateway calls Dataverse **as the signed-in user** (Entra on-behalf-of), so Dataverse security roles and business
units decide what the assistant sees. That needs its own app registration with an exposed API and app roles, so
it can't use the shared `ai-demos-crm` app; its values are named `GATEWAY_ENTRA_*`.

Repo-specific steps (after the shared trial setup):

1. `az login --allow-no-subscriptions` in a browser as the trial tenant's admin (the `--use-device-code` variant
   may be blocked by the tenant's security defaults), then `./infra/entra.sh`. This creates
   `crm-mcp-gateway` (API, app roles, Dynamics `user_impersonation`) and `crm-mcp-gateway-client`, and writes the
   `GATEWAY_ENTRA_*` values to the `.env`.
2. Entra admin center: assign yourself the four app roles on *crm-mcp-gateway*, and **grant admin consent** for
   Dynamics CRM `user_impersonation`.
3. Power Platform admin center → the Customer Service **trial** → Application users → New app user:
   *crm-mcp-gateway*, root business unit, **System Administrator** (seeding sets created-on dates, closes cases and
   may create a column; acceptable in the trial only).
4. People who use the gateway need a role that reads contacts, cases, notes and activities and creates notes and
   tasks (*Customer Service Representative* covers it).

**Safety check.** Before any seed, write or even serving, the gateway compares the connected environment's display
name with `DATAVERSE_ENV_NAME` and refuses to continue on a mismatch, so it can never touch another environment.

**Schema.** `seed --live d365` first makes sure the shared schema exists, creating only what is missing (the
schema order is support-triage → claim-intake → crm-mcp-gateway, so normally it all exists already):
the publisher *Calora (demo)* (`calora`, prefix `cal`, option value prefix 10000), this demo's unmanaged solution
`CrmMcpGateway`, and the Yes/No column `cal_vulnerable` on Contact.

```bash
dotnet run --project src/Gateway -- seed --live d365 --env-file ~/.config/ai-demos/.env     # or sf; idempotent
dotnet run --project src/Gateway -- unseed --live d365 --env-file ~/.config/ai-demos/.env   # removes only seeded records
```

API-key callers are refused by Dataverse mode unless `Dataverse__AllowAppIdentity=true`, because the app user sees
everything. Mapping: contact (+ account name) → Customer · incident → Case (category = subject) · annotation → note ·
task regarding the incident → follow-up. Writes use the pending action's ID as the record ID, so a retry can't write
twice.
