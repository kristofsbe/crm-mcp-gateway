namespace Gateway;

/// <summary>
/// The Calora demos share one <c>~/.config/ai-demos/.env</c> with fixed variable names. This maps them
/// onto the gateway's configuration keys, so <c>set -a; . ~/.config/ai-demos/.env</c> is all it takes.
/// The gateway's own Entra app is <c>GATEWAY_*</c>; <c>DATAVERSE_CLIENT_ID/_SECRET</c> belong to another
/// app (<c>ai-demos-crm</c>) and are deliberately not read.
/// </summary>
public static class SharedEnv
{
    public static readonly IReadOnlyDictionary<string, string[]> Map = new Dictionary<string, string[]>
    {
        ["SALESFORCE_INSTANCE_URL"] = ["Salesforce:InstanceUrl"],
        ["SALESFORCE_CLIENT_ID"] = ["Salesforce:ClientId"],
        ["SALESFORCE_CLIENT_SECRET"] = ["Salesforce:ClientSecret"],
        ["DATAVERSE_URL"] = ["Dataverse:Url"],
        ["DATAVERSE_ENV_NAME"] = ["Dataverse:EnvironmentName"],
        ["DATAVERSE_TENANT_ID"] = ["Dataverse:TenantId"],
        // The gateway's own registration (infra/entra.sh) is both the API MCP clients sign in to and
        // the identity that calls Dataverse (on behalf of the user, or as itself for seeding).
        ["GATEWAY_ENTRA_TENANT_ID"] = ["AzureAd:TenantId"],
        ["GATEWAY_ENTRA_CLIENT_ID"] = ["AzureAd:ClientId", "Dataverse:ClientId"],
        ["GATEWAY_ENTRA_CLIENT_SECRET"] = ["AzureAd:ClientSecret", "Dataverse:ClientSecret"],
    };

    public static void AddSharedEnv(this IConfigurationBuilder config, Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        var values = new Dictionary<string, string?>();
        foreach (var (name, keys) in Map)
            if (read(name) is { Length: > 0 } value)
                foreach (var key in keys) values[key] = value;
        if (values.ContainsKey("AzureAd:ClientId"))
        {
            values.TryAdd("AzureAd:Instance", "https://login.microsoftonline.com/");
            values.TryAdd("AzureAd:Audience", values["AzureAd:ClientId"]); // v2 tokens carry the client id as aud
        }
        config.AddInMemoryCollection(values);
    }
}
