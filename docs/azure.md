# Running the gateway on Azure

`azd up` deploys the gateway from `infra/main.bicep` into one resource group in Sweden Central; `azd down --purge` deletes all of it. It is sized for a demo, not for production.

## What gets created, and what it costs

| Resource | SKU | Cost per day, idle |
| --- | --- | --- |
| Container App (+ Consumption environment) | 0.25 vCPU / 0.5 GiB, scales 0–1 | €0 within the monthly free grant |
| Container Registry | Basic | ≈ €0.15, the only fixed cost |
| Azure SQL database `gateway` | free offer, GP serverless Gen5 2 vCores, pauses at the free limit | €0 |
| Key Vault | Standard, RBAC | ≈ €0 (per operation) |
| Log Analytics + Application Insights | PerGB2018, 0.1 GB/day cap | €0 within the 5 GB/month free tier |
| Azure OpenAI, `gpt-5.4-mini` | S0, Data Zone Standard (EU), 10K TPM | €0 idle; pay per token, cents per eval run |

So about €0.15–0.20 a day while it exists (the managed identity and the budget are free). A €10 monthly budget on the resource group emails you at 80% and 100% when `BUDGET_EMAIL` is set.

## Commands

```bash
az login                                   # a browser sign-in; some tenants block device-code login
azd config set auth.useAzCliAuth true      # azd reuses the az sign-in
# azd reads the shared names below from the environment (values may contain spaces, so don't `source` the file)
while IFS='=' read -r k v; do export "$k=$v"; done < <(grep -E '^[A-Z_]+=' ~/.config/ai-demos/.env)
azd env new crm-mcp-gateway
azd env set AZURE_LOCATION swedencentral
azd env set BUDGET_EMAIL you@example.com
azd env set DEMO_API_KEY "$(uuidgen)"   # optional: setting it provisions the demo key (all roles), also next to Entra
azd up        # asks for a subscription and a resource group (create a new one)
```

Optional values, read from the shared `.env` (names in [`.env.example`](../.env.example)); leave them
out and the gateway runs with API keys and the in-memory CRM:
`GATEWAY_ENTRA_TENANT_ID`, `GATEWAY_ENTRA_CLIENT_ID`, `GATEWAY_ENTRA_CLIENT_SECRET` (from `infra/entra.sh`),
`DATAVERSE_URL`, `DATAVERSE_ENV_NAME`, `DATAVERSE_TENANT_ID`, `SALESFORCE_INSTANCE_URL`,
`SALESFORCE_CLIENT_ID`, `SALESFORCE_CLIENT_SECRET`. Secrets go to Key Vault, never into the app's settings.

The image is built in the registry (ACR Tasks), so local Docker isn't needed. `azd up` prints `GATEWAY_URL`. The demo team lead (`demo.lead`, all four roles) signs in with the API key from Key Vault; azd gives you read access to the secrets:
```bash
az login --use-device-code   # the az CLI signs in separately from azd
az keyvault secret show --vault-name "$(azd env get-value KEY_VAULT_NAME)" -n demo-api-key --query value -o tsv
```

For the eval harness, `AZURE_OPENAI_ENDPOINT` comes from `azd env get-value AZURE_OPENAI_ENDPOINT`, and the key from `az cognitiveservices account keys list -g <resource-group> -n <openai-account> --query key1 -o tsv`. Model: `azure:gpt-5.4-mini`. When you use Entra, add `<GATEWAY_URL>/signin-oidc` as a redirect URI of the API app, or create the registrations with `./infra/entra.sh <GATEWAY_URL>`.

Delete everything, including the soft-deleted Key Vault and OpenAI account: `azd down --purge`.

## Data residency

Every resource is in Sweden Central. The model deployment is Data Zone Standard, so prompts and completions are processed only within the EU Data Zone; Global Standard could process them in any Azure region. Logs stay in the Sweden Central workspace.

## What production would add

- Private networking: a VNet-integrated environment, private endpoints for SQL, Key Vault, the registry and OpenAI, public access off.
- Front Door with WAF in front of the ingress, and a custom domain.
- Multi-region: a second region with a failover group for SQL, at least two replicas, a paid SQL tier with an SLA.
- EF Core migrations run as a deployment step instead of `EnsureCreated` at startup.
- A distributed token cache (Redis or SQL) for the on-behalf-of tokens, and a shared Data Protection key ring, so sign-ins survive restarts and scale-out.

## Deployed on 2026-12-09

Sweden Central, everything in one resource group, `gpt-5.4-mini` Data Zone Standard (EU). Verified:
- API key: `find_customer`, `list_open_cases`, `get_case` against live Salesforce; a note proposed, approved on the
  page and written. Dynamics is refused to API-key callers, as designed (it needs a signed-in person).
- Entra: the pages redirect to Microsoft sign-in with an https redirect URI (forwarded headers work); `/mcp` answers
  401 with the protected-resource metadata. SQL connects with the managed identity, secrets come from Key Vault.
- Cold start after scale-to-zero, with the free SQL database auto-paused: about 2 minutes for the first request.
  Later requests take milliseconds.
- The €10 budget resource was left out (`BUDGET_EMAIL` unset); spend is watched by a separate cost guard.
