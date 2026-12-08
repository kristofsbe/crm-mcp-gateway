using Gateway.Auth;
using Gateway.Crm;
using Gateway.Crm.InMemory;
using Gateway.Crm.SeedData;
using Gateway.Data;
using Gateway.Domain;
using Gateway.PendingActions;
using Gateway.Tools;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// --- CRMs: the in-memory demo CRM, posing as both Dynamics 365 and Salesforce.
var seed = SeedSet.Load();
builder.Services.AddSingleton<ICrmAdapter>(new InMemoryCrm("d365", seed.For("d365")));
builder.Services.AddSingleton<ICrmAdapter>(new InMemoryCrm("sf", seed.For("sf")));
builder.Services.AddSingleton<CrmRouter>();

// --- Storage: pending actions and the audit log.
builder.Services.AddDbContext<GatewayDb>((sp, o) => o.UseSqlServer(
    sp.GetRequiredService<IConfiguration>().GetConnectionString("Gateway")
        ?? throw new InvalidOperationException("ConnectionStrings:Gateway is not set."),
    sql => sql.EnableRetryOnFailure()));

// --- Auth: API keys for MCP clients, a cookie for the approval and audit pages.
const string pickScheme = "McpOrPages";
builder.Services.AddAuthentication(pickScheme)
    .AddPolicyScheme(pickScheme, null, o => o.ForwardDefaultSelector = ctx =>
        ctx.Request.Path.StartsWithSegments("/mcp") ? ApiKeyHandler.SchemeName : CookieAuthenticationDefaults.AuthenticationScheme)
    .AddScheme<ApiKeyOptions, ApiKeyHandler>(ApiKeyHandler.SchemeName, o => config.GetSection("ApiKeys").Bind(o))
    .AddCookie(o =>
    {
        o.LoginPath = "/signin";
        o.AccessDeniedPath = "/denied";
        o.Cookie.Name = "gateway";
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Approver", p => p.RequireRole(Roles.CasesProposeWrite))
    .AddPolicy("AuditReader", p => p.RequireRole(Roles.AuditRead));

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

app.Run();

public partial class Program;
