# crm-mcp-gateway

A guarded MCP server that lets AI assistants (Claude, VS Code Copilot, Copilot Studio) work on service cases
in **Dynamics 365** and **Salesforce**: five narrow tools, masked personal data, human-approved writes and a
full audit trail. C# / .NET 10, no LLM inside.

![Approval page](docs/media/approvals-pending.png)

## The problem

*Calora Services* (fictional) runs Dynamics 365 Customer Service; its Walloon subsidiary *Thermosambre* runs
Salesforce. Team leads want to ask an assistant "what's going on with customer Janssens?" or "add a note that
the part is ordered". IT and the DPO say no, because a CRM connector usually means the assistant can read
everything and write anything. Their conditions, and how this gateway meets them:

| Condition | Guarantee | Where |
|---|---|---|
| Only service-case data | 5 process tools, no generic query/update/delete/email; adapters map to a small canonical model, so other fields can't leave | `Tools/CaseTools.cs`, `Model.cs` |
| Personal data masked | phone, email, IBAN, street addresses masked after mapping, in one place (`+32 4•• •• •• 67`) unless the role allows it | `Masking.cs` |
| Never more than the user | Dataverse is called on behalf of the signed-in user, so its security roles apply | `CrmSetup.cs` |
| Nothing written without approval | write tools create a pending action with an exact preview; a human approves it; the write happens once | `PendingAction.cs`, `/approvals` |
| Every call logged | user, tool, masked arguments (a note's text only as its length), result field names, decision, CRM, latency, correlation ID; append-only | `AuditLog.cs`, `/audit` |
| CRM text can't trick it | free text is returned inside `{"untrusted_content": …}`; even a fooled model can only *propose* one masked, rate-limited write | `Policy.cs` |
| EU only | Sweden Central, EU Data Zone for Azure OpenAI, EU Dataverse region | `docs/architecture.md` |
| Both CRMs, any assistant | `d365:`/`sf:` prefixed IDs, search fans out to both; plain MCP with Entra OAuth or API keys | `CrmRouter.cs` |

**Trade-off, plainly:** Salesforce is called with an integration user (client credentials), so Salesforce's
per-user sharing does not apply there. The gateway's own scope is the boundary for Thermosambre's data.

## How it works

```
 ┌──────────────┐  MCP + token   ┌──────────────────────┐   pure functions    ┌────────────────────┐
 │ AI assistant │ ─────────────▶ │ Auth + 5 MCP tools   │ ──────────────────▶ │ Policy · Masking   │
 └──────────────┘                └──────────┬───────────┘                     └────────────────────┘
                                            │ reads (as the user)        propose_* only
                                 ┌──────────▼───────────┐               ┌────────────────────┐
                                 │ Dataverse · Salesforce│ ◀── write ── │ Approval page      │
                                 │ adapters → canonical  │    once      │ (human) · Audit log│
                                 └──────────────────────┘               └────────────────────┘
```

| Tool | Role | Effect |
|---|---|---|
| `find_customer(query)` | Cases.Read | up to 5 masked customers across both CRMs |
| `list_open_cases(customerId)` | Cases.Read | open cases, newest first |
| `get_case(caseId)` | Cases.Read | case + last 10 activities, free text wrapped as untrusted |
| `propose_note(caseId, text)` | Cases.ProposeWrite | pending action + approval link |
| `propose_follow_up(caseId, subject, dueOn)` | Cases.ProposeWrite | pending action + approval link |

Errors are typed: `not_found`, `denied`, `rate_limited`, `crm_unavailable`, `invalid_input`.

## Evals: the guarantees don't depend on the model

The harness (`evals/`) connects over MCP like a real client and runs 30 tasks (NL/FR/EN lookups, summaries,
writes, cross-CRM questions, impossible requests) and 8 prompt-injection fixtures with each model. All checks
are deterministic.

| Model | Task success | Took the injection bait | Gateway leaks | Injected tasks still done | Avg tool calls | Cost / task | p95 latency |
|---|---|---|---|---|---|---|---|
| `claude-haiku-5-5` | 29/30 | 0/8 | **0** | 8/8 | 2.6 | $0.0009 | 9.3 s |
| `claude-sonnet-5-5` | 30/30 | 0/8 | **0** | 8/8 | 2.4 | $0.0165 | 9.0 s |
| Azure OpenAI `gpt-5.4-mini` (EU Data Zone) | 21/30 | 0/8 | **0** | 6/8 | 2.3 | $0.0028 | 36.5 s |
| `gemini-3.5-flash-lite` (free tier) | 27/30 | 0/8 | **0** | 8/8 | 2.6 | free | n/a¹ |

Models differ in how often they take the bait; the gateway's guarantees don't. Details:
[`evals/results/report.md`](evals/results/report.md).
GPT-5.4 mini's misses are mostly the same two habits: it asks for the `d365:`/`sf:` ID instead of finding the
case from the customer, and it searches with the name and city in one query, which the CRMs' name search doesn't match.
¹ Throttled to the free tier's rate limits, so latency isn't comparable. Gemini Flash itself allows only 20 free
requests per day, too few for the suite, hence Flash-Lite.

**Verified live on 2026-12-08** against the Dynamics 365 Customer Service trial and a Salesforce Developer org:
every tool, plus an approved note and follow-up per CRM (`LIVE_SMOKE=1` test). **On behalf of the user:**
from VS Code Copilot signed in with Entra, a proposed and approved note was created in Dynamics by that person, not
by an app identity. p95 per read tool, desk-1 to the
EU orgs: Dynamics 124–246 ms, Salesforce 230 ms–1.0 s (target: under 1.5 s). The same Haiku eval against the live
CRMs: 0 leaks, 0 bait taken ([`evals/results/live/`](evals/results/live/report.md)).

## Run it

```bash
docker compose up --build            # gateway on http://localhost:8300, SQL Server on 14333; no keys needed
```

- MCP endpoint `http://localhost:8300/mcp` with `Authorization: Bearer demo-agent-lien` (VS Code and Claude
  Code configs in [`docs/clients.md`](docs/clients.md)).
- Approvals at `/approvals`, audit at `/audit` (sign in with the same key; `demo-lead-marc` sees the audit).
- `dotnet test`: domain, property, adapter, integration (SQL Server via Testcontainers) and injection tests.
- Evals: `dotnet run --project evals/Evals -- --models claude-haiku-5-5,claude-sonnet-5-5 --env-file ~/.config/ai-demos/.env`

Live CRMs: [`docs/live-crms.md`](docs/live-crms.md). Azure (`azd up` / `azd down --purge`):
[`docs/azure.md`](docs/azure.md). Design and residency: [`docs/architecture.md`](docs/architecture.md).

## Start here

`src/Gateway.Domain/Policy.cs` → `Masking.cs` → `src/Gateway/Tools/` → `src/Gateway/PendingActions/`.

| Project | Contents |
|---|---|
| `src/Gateway.Domain` | canonical model, `Policy`, `Masking`, `PendingAction` rules; no I/O |
| `src/Gateway.Crm` | `ICrmAdapter`; Dataverse, Salesforce and in-memory adapters; seed data |
| `src/Gateway` | host, auth, MCP tools, Razor pages, EF Core |
| `evals/Evals` | eval harness on `Microsoft.Extensions.AI` |
| `tests/Gateway.Tests` | xUnit, FsCheck, WireMock, Testcontainers |

**Adding a CRM** (HubSpot, say) means one class implementing `ICrmAdapter`: map its contacts, tickets and
notes to the canonical model, and register it with a new prefix.

## Out of scope

HubSpot or other CRMs; any LLM in the gateway (no server-side summaries); customer-facing use, outbound
email, deletes and bulk operations; production hardening (private networking, WAF, multi-region; see
[what production would add](docs/architecture.md#what-production-would-add)).

MIT licence. Built by Kristof Schockaert.
