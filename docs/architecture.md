# Architecture and decisions

![Read requests pass through policy and masking. Writes require a pending SQL row and a separate decision in the approval page.](media/architecture.svg)

## One service, two entry points

[Program.cs](../src/Gateway/Program.cs) hosts a stateless Streamable HTTP endpoint at `/mcp` and cookie-authenticated Razor pages. [GatewayAuth](../src/Gateway/Auth/GatewayAuth.cs) selects Entra or a configured API key for the tool caller. The browser has its own session. Knowing an approval URL grants no authority to use it.

[CaseTools](../src/Gateway/Tools/CaseTools.cs) defines the client contract. [ToolRunner](../src/Gateway/Tools/ToolRunner.cs) obtains the caller, applies [policy](../src/Gateway.Domain/Policy.cs), invokes the tool and records its outcome. No model runs in this service.

| MCP tool | Required role | Output |
| --- | --- | --- |
| `find_customer(query)` | `Cases.Read` | Up to five customers across configured adapters, plus unavailable sources |
| `list_open_cases(customerId)` | `Cases.Read` | Open cases, newest first |
| `get_case(caseId)` | `Cases.Read` | Case, customer and up to ten recent activities |
| `propose_note(caseId, text)` | `Cases.ProposeWrite` | Internal note preview, approval URL and expiry |
| `propose_follow_up(caseId, subject, dueOn)` | `Cases.ProposeWrite` | Follow-up preview, approval URL and expiry |

Use the returned prefixed ID for subsequent calls. A display number such as `CAS-01042` is for the human reviewing the case. The [router](../src/Gateway.Crm/CrmRouter.cs) uses the prefix to select an adapter. Errors include `invalid_input`, `not_found`, `denied`, `rate_limited` and `crm_unavailable`.

## Where access is enforced

- **CRM identity.** [CrmSetup](../src/Gateway/CrmSetup.cs) uses delegated Dataverse access for Entra requests. API-key callers need an explicit app-identity override for live Dataverse. Salesforce uses a shared integration user, which needs its own carefully scoped permissions. Locally each unconfigured CRM uses its own in-memory adapter.
- **Fields and text.** Adapters map into a [shared model](../src/Gateway.Domain/Model.cs) that excludes fields such as internal cost. [Masking](../src/Gateway.Domain/Masking.cs) handles phone and email according to the caller's role and looks for IBANs and addresses in text. Case descriptions and activity bodies appear inside `untrusted_content`. The wrapper warns the client. The tool list, role checks and approval flow still apply if a model follows an instruction in a case.
- **Proposals.** Policy cleans the text, checks limits of 2,000 characters for notes and 200 for subjects, and accepts due dates from tomorrow through 60 days ahead in Brussels time. It checks for 20 existing proposals by the caller in the preceding hour. Counting and inserting are separate operations, so concurrent calls can exceed that threshold.

## What happens after a proposal

[PendingActionService](../src/Gateway/PendingActions/PendingActionService.cs) reads the target case, saves the preview in SQL Server and returns a link. The requester reviews the saved text. [PendingAction](../src/Gateway.Domain/PendingAction.cs) checks the identity, current role, 24-hour expiry and state again at decision time.

| Event | Stored state and effect |
| --- | --- |
| Reject or expire | `Rejected` or `Expired`. No CRM write. Expiry is evaluated on access. |
| Approve | The service saves `Approved` using a SQL row version before calling the adapter. A competing decision discards its stale update and logs a denial. |
| Dataverse needs a new session before writing | The service releases the claim to `Pending`. The requester signs in and approves again. |
| Adapter returns a record | `Executed` with the record ID and a link where available. |
| Adapter throws another error | `Failed`. A timeout can leave the remote outcome unknown. |

A process crash between the CRM write and the SQL update can leave an action marked `Approved`. Investigate the remote record before retrying. [Dataverse](../src/Gateway.Crm/Dataverse/DataverseAdapter.cs) uses the action GUID as the new record ID. [Salesforce](../src/Gateway.Crm/Salesforce/SalesforceAdapter.cs) assigns its own IDs. When the Salesforce user lacks Task access, follow-ups become private case comments, which carry a due date in text but cannot trigger task reminders.

The [integration tests](../tests/Gateway.Tests/Integration/ToolTests.cs) reproduce competing decisions with two EF Core contexts. The [page tests](../tests/Gateway.Tests/Integration/PageTests.cs) exercise cookies, antiforgery tokens and duplicate submissions.

## Data flow and residency

SQL retains proposal text, target details, identities and outcomes. The [audit log](../src/Gateway/Data/AuditLog.cs) stores masked arguments, result field paths, decision, source, latency and correlation ID. A proposed note contributes only its length to the audit arguments. Search terms and follow-up subjects can still contain personal information. Protect both stores accordingly.

The [recorded Azure deployment](azure.md) used Sweden Central and an EU Data Zone model for evaluations. The assistant controls which prompts and tool results reach its model provider. Verify each CRM region, the client and the provider separately before promising EU-only processing.

## What production would add

Start with retention rules, least-privilege Salesforce access, recovery for ambiguous writes and durable audit export. The application rejects edits through its normal audit save path. A database administrator can still change rows. For independent approval, add a reviewer role and queue alongside the decision rules. For scale-out, replace startup schema creation with migrations and share token caches and Data Protection keys across replicas. See the [Azure operations notes](azure.md#what-production-would-add).
