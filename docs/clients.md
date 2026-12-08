# Connecting an AI assistant

The MCP endpoint is `http://localhost:8300/mcp` locally (Streamable HTTP, stateless) or
`https://<app>.azurecontainerapps.io/mcp` in Azure. Two ways to authenticate:

| Mode | How | Who it suits |
|---|---|---|
| **Entra ID** | OAuth 2.1; a 401 points to `/.well-known/oauth-protected-resource/mcp`, which names Entra as authorization server and `api://<client-id>/Cases.Access` as scope. App roles arrive in the token. | Clients that sign in with a pre-registered client (Entra has no dynamic client registration) |
| **API key** | `Authorization: Bearer <key>`; each key maps to a user and roles in configuration (Key Vault in Azure) | Any client that can send a header; local demos; evals |

Status per client (update the dates when verified):

| Client | API key | Entra |
|---|---|---|
| MCP Inspector CLI | verified 2026-12-08 | n/a |
| Eval harness (MCP C# client) | verified 2026-12-08 | n/a (uses keys) |
| VS Code (GitHub Copilot agent mode) | config below, not yet verified | needs the app registration; VS Code's Microsoft sign-in client is pre-authorized by `infra/entra.sh` |
| Claude Code | verified 2026-12-08 (`--header`, find_customer + list_open_cases) | needs the app registration and the `crm-mcp-gateway-client` public client |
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

For Entra, drop `headers`: VS Code reads the protected-resource metadata and signs in with Microsoft.

## Claude Code

```bash
claude mcp add --transport http calora-crm http://localhost:8300/mcp --header "Authorization: Bearer demo-agent-lien"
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
