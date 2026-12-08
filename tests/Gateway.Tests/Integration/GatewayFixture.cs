using System.Net.Http.Headers;
using System.Text.Json;
using Gateway.Crm;
using Gateway.Crm.InMemory;
using Gateway.Data;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Testcontainers.MsSql;

namespace Gateway.Tests.Integration;

/// <summary>The real gateway, a real SQL Server in a container, the in-memory CRM, and the MCP C# client.</summary>
public sealed class GatewayFixture : IAsyncLifetime
{
    // Demo keys come from appsettings.Development.json; "flood" exists so rate-limit tests don't affect others.
    public const string Agent = "demo-agent-lien";
    public const string Lead = "demo-lead-marc";
    public const string Viewer = "demo-viewer-noor";
    public const string Admin = "demo-admin-sara";
    public const string Flood = "test-flood-key";

    private readonly MsSqlContainer _sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-latest").Build();

    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        // Tests always use the in-memory CRM, even in a shell that has sourced ~/.config/ai-demos/.env.
        foreach (var name in SharedEnv.Map.Keys) Environment.SetEnvironmentVariable(name, null);
        await _sql.StartAsync();
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Development");
            b.UseSetting("ConnectionStrings:Gateway", _sql.GetConnectionString());
            b.UseSetting("ApiKeys:Keys:9:Key", Flood);
            b.UseSetting("ApiKeys:Keys:9:UserId", "flood.tester");
            b.UseSetting("ApiKeys:Keys:9:Name", "Flood tester");
            b.UseSetting("ApiKeys:Keys:9:Roles:0", "Cases.Read");
            b.UseSetting("ApiKeys:Keys:9:Roles:1", "Cases.ProposeWrite");
            b.ConfigureServices(s => s.AddSingleton<TimeProvider>(Clock));
        });
        _ = Factory.Server; // start the host
    }

    /// <summary>The same gateway configured for Entra ID (with made-up IDs; nothing calls Entra in these tests).</summary>
    public WebApplicationFactory<Program> EntraFactory() => Factory.WithWebHostBuilder(b =>
    {
        b.UseSetting("AzureAd:Instance", "https://login.microsoftonline.com/");
        b.UseSetting("AzureAd:TenantId", "11111111-1111-1111-1111-111111111111");
        b.UseSetting("AzureAd:ClientId", "22222222-2222-2222-2222-222222222222");
        b.UseSetting("AzureAd:Audience", "api://22222222-2222-2222-2222-222222222222");
        b.UseSetting("AzureAd:ClientSecret", "test-only");
        // Static sign-in metadata, so page tests never call Entra.
        b.ConfigureServices(s => s.PostConfigure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, o =>
        {
            var metadata = new OpenIdConnectConfiguration
            {
                Issuer = "https://login.example/tenant/v2.0",
                AuthorizationEndpoint = "https://login.example/authorize",
                TokenEndpoint = "https://login.example/token",
                EndSessionEndpoint = "https://login.example/logout",
            };
            o.Configuration = metadata;
            o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
        }));
    });

    public async ValueTask DisposeAsync()
    {
        await Factory.DisposeAsync();
        await _sql.DisposeAsync();
    }

    public async Task<McpClient> ClientAsync(string key)
    {
        var http = Factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp },
            http, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    public InMemoryCrm Crm(string prefix) =>
        Factory.Services.GetServices<ICrmAdapter>().OfType<InMemoryCrm>().Single(c => c.Prefix == prefix);

    public async Task<T> WithDbAsync<T>(Func<GatewayDb, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<GatewayDb>());
    }

    public async Task<T> WithServiceAsync<TService, T>(Func<TService, Task<T>> work) where TService : notnull
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }
}

[CollectionDefinition("gateway")]
public sealed class GatewayCollection : ICollectionFixture<GatewayFixture>;

public static class McpTestExtensions
{
    public record ToolResult(JsonElement Json, bool IsError, string Raw)
    {
        public string Error => Json.GetProperty("error").GetString()!;
    }

    public static async Task<ToolResult> CallAsync(this McpClient client, string tool, object args)
    {
        var dict = JsonSerializer.SerializeToElement(args).EnumerateObject()
            .ToDictionary(p => p.Name, p => (object?)p.Value);
        var result = await client.CallToolAsync(tool, dict, cancellationToken: TestContext.Current.CancellationToken);
        var text = ((TextContentBlock)result.Content.Single()).Text;
        return new ToolResult(JsonDocument.Parse(text).RootElement.Clone(), result.IsError == true, text);
    }
}
