using Gateway;
using Gateway.Auth;
using Gateway.Data;
using Gateway.Domain;
using Gateway.PendingActions;
using Gateway.Tools;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;
config.AddSharedEnv(args);

if (args is ["seed" or "unseed", ..])
    return await CrmSetup.RunSeedCommandAsync(args, builder.Configuration);

// --- CRMs: live Dataverse and Salesforce when configured, the in-memory demo CRM otherwise.
builder.AddCrms();

// --- Storage: pending actions and the audit log.
builder.Services.AddDbContext<GatewayDb>((sp, o) => o.UseSqlServer(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Gateway")
        ?? throw new InvalidOperationException("ConnectionStrings:Gateway is not set."),
    sql => sql.EnableRetryOnFailure()));

// --- Auth: Entra ID when configured, per-user API keys as the fallback (see GatewayAuth).
builder.AddGatewayAuth();

// --- MCP: five tools over Streamable HTTP, stateless so it scales to zero.
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<AuditLog>();
builder.Services.AddScoped<ToolRunner>();
builder.Services.AddScoped<PendingActionService>();
builder.Services.AddMcpServer(o => o.ServerInstructions = CaseTools.ServerInstructions)
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<CaseTools>();

// --- Tracing: Application Insights in Azure (locally, logs go to the console).
if (!string.IsNullOrEmpty(config["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    builder.Services.AddOpenTelemetry().UseAzureMonitor();

// Container Apps terminates TLS; trust its forwarded scheme so sign-in redirects use https.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizePage("/Approvals", "Approver");
    o.Conventions.AuthorizePage("/Audit", "AuditReader");
});

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
    await scope.ServiceProvider.GetRequiredService<GatewayDb>().Database.EnsureCreatedAsync();

app.UseForwardedHeaders();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/", () => Results.Redirect("/approvals"));
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapMcp("/mcp").RequireAuthorization();
app.MapRazorPages();

await app.RunAsync();
return 0;

public partial class Program;
