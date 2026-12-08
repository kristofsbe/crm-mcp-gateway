using Gateway.Domain;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Identity.Web;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Authentication;

namespace Gateway.Auth;

/// <summary>
/// Two ways in, chosen per request:
/// <list type="bullet">
/// <item>Entra ID (when <c>AzureAd:ClientId</c> is set): MCP clients send an Entra access token,
/// people sign in to the pages with OpenID Connect. App roles arrive in the <c>roles</c> claim.</item>
/// <item>API keys (always available): for MCP clients that can't do Entra OAuth, and for local
/// demos, where the pages use a cookie sign-in with the same key.</item>
/// </list>
/// </summary>
public static class GatewayAuth
{
    private const string PickScheme = "McpOrPages";

    public static bool EntraEnabled(IConfiguration config) => !string.IsNullOrEmpty(config["AzureAd:ClientId"]);

    public static void AddGatewayAuth(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var entra = EntraEnabled(config);

        var auth = builder.Services.AddAuthentication(o =>
        {
            o.DefaultScheme = PickScheme;
            o.DefaultChallengeScheme = PickScheme;
        });

        auth.AddPolicyScheme(PickScheme, null, o => o.ForwardDefaultSelector = ctx =>
        {
            if (!ctx.Request.Path.StartsWithSegments("/mcp")) return CookieAuthenticationDefaults.AuthenticationScheme;
            var header = ctx.Request.Headers.Authorization.ToString();
            if (!entra) return ApiKeyHandler.SchemeName;
            if (header.Length == 0) return McpAuthenticationDefaults.AuthenticationScheme; // 401 + resource metadata
            return header.Count(c => c == '.') == 2 ? JwtBearerDefaults.AuthenticationScheme : ApiKeyHandler.SchemeName;
        });
        auth.AddScheme<ApiKeyOptions, ApiKeyHandler>(ApiKeyHandler.SchemeName, o => config.GetSection("ApiKeys").Bind(o));

        if (entra)
        {
            // MCP clients: Entra access tokens for this API. Tokens are kept to call Dataverse on behalf of the user.
            auth.AddMicrosoftIdentityWebApi(config.GetSection("AzureAd"), JwtBearerDefaults.AuthenticationScheme)
                .EnableTokenAcquisitionToCallDownstreamApi()
                .AddInMemoryTokenCaches();
            // People on the approval and audit pages: OpenID Connect sign-in, then a cookie. Sign-in already
            // asks for Dataverse access, because approving writes to Dataverse as that person.
            string[] pageScopes = config["Dataverse:Url"] is { Length: > 0 } dataverse
                ? [new Uri(dataverse).GetLeftPart(UriPartial.Authority) + "/user_impersonation"]
                : [];
            auth.AddMicrosoftIdentityWebApp(config.GetSection("AzureAd"),
                    OpenIdConnectDefaults.AuthenticationScheme, CookieAuthenticationDefaults.AuthenticationScheme)
                .EnableTokenAcquisitionToCallDownstreamApi(pageScopes)
                .AddInMemoryTokenCaches();
            builder.Services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
            {
                o.ForwardChallenge = OpenIdConnectDefaults.AuthenticationScheme;
                o.AccessDeniedPath = "/denied";
            });
            // A 401 on /mcp points the client to the protected-resource metadata (RFC 9728),
            // which names Entra as the authorization server.
            auth.AddMcp(o =>
            {
                var tenant = config["AzureAd:TenantId"];
                o.ResourceMetadata = new ProtectedResourceMetadata
                {
                    // Entra v2 rejects a resource parameter (RFC 8707) that differs from the scopes' audience
                    // (AADSTS9010010), so name the app ID URI rather than this server's URL.
                    Resource = $"api://{config["AzureAd:ClientId"]}",
                    AuthorizationServers = { $"https://login.microsoftonline.com/{tenant}/v2.0" },
                    ScopesSupported = { $"api://{config["AzureAd:ClientId"]}/Cases.Access" },
                    ResourceName = "Calora CRM gateway",
                };
            });
        }
        else
        {
            auth.AddCookie(o =>
            {
                o.LoginPath = "/signin";
                o.AccessDeniedPath = "/denied";
                o.Cookie.Name = "gateway";
                o.ExpireTimeSpan = TimeSpan.FromHours(8);
            });
        }

        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("Approver", p => p.RequireRole(Roles.CasesProposeWrite))
            .AddPolicy("AuditReader", p => p.RequireRole(Roles.AuditRead));
    }
}
