# Connecting an AI assistant

The MCP endpoint is `http://localhost:8300/mcp` locally (Streamable HTTP, stateless) or
`https://<app>.azurecontainerapps.io/mcp` in Azure. Two ways to authenticate:

| Mode | How | Who it suits |
|---|---|---|
| **Entra ID** | OAuth 2.1; a 401 points to `/.well-known/oauth-protected-resource/mcp`, which names Entra as authorization server, `api://<client-id>` as resource and `api://<client-id>/Cases.Access` as scope. App roles arrive in the token; Dataverse is then called on behalf of that person. | Clients that sign in with a pre-registered client (Entra has no dynamic client registration) |
| **API key** | `Authorization: Bearer <key>`; each key maps to a user and roles in configuration (Key Vault in Azure) | Any client that can send a header; local demos; evals |

For a local walkthrough without a model, start the [Compose stack and scripted client](../README.md#run-the-same-case-locally).

## Client verification

| Client | API key | Entra |
|---|---|---|
| MCP Inspector CLI | verified 2026-12-08 | n/a |
| Eval harness (MCP C# client) | verified 2026-12-08 | n/a (uses keys) |
| VS Code (GitHub Copilot agent mode) | config below | **verified 2026-12-08** (Copilot Free): find_customer, list_open_cases and propose_note with the user's token; approving wrote the note to Dynamics as that user (on behalf of) |
| Claude Code | verified 2026-12-08 (`--header`, find_customer + list_open_cases) | config below, not yet verified |
| Copilot Studio | not tried | optional |

## VS Code

`.vscode/mcp.json` in any workspace:

```json
{
  "servers": {
    "calora-crm": {
      "type": "http",
      "url": "http://localhost:8300/mcp",
      "headers": { "Authorization": "Bearer ${input:gatewayKey}" }
    }
  },
  "inputs": [{ "id": "gatewayKey", "type": "promptString", "description": "Gateway API key", "password": true }]
}
```

For Entra, drop `headers`: VS Code reads the protected-resource metadata and signs in with Microsoft
(its sign-in client is pre-authorized by `infra/entra.sh`). Two things seen in the verified run:

- Send one chat message first: before the chat session exists, starting the server fails with
  "Cannot start an MCP server before the session runtime has been created".
- `AADSTS9010010` ("the resource parameter … doesn't match the requested scopes") means the metadata names the
  server URL as resource. Entra v2 needs the resource to be the scopes' audience, so the gateway publishes
  `api://<client-id>`.

## Claude Code

```bash
claude mcp add --transport http calora-crm http://localhost:8300/mcp --header "Authorization: Bearer demo-agent-lien"
```

With Entra instead (not yet verified): Entra has no dynamic client registration, so give Claude Code the
pre-registered public client `crm-mcp-gateway-client` (its ID is `GATEWAY_ENTRA_PUBLIC_CLIENT_ID`), whose redirect
URIs include `http://localhost:33418/callback`:

```bash
claude mcp add --transport http --client-id <public client id> --callback-port 33418 calora-crm http://localhost:8300/mcp
```

## Demo keys (local only)

| Key | User | Roles |
|---|---|---|
| `demo-agent-lien` | agent | Cases.Read, Cases.ProposeWrite |
| `demo-lead-marc` | team lead | + Contacts.Unmask, Audit.Read |
| `demo-viewer-noor` | read only | Cases.Read |
| `demo-admin-sara` | admin | Audit.Read |

They exist only in `appsettings.Development.json`, which compose loads. The approval and audit pages accept the
same key on `/signin` in API-key mode, and use Microsoft sign-in in Entra mode.
