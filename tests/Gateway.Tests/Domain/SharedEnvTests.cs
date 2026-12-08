using Microsoft.Extensions.Configuration;

namespace Gateway.Tests.Domain;

public class SharedEnvTests
{
    private static IConfiguration Build(Dictionary<string, string> env)
    {
        var builder = new ConfigurationBuilder();
        builder.AddSharedEnv(name => env.GetValueOrDefault(name));
        return builder.Build();
    }

    [Fact]
    public void Shared_names_map_to_the_gateway_keys()
    {
        var config = Build(new()
        {
            ["SALESFORCE_INSTANCE_URL"] = "https://x.my.salesforce.com",
            ["DATAVERSE_URL"] = "https://org.crm4.dynamics.com",
            ["DATAVERSE_ENV_NAME"] = "Trial",
            ["DATAVERSE_TENANT_ID"] = "tenant",
            ["GATEWAY_ENTRA_CLIENT_ID"] = "gateway-app",
            ["GATEWAY_ENTRA_CLIENT_SECRET"] = "gateway-secret",
        });
        Assert.Equal("https://x.my.salesforce.com", config["Salesforce:InstanceUrl"]);
        Assert.Equal("Trial", config["Dataverse:EnvironmentName"]);
        Assert.Equal("gateway-app", config["Dataverse:ClientId"]);
        Assert.Equal("gateway-app", config["AzureAd:ClientId"]);
        Assert.Equal("gateway-app", config["AzureAd:Audience"]);
        Assert.Equal("gateway-secret", config["Dataverse:ClientSecret"]);
    }

    [Fact]
    public void The_shared_ai_demos_crm_app_is_never_used()
    {
        // DATAVERSE_CLIENT_ID/_SECRET belong to support-triage and claim-intake's app, not to the gateway.
        var config = Build(new() { ["DATAVERSE_CLIENT_ID"] = "other-app", ["DATAVERSE_CLIENT_SECRET"] = "other-secret" });
        Assert.Null(config["Dataverse:ClientId"]);
        Assert.Null(config["Dataverse:ClientSecret"]);
        Assert.Null(config["AzureAd:ClientId"]);
    }
}
