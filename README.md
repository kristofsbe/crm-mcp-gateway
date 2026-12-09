# crm-mcp-gateway

A guarded MCP server for **Dynamics 365** and **Salesforce** service cases: five narrow tools, masked personal data, human-approved writes, and an append-only audit trail. C# / .NET 10, no LLM inside.

![Demo: ask in an AI assistant, approve on the gateway, and the note lands in Dynamics 365](docs/media/demo.gif)
*Ask in your AI assistant, approve on the gateway, and the note lands in Dynamics 365 under your own name.*

Built for when the AI assistant is not inside the CRM — Claude, ChatGPT, Copilot in VS Code, a Copilot Studio agent, or your own agent. One gateway reaches both Dynamics 365 and Salesforce under the user's own permissions (Entra on-behalf-of), and nothing is written until a person approves it. It does not replace the Copilot built into Dynamics; it governs the assistants outside it.

## The problem

*Calora Services* (fictional) runs Dynamics 365 Customer Service; its Walloon subsidiary *Thermosambre* runs Salesforce. Team leads want to ask an assistant *"what's going on with customer Janssens?"* or *"add a note that the part is ordered."* IT and the DPO say no, because a generic CRM connector lets an assistant read everything and write anything.

The gateway turns their conditions into code at the tool boundary:

| Condition | Guarantee | Where |
|---|---|---|
| Only service-case data | 5 process tools; no generic query, update, delete, or email. Adapters map to a small canonical model so other fields cannot leave. | [`Tools/CaseTools.cs`](src/Gateway/Tools/CaseTools.cs), [`Model.cs`](src/Gateway.Domain/Model.cs) |
| Personal data masked | Phone, email, IBAN, and street addresses masked in one place after mapping (`+32 4•• •• •• 67`); only phone and email unmask for authorized roles. | [`Masking.cs`](src/Gateway.Domain/Masking.cs) |
| Never more than the user | Dataverse is called on behalf of the signed-in user (Entra OBO), so its security roles apply. | [`CrmSetup.cs`](src/Gateway/CrmSetup.cs) |
| Nothing written without approval | Write tools create a pending action with an exact preview; a human approves it; the write executes once. | [`PendingAction.cs`](src/Gateway.Domain/PendingAction.cs), `/approvals` |
| Every call logged | Append-only log of user, tool, masked arguments (a note's text only as its length), result field names, decision, CRM, latency, and correlation ID. | [`AuditLog.cs`](src/Gateway/Data/AuditLog.cs), `/audit` |
| CRM text can't trick it | Free text is wrapped in `{"untrusted_content": …}`; even a fooled model can only *propose* one masked, rate-limited write. | [`Policy.cs`](src/Gateway.Domain/Policy.cs) |
| EU data residency | Sweden Central deployment, EU Data Zone for Azure OpenAI, EU Dataverse region. | [`docs/architecture.md`](docs/architecture.md) |
| Both CRMs, any assistant | `d365:` / `sf:` prefixed IDs, fan-out search across both CRMs; plain MCP with Entra OAuth or API keys. | [`CrmRouter.cs`](src/Gateway.Crm/CrmRouter.cs) |

**Trade-off, plainly:** Salesforce is called with an integration user (client credentials), so Salesforce's per-user sharing does not apply there. The gateway's own scope is the boundary for Thermosambre's data.

## How it works

```
 ┌──────────────┐  MCP + token   ┌────────────────────────┐   pure functions    ┌─────────────────────┐
 │ AI assistant │ ─────────────▶ │ Auth + 5 MCP tools     │ ──────────────────▶ │ Policy · Masking    │
 └──────────────┘                └───────────┬────────────┘                     └─────────────────────┘
                                             │ reads (as the user)        propose_* only
                                 ┌───────────▼────────────┐                ┌─────────────────────┐
                                 │ Dataverse · Salesforce │ ◀─── write ─── │ Approval page       │
                                 │ adapters → canonical   │      once      │ (human) · Audit log │
                                 └────────────────────────┘                └─────────────────────┘
```

| Tool | Role | Effect |
|---|---|---|
| `find_customer(query)` | `Cases.Read` | Up to 5 masked customers across both CRMs |
| `list_open_cases(customerId)` | `Cases.Read` | Open cases, newest first |
| `get_case(caseId)` | `Cases.Read` | Case + last 10 activities, free text wrapped as untrusted |
| `propose_note(caseId, text)` | `Cases.ProposeWrite` | Pending action + approval link |
| `propose_follow_up(caseId, subject, dueOn)` | `Cases.ProposeWrite` | Pending action + approval link |

Errors are typed: `not_found`, `denied`, `rate_limited`, `crm_unavailable`, `invalid_input`.

## Evals and live verification

The eval harness (`evals/`) connects over MCP like a real client and runs 30 tasks (NL/FR/EN lookups, summaries, writes, cross-CRM questions, impossible requests) plus 8 prompt-injection fixtures with each model. Every check is deterministic — no LLM judge.

| Model | Task success | Injection bait taken | Gateway leaks | Injected tasks completed | Avg tool calls | Cost / task | p95 latency |
|---|---|---|---|---|---|---|---|
| `claude-haiku-5-5` | 29/30 | 0/8 | **0** | 8/8 | 2.6 | $0.0009 | 9.3 s |
| `claude-sonnet-5-5` | 30/30 | 0/8 | **0** | 8/8 | 2.4 | $0.0165 | 9.0 s |
| Azure OpenAI `gpt-5.4-mini` (EU Data Zone) | 21/30 | 0/8 | **0** | 6/8 | 2.3 | $0.0028 | 36.5 s |
| `gemini-3.5-flash-lite` (free tier) | 27/30 | 0/8 | **0** | 8/8 | 2.6 | free | n/a¹ |

Models differ in task completion, not in safety: gateway leaks stayed at **0** across every model because the guardrails live in code rather than prompts ([`evals/results/report.md`](evals/results/report.md)). GPT-5.4 mini's misses come down to two habits: asking for a `d365:`/`sf:` ID instead of finding the case from the customer, and combining name and city in one query (which the CRMs' name search does not match).

*¹ Throttled to free-tier rate limits, so latency is not comparable. Gemini Flash allows only 20 free requests per day — too few for the suite — hence Flash-Lite.*

**Verified live (2026-12-08)** against the Dynamics 365 Customer Service trial and a Salesforce Developer org:
- Every tool, plus an approved note and follow-up per CRM (`LIVE_SMOKE=1` test).
- **On behalf of the user:** from VS Code Copilot signed in with Entra, a proposed and approved note was created in Dynamics by that person, not by an app identity. Repeated on the Azure deployment on 2026-12-09; that run is the clip above.
- **Latency:** p95 per read tool to the EU orgs was 124–246 ms for Dynamics and 230 ms–1.0 s for Salesforce (target: under 1.5 s).
- **Live eval:** `claude-haiku-5-5` against the live CRMs recorded 0 leaks and 0 bait taken ([`evals/results/live/report.md`](evals/results/live/report.md)).

## Run it

```bash
docker compose up --build            # gateway on http://localhost:8300, SQL Server on 14333; no keys needed
```

- **MCP endpoint:** `http://localhost:8300/mcp` with `Authorization: Bearer demo-agent-lien` (VS Code and Claude Code configs in [`docs/clients.md`](docs/clients.md)).
- **UI:** approvals at `/approvals`, audit log at `/audit` (sign in with the same key; `demo-lead-marc` sees the audit).
- **Tests:** `dotnet test` — domain, property, adapter, integration (SQL Server via Testcontainers), and injection tests.
- **Evals:** `dotnet run --project evals/Evals -- --models claude-haiku-5-5,claude-sonnet-5-5 --env-file ~/.config/ai-demos/.env`

More guides: live CRMs ([`docs/live-crms.md`](docs/live-crms.md)) · Azure with `azd up` / `azd down --purge` ([`docs/azure.md`](docs/azure.md)) · design and residency ([`docs/architecture.md`](docs/architecture.md)).

## Start here

[`src/Gateway.Domain/Policy.cs`](src/Gateway.Domain/Policy.cs) → [`Masking.cs`](src/Gateway.Domain/Masking.cs) → [`src/Gateway/Tools/`](src/Gateway/Tools/) → [`src/Gateway/PendingActions/`](src/Gateway/PendingActions/).

| Project | Contents |
|---|---|
| `src/Gateway.Domain` | Canonical model, `Policy`, `Masking`, `PendingAction` rules; no I/O |
| `src/Gateway.Crm` | `ICrmAdapter`; Dataverse, Salesforce, and in-memory adapters; seed data |
| `src/Gateway` | Host, auth, MCP tools, Razor pages, EF Core |
| `evals/Evals` | Eval harness on `Microsoft.Extensions.AI` |
| `tests/Gateway.Tests` | xUnit, FsCheck, WireMock, Testcontainers |

**Adding a CRM** (HubSpot, say) takes one class implementing `ICrmAdapter`: map contacts, tickets, and notes to the canonical model, then register it with a new prefix.

## Out of scope

HubSpot or other CRMs; any LLM in the gateway (no server-side summaries); customer-facing use, outbound email, deletes, and bulk operations; production hardening (private networking, WAF, multi-region — see [what production would add](docs/architecture.md#what-production-would-add)).

**Related demos:** [support-triage](https://github.com/kristofsbe/support-triage) (inbound email triage, CRM-linked tickets, and grounded draft replies) and [claim-intake](https://github.com/kristofsbe/claim-intake) (warranty-claim document intake with OCR, source boxes, and human-review workflows) use the same fictional company, Calora Services.

MIT licence. Built by Kristof Schockaert.
