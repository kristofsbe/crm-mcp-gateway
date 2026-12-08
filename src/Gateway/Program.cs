using Gateway;
using Gateway.Auth;
using Gateway.Data;
using Gateway.Domain;
using Gateway.PendingActions;
using Gateway.Tools;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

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

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizePage("/Approvals", "Approver");
    o.Conventions.AuthorizePage("/Audit", "AuditReader");
});

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
    await scope.ServiceProvider.GetRequiredService<GatewayDb>().Database.EnsureCreatedAsync();

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapMcp("/mcp").RequireAuthorization();
app.MapRazorPages();

await app.RunAsync();
return 0;

public partial class Program;
