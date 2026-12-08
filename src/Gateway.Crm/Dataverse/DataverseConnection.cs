using Microsoft.Identity.Client;
using Microsoft.PowerPlatform.Dataverse.Client;

namespace Gateway.Crm.Dataverse;

/// <summary>Builds the <see cref="ServiceClient"/> the adapter runs on. The host supplies the token provider.</summary>
public static class DataverseConnection
{
    /// <param name="orgUrl">The environment URL, for example <c>https://contoso.crm4.dynamics.com</c>.</param>
    /// <param name="getToken">Receives the instance URI and returns an access token for it (on-behalf-of at runtime).</param>
    public static ServiceClient Create(Uri orgUrl, Func<string, Task<string>> getToken) =>
        new(orgUrl, getToken, useUniqueInstance: true);

    /// <summary>An app-only token provider for seeding. MSAL keeps the token in the app's in-memory cache.</summary>
    public static Func<string, Task<string>> ClientCredentialsTokenProvider(string tenantId, string clientId, string clientSecret)
    {
        var app = ConfidentialClientApplicationBuilder.Create(clientId)
            .WithClientSecret(clientSecret)
            .WithTenantId(tenantId)
            .Build();
        return async instanceUri =>
        {
            var scope = new Uri(instanceUri).GetLeftPart(UriPartial.Authority) + "/.default";
            var result = await app.AcquireTokenForClient([scope]).ExecuteAsync();
            return result.AccessToken;
        };
    }
}
