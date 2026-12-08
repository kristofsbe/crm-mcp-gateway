# Connecting the live CRMs

Without configuration the gateway uses the in-memory demo CRM for both prefixes. Each CRM switches to
live as soon as its settings are present (see `src/Gateway/CrmSetup.cs`). The same seed data can be
loaded into both orgs:

```bash
dotnet run --project src/Gateway -- seed --live d365     # or sf; idempotent
dotnet run --project src/Gateway -- unseed --live d365   # removes only seeded records
```

## Dynamics 365 Customer Service (Dataverse)

The gateway calls Dataverse **as the signed-in user** (Entra on-behalf-of), so Dataverse security roles
and business units decide what the assistant sees. The app registration is used only to connect and to seed.

1. In the [Power Platform admin center](https://admin.powerplatform.microsoft.com), open the Customer Service
   **trial** environment and note its URL (`https://<org>.crm4.dynamics.com`).
2. In make.powerapps.com, in that environment, create a **publisher** with prefix `cal` and a solution that uses
   it. Add a **Yes/No column** on *Contact*: display name *Vulnerable*, schema name `cal_Vulnerable` (default No).
3. Run `infra/entra.sh` (creates the `crm-mcp-gateway` registration with Dataverse `user_impersonation`).
4. Admin center → environment → *Settings → Users + permissions → Application users → New app user*:
   pick `crm-mcp-gateway` and give it **System Administrator** (the seed sets `overriddencreatedon`, which needs
   the "Override Created on" privilege, and closes cases).
5. People who use the gateway need a role that reads contacts, cases, notes and activities and creates notes
   and tasks (*Customer Service Representative* covers it).
6. Settings (user secrets, `.env` for compose, or `azd env set`):

   | Setting | Value |
   |---|---|
   | `Dataverse__Url` | environment URL |
   | `Dataverse__TenantId`, `Dataverse__ClientId`, `Dataverse__ClientSecret` | the `crm-mcp-gateway` registration |
   | `Dataverse__AllowAppIdentity` | default `false`: API-key callers are refused, because the app user sees everything. Set `true` only for a demo without Entra |

Mapping: contact (+ account name) → Customer · incident → Case (category = subject) · annotation → note ·
task regarding the incident → follow-up. Writes use the pending action's ID as the record ID, so a retry can't
write twice. Unverified until the first live run: whether `ticketnumber`/`overriddencreatedon` are ignored on
the update path of an upsert.

## Salesforce (Thermosambre)

Salesforce is called with an **integration user** (OAuth client credentials), so Salesforce sharing rules are
not per person: the gateway's own scope (service cases only, canonical fields only, masking, approvals) is the
boundary. This is the trade-off stated in the README.

1. Setup → *Object Manager*: add custom fields
   - Account, Contact, Case: `Seed_Id__c`, Text(20), **External ID**, Unique
   - Contact: `Vulnerable__c`, Checkbox (default unchecked)
   - Case *Status* picklist: add **On Hold** (open); Case *Type* picklist: Breakdown, Maintenance, Installation,
     Warranty, Billing question.
2. Setup → *External Client App Manager → New*: enable OAuth, scopes `api` and `refresh_token`, enable
   **Client Credentials Flow** and set its *Run As* user to an integration user with create/read/edit/delete on
   Account, Contact, Case, CaseComment, Task and EmailMessage, and access to the custom fields.
3. Settings:

   | Setting | Value |
   |---|---|
   | `Salesforce__LoginUrl` | My Domain URL, `https://<domain>.my.salesforce.com` |
   | `Salesforce__ClientId`, `Salesforce__ClientSecret` | consumer key and secret of the External Client App |
   | `Salesforce__ApiVersion` | optional, default `v68.0` (Winter '27) |

Mapping: Contact (+ Account.Name) → Customer · Case → Case · CaseComment (`IsPublished = false`) → note ·
Task with `WhatId` = case → follow-up. Seeding upserts by `Seed_Id__c`; `CreatedDate` is the seed time
(setting it needs the "Set Audit Fields" permission). Email history is seeded as EmailMessage, which may need
Email-to-Case enabled.
