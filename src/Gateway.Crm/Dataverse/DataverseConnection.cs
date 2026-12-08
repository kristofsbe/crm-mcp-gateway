using Microsoft.Identity.Client;
using Microsoft.PowerPlatform.Dataverse.Client;

namespace Gateway.Crm.Dataverse;

/// <summary>Token providers for the <see cref="ServiceClient"/> the Dataverse adapter runs on.</summary>
public static class DataverseConnection
{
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
