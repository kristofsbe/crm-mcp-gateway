# Architecture and decisions

```
 AI client (Claude / VS Code Copilot / Copilot Studio / eval harness)
        │  MCP over HTTPS + Entra token or API key
        ▼
 ┌──────────────────────── Gateway (ASP.NET Core, one container) ─────────────────────┐
 │ GatewayAuth (Entra JWT | API key) → CaseTools → ToolRunner → Policy.Authorize (pure) │
 │      → CrmRouter → DataverseAdapter (on behalf of the user) | SalesforceAdapter       │
 │      → canonical model → Masking → untrusted_content wrappers                         │
 │ propose_* → PendingAction (SQL) → /approvals (human) → adapter write, once            │
 │ every call and decision → AuditEntry (SQL, append-only)                               │
 └───────────────────────────────────────────────────────────────────────────────────────┘
```

## Where each guarantee lives

| Requirement | Code |
|---|---|
| BR1 only five tools | `src/Gateway/Tools/CaseTools.cs`; contract snapshot `tests/…/Integration/tools.snapshot.json` |
| BR2 allow-list by construction | `src/Gateway.Domain/Model.cs`; adapters copy only these fields (`InMemoryCrm`, `DataverseAdapter`, `SalesforceAdapter` + typed DTOs) |
| BR3 masking in one place | `src/Gateway.Domain/Masking.cs`, called from `CaseTools` and the audit log |
| BR4 acts as the user | `src/Gateway/CrmSetup.cs` (OBO token per request for Dataverse) |
| BR5 writes need approval | `src/Gateway.Domain/PendingAction.cs`, `src/Gateway/PendingActions/PendingActionService.cs`, `Pages/Approvals` |
| BR6 write limits | `src/Gateway.Domain/Policy.cs` (one record per action, 20/hour, 2,000 chars, links stripped) |
| BR7 untrusted content | `Untrusted` type in the model, serialised as `{"untrusted_content": …}`; tool descriptions and server instructions |
| BR8 audit | `src/Gateway/Data/AuditLog.cs`, `GatewayDb.SaveChangesAsync` refuses updates and deletes |
| BR9 roles | `Policy.Authorize` (first check), `GatewayAuth` (role claims), page policies |
| BR10 one gateway, two CRMs | `CrmId` prefixes, `CrmRouter` fan-out, `ICrmAdapter` |

## Decisions

1. **Guardrails are code at the tool boundary, never a prompt.** `Policy` and `Masking` are pure functions with
   unit and property tests (FsCheck). The model's instructions help it behave; they are not what keeps data safe.
2. **Narrow tools.** No query, update, delete or email tool exists, so no prompt can reach one.
3. **Writes are proposals.** A proposal stores the exact, cleaned text and the masked case and customer the
   approver will see. Approving claims the action (Pending → Approved, row-version guarded) before the CRM write,
   so double clicks and races write once. Dataverse also uses the action ID as the record ID.
4. **The gateway acts as the user where the CRM supports it.** Dataverse gets an on-behalf-of token, so its roles
   and business units apply. Salesforce uses an integration user; the gateway's scope is then the boundary.
5. **No LLM in the gateway.** It is deterministic, so its tests need no keys and its guarantees don't depend on
   which model sits in the client.

## Data flow and residency

- The gateway, its SQL database and Key Vault run in **Sweden Central**; Azure OpenAI uses the EU Data Zone.
- The Dataverse trial environment is in the EU region (crm4); the Salesforce Developer org's instance is
  chosen at sign-up (pick an EU instance for production).
- The gateway stores only pending actions (proposed text, masked case title and customer name) and the audit
  log (masked arguments, field names, decisions). It stores no CRM records.
- What reaches a model provider is decided by the client: masked tool results only. Choose an EU-hosted model
  (Azure OpenAI Data Zone EU, or a provider's EU processing option) for EU-only processing end to end.

## What production would add

Private networking (VNet-integrated Container Apps, private endpoints for SQL and Key Vault), a WAF in front,
EF Core migrations instead of `EnsureCreated`, a distributed token cache for on-behalf-of tokens, a four-eyes
approval rule (`PendingAction.CannotDecide`), audit export to immutable storage, per-team scoping for the
Salesforce integration user, and multi-region failover.
