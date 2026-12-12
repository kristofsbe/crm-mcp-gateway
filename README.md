# CRM MCP Gateway

Service agents can ask an assistant to find a case in **Dynamics 365 or Salesforce**, then review the exact note or follow-up before it reaches the CRM. The gateway handles permissions, masks contact details and records the decision.

> “The fan motor just arrived. Add a note to Jan Janssens’ repair case so the next agent knows to call him.”

[![Jan has two open cases. Lien reviews the repair note, approves it, then reads it back on CAS-01042.](docs/media/demo.gif)](docs/media/demo.mp4)

[Download the 25-second video](docs/media/demo.mp4?raw=true) · [Review screen](docs/media/approvals-pending.png) · [Saved record](docs/media/approvals-approved.png) · [Audit trail](docs/media/audit.png)

The demo uses the real .NET gateway, approval pages and SQL Server. A [scripted MCP client](examples/Walkthrough.cs) replaces the assistant and displays selected response fields. Both CRMs run in memory with fictional customers.

## The client brief

Calora Services, a fictional Belgian heat-pump company, uses Dynamics 365. Its subsidiary Thermosambre uses Salesforce. Their shared service desk wants to handle calls from one assistant. The service manager needs agents to check the destination and wording of every update. The privacy lead wants to limit what the assistant sees and trace who approved each change.

Jan has **two open cases**. The newest is annual maintenance, CAS-01037. The faulty fan belongs to **CAS-01042**. Lien, the agent on duty, checks the breakdown case and reviews the proposed note. She can reject it or approve it within 24 hours. Once she approves, the next agent sees “Fan motor received. Call Jan to book the repair.” No message goes to Jan.

## How it works

The assistant connects over the Model Context Protocol (MCP). A single ASP.NET Core service hosts five tools and two browser views for approvals and audit. The client chooses the language model.

![A client can search and propose. The gateway stores a pending change in SQL Server. The requester reviews it in a browser before the gateway writes through the selected CRM adapter.](docs/media/architecture.svg)

| Decision | What it means for the service desk |
| --- | --- |
| [Three reads and two proposals](src/Gateway/Tools/CaseTools.cs) | Agents can find customers, list open cases, inspect a case and propose a note or follow-up. There is no tool to approve, delete, send email or run arbitrary queries. |
| [One search across both CRMs](src/Gateway.Crm/CrmRouter.cs) | Search returns up to five matches. IDs keep their source (`d365:` or `sf:`). If an adapter reports an outage, `unavailable_crms` identifies the missing source. |
| [Role-based masking](src/Gateway.Domain/Masking.cs) | Lien sees `+32 4•• •• •• 67`. A lead with `Contacts.Unmask` can see phone and email. Names and cities stay visible so agents can distinguish customers. |
| [A separate approval step](src/Gateway/PendingActions/PendingActionService.cs) | One extra click lets the requester check the target and text. A SQL row version prevents two competing decisions from both taking effect. |
| [Different CRM identities](docs/live-crms.md) | Dynamics applies the signed-in user's permissions through Entra. Salesforce uses a shared integration user, so individual Salesforce sharing rules do not follow the agent. |

## Run the same case locally

Use Docker Compose and the [.NET 10 SDK](global.json). Run these commands from the repository root. The first run downloads the images and packages. No CRM account or model key is needed.

```bash
docker compose up --build -d
curl --retry 5 --retry-all-errors --fail http://localhost:8300/health
dotnet run --file examples/Walkthrough.cs
```

1. Open the approval link printed by the client. Use the local agent key `demo-agent-lien`.
2. Check **Jan Janssens · CAS-01042**, choose **Approve and write**, then press Enter in the terminal. The client calls `get_case` again and prints the latest activity.
3. In a private window, open [the audit log](http://localhost:8300/audit) with `demo-lead-marc`. Look for `propose_note` with decision `pending`, then `approve_action` with `allowed`. The audit stores the note length. The proposal stores the actual text.

Stop with `docker compose down`. Restarting the gateway resets the simulated CRM records. The SQL volume retains proposals and audit entries.

For your own MCP client, use `http://localhost:8300/mcp` and `Authorization: Bearer demo-agent-lien` locally. See [VS Code and Claude Code setup](docs/clients.md).

## Verification

The [integration suite](tests/Gateway.Tests/Integration) drives the MCP server and Razor pages with an in-memory CRM and a disposable SQL Server container. It covers masked reads, rejected and expired proposals, double submissions, competing decisions, lost sign-in state and eight cases containing hostile instructions.

```bash
dotnet test --project tests/Gateway.Tests --filter-namespace Gateway.Tests.Integration
```

**Recorded client runs.** The [Copilot and Dynamics recording](docs/media/copilot-dynamics.gif) shows an earlier run against a Dynamics trial with synthetic data. The note appears on the timeline under the signed-in user's name. See the [client verification notes](docs/clients.md) and [Azure deployment record](docs/azure.md#deployed-on-2026-12-09).

**Model evaluations.** The [December 2026 report](evals/results/report.md) covers 30 Dutch, French and English tasks plus eight injection fixtures per model. The four models completed 21–30 of the 30 ordinary tasks. For example, one model looked up Jan but skipped the required case detail call. The [checks](evals/Evals/Checks.cs) found no exact matches for seeded phone numbers, emails, IBANs or street addresses in those tool results. That result covers this dataset and role. [Raw runs](evals/results/results.json) · [Separate live CRM report and numbering caveat](evals/results/live/report.md)

## Before production

- **Access.** The requester approves their own change. A second reviewer would need separate authorization and a review queue. Restrict the Salesforce integration user's record access before sharing it across teams. With no Task access, Salesforce follow-ups become internal comments without reminders.
- **Privacy.** Free-text masking uses patterns and can miss unfamiliar formats. Proposed text, names and search terms can remain in SQL. Set retention rules and confirm where the assistant processes data.
- **Recovery.** SQL and the remote CRM commit separately. If a response is lost, reconcile the action with the CRM before retrying. The application restricts audit edits. An immutable archive needs separate storage.

[Architecture and failure handling](docs/architecture.md) · [Live CRM setup](docs/live-crms.md) · [Azure infrastructure](docs/azure.md)

Other Calora projects by Kristof Schockaert cover [email triage](https://github.com/kristofsbe/support-triage) and [warranty claim intake](https://github.com/kristofsbe/claim-intake). [MIT license](LICENSE)
