using Gateway.Auth;
using Gateway.Crm;
using Gateway.Crm.Dataverse;
using Gateway.Crm.InMemory;
using Gateway.Crm.SeedData;
using Gateway.Crm.Salesforce;
using Microsoft.Identity.Web;
using Microsoft.PowerPlatform.Dataverse.Client;

namespace Gateway;

/// <summary>
/// Which CRMs this gateway talks to. Each CRM is live when configured, otherwise the in-memory
/// demo CRM stands in for it with the seed data, so the gateway always runs without keys (NF1).
/// </summary>
public static class CrmSetup
{
    public static void AddCrms(this WebApplicationBuilder builder)
    {
        var config = builder.Configuration;
        var seed = SeedSet.Load();

        if (DataverseUrl(config) is { } orgUrl)
            builder.Services.AddSingleton<ICrmAdapter>(sp => new DataverseAdapter(DataverseClient(config, orgUrl, sp), orgUrl));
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
            seeder = new DataverseAdapter(DataverseClient(config, orgUrl, services: null), orgUrl);
        }
        else
        {
            seeder = new SalesforceAdapter(SalesforceHttp(),
                SalesforceOptions(config) ?? throw new InvalidOperationException("Salesforce:LoginUrl is not set."));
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
    /// One ServiceClient whose token provider runs per request. Inside a request from an Entra user it
    /// returns an on-behalf-of token, so Dataverse applies that user's security roles (BR4). Outside a
    /// request (connecting at startup, seeding) it uses the app registration. API-key callers only get
    /// the app identity when <c>Dataverse:AllowAppIdentity</c> is true; otherwise they are refused.
    /// </summary>
    private static ServiceClient DataverseClient(IConfiguration config, Uri orgUrl, IServiceProvider? services)
    {
        var app = DataverseConnection.ClientCredentialsTokenProvider(
            Required(config, "Dataverse:TenantId"), Required(config, "Dataverse:ClientId"), Required(config, "Dataverse:ClientSecret"));
        var allowApp = config.GetValue("Dataverse:AllowAppIdentity", !GatewayAuth.EntraEnabled(config));

        return new ServiceClient(orgUrl, async instanceUri =>
        {
            var http = services?.GetService<IHttpContextAccessor>()?.HttpContext;
            if (http is null) return await app(instanceUri);
            var entraUser = http.User.HasClaim(c => c.Type is "oid" or "http://schemas.microsoft.com/identity/claims/objectidentifier");
            if (entraUser
                && http.RequestServices.GetService<ITokenAcquisition>() is { } tokens)
            {
                var scope = new Uri(instanceUri).GetLeftPart(UriPartial.Authority) + "/user_impersonation";
                return await tokens.GetAccessTokenForUserAsync([scope], user: http.User);
            }
            if (allowApp) return await app(instanceUri);
            throw new CrmUnavailableException("d365");
        }, useUniqueInstance: true);
    }

    private static SalesforceOptions? SalesforceOptions(IConfiguration config)
    {
        if (string.IsNullOrEmpty(config["Salesforce:LoginUrl"])) return null;
        var options = new SalesforceOptions();
        config.GetSection("Salesforce").Bind(options);
        return options;
    }

    private static HttpClient SalesforceHttp() =>
        new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromSeconds(15) };

    private static string Required(IConfiguration config, string key) =>
        config[key] is { Length: > 0 } v ? v : throw new InvalidOperationException($"{key} is not set.");
}
