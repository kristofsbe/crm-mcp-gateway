using Gateway.Crm;
using Gateway.Crm.Dataverse;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Identity.Client;
using Gateway.Crm.InMemory;
using Gateway.Crm.SeedData;
using Gateway.Crm.Salesforce;
using Microsoft.Identity.Web;
using Microsoft.PowerPlatform.Dataverse.Client;

namespace Gateway;

/// <summary>
/// Which CRMs this gateway talks to. Each CRM is live when configured, otherwise the in-memory
/// demo CRM stands in for it with the seed data, so the gateway always runs without keys.
/// </summary>
public static class CrmSetup
{
    public static void AddCrms(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var seed = SeedSet.Load();

        if (DataverseUrl(config) is { } orgUrl)
        {
            // Connect at startup (as the app), so a failure shows up now and not inside someone's tool call.
            var http = new HttpContextAccessor();
            builder.Services.AddSingleton<IHttpContextAccessor>(http);
            builder.Services.AddSingleton<ICrmAdapter>(new DataverseAdapter(DataverseClient(config, orgUrl, http), orgUrl));
        }
        else
            builder.Services.AddSingleton<ICrmAdapter>(new InMemoryCrm("d365", seed.For("d365")));

        if (SalesforceOptions(config) is { } sf)
            builder.Services.AddSingleton<ICrmAdapter>(new SalesforceAdapter(SalesforceHttp(), sf));
        else
            builder.Services.AddSingleton<ICrmAdapter>(new InMemoryCrm("sf", seed.For("sf")));

        builder.Services.AddSingleton<CrmRouter>();
    }

    /// <summary><c>dotnet Gateway.dll seed|unseed --live d365|sf</c>: loads or removes the seed set in a live CRM.</summary>
    public static async Task<int> RunSeedCommandAsync(string[] args, IConfiguration config)
    {
        var live = args.SkipWhile(a => a != "--live").Skip(1).FirstOrDefault();
        if (live is not ("d365" or "sf"))
        {
            Console.WriteLine("The in-memory CRM loads the seed data at startup. To seed a live CRM: seed|unseed --live d365|sf");
            return live is null ? 0 : 1;
        }

        ICrmSeeder seeder;
        if (live == "d365")
        {
            var orgUrl = DataverseUrl(config) ?? throw new InvalidOperationException("Dataverse:Url is not set.");
            seeder = new DataverseAdapter(DataverseClient(config, orgUrl, http: null), orgUrl);
        }
        else
        {
            seeder = new SalesforceAdapter(SalesforceHttp(),
                SalesforceOptions(config) ?? throw new InvalidOperationException("Salesforce:InstanceUrl is not set."));
        }

        var set = SeedSet.Load().For(live);
        var report = args[0] == "unseed"
            ? await seeder.UnseedAsync(set, CancellationToken.None)
            : await seeder.SeedAsync(set, CancellationToken.None);
        Console.WriteLine($"{args[0]} {live}: {report.Created} created, {report.Updated} updated, {report.Deleted} deleted.");
        return 0;
    }

    private static Uri? DataverseUrl(IConfiguration config) =>
        config["Dataverse:Url"] is { Length: > 0 } url ? new Uri(url) : null;

    /// <summary>
    /// One ServiceClient whose token provider runs per call. Inside a request from an Entra user it
    /// returns an on-behalf-of token, so Dataverse applies that user's security roles. Outside a request
    /// (connecting at startup, seeding) it uses the app registration. API-key callers are refused unless
    /// <c>Dataverse:AllowAppIdentity</c> is true, because the app identity sees more than any one person.
    /// </summary>
    private static ServiceClient DataverseClient(IConfiguration config, Uri orgUrl, IHttpContextAccessor? http)
    {
        var app = ConfidentialClientApplicationBuilder.Create(Required(config, "Dataverse:ClientId"))
            .WithClientSecret(Required(config, "Dataverse:ClientSecret"))
            .WithTenantId(Required(config, "Dataverse:TenantId"))
            .Build();
        var allowApp = config.GetValue("Dataverse:AllowAppIdentity", false);

        async Task<string> AppToken(string scope) => (await app.AcquireTokenForClient([scope + "/.default"]).ExecuteAsync()).AccessToken;

        // The environment-name safety check needs a name before we even connect.
        var expectedEnvironment = Required(config, "Dataverse:EnvironmentName");
        var client = new ServiceClient(orgUrl, async instanceUri =>
        {
            var resource = new Uri(instanceUri).GetLeftPart(UriPartial.Authority);
            var context = http?.HttpContext;
            if (context is null) return await AppToken(resource);

            var entraUser = context.User.HasClaim(c => c.Type is "oid" or "http://schemas.microsoft.com/identity/claims/objectidentifier");
            if (entraUser && context.RequestServices.GetService<ITokenAcquisition>() is { } tokens)
            {
                // MCP calls carry a bearer token (on-behalf-of); the pages use the signed-in session.
                var scheme = context.Request.Path.StartsWithSegments("/mcp")
                    ? JwtBearerDefaults.AuthenticationScheme
                    : OpenIdConnectDefaults.AuthenticationScheme;
                try
                {
                    return await tokens.GetAccessTokenForUserAsync([resource + "/user_impersonation"], authenticationScheme: scheme, user: context.User);
                }
                catch (Exception e) when (e is MicrosoftIdentityWebChallengeUserException or MsalUiRequiredException)
                {
                    throw new SignInRequiredException(e); // e.g. the token cache was lost on restart
                }
                catch (MsalException e)
                {
                    throw new CrmUnavailableException("d365", e);
                }
            }
            if (allowApp) return await AppToken(resource);
            throw new CrmUnavailableException("d365");
        }, useUniqueInstance: true);
        if (!client.IsReady) throw new CrmUnavailableException("d365", client.LastException);
        // Before seeding, before serving, before any write: is this the environment we were told to use?
        DataverseAdapter.RequireEnvironment(client.ConnectedOrgFriendlyName, expectedEnvironment);
        return client;
    }

    private static SalesforceOptions? SalesforceOptions(IConfiguration config)
    {
        if (string.IsNullOrEmpty(config["Salesforce:InstanceUrl"])) return null;
        var options = new SalesforceOptions();
        config.GetSection("Salesforce").Bind(options);
        return options;
    }

    private static HttpClient SalesforceHttp() =>
        new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(15) };

    private static string Required(IConfiguration config, string key) =>
        config[key] is { Length: > 0 } v ? v : throw new InvalidOperationException($"{key} is not set.");
}
