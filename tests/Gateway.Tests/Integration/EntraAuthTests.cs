using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using static Gateway.Tests.Integration.GatewayFixture;

namespace Gateway.Tests.Integration;

/// <summary>Entra mode without a tenant: what an MCP client sees before it has a token.</summary>
[Collection("gateway")]
public sealed class EntraAuthTests(GatewayFixture f)
{
    [Fact]
    public async Task A_401_points_to_protected_resource_metadata_naming_entra()
    {
        await using var factory = f.EntraFactory();
        var http = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;

        var res = await http.PostAsync("/mcp", new StringContent("{}", MediaTypeHeaderValue.Parse("application/json")), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        var challenge = res.Headers.WwwAuthenticate.ToString();
        Assert.Contains("resource_metadata=", challenge);

        var metadataUrl = challenge.Split("resource_metadata=\"")[1].Split('"')[0];
        var metadata = JsonDocument.Parse(await http.GetStringAsync(new Uri(metadataUrl).PathAndQuery, ct)).RootElement;
        Assert.Equal("https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0",
            metadata.GetProperty("authorization_servers")[0].GetString());
        Assert.Equal("api://22222222-2222-2222-2222-222222222222/Cases.Access",
            metadata.GetProperty("scopes_supported")[0].GetString());
        // The resource must be the scopes' audience, not this server's URL, or Entra v2 refuses the
        // token request (AADSTS9010010).
        Assert.Equal("api://22222222-2222-2222-2222-222222222222", metadata.GetProperty("resource").GetString());
    }

    [Fact]
    public async Task Api_keys_still_work_next_to_entra()
    {
        await using var factory = f.EntraFactory();
        var http = factory.CreateClient();
        var ct = TestContext.Current.CancellationToken;
        var req = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", MediaTypeHeaderValue.Parse("application/json")),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Agent);
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        var res = await http.SendAsync(req, ct);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("find_customer", await res.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task An_invalid_jwt_is_rejected()
    {
        await using var factory = f.EntraFactory();
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "aaa.bbb.ccc");
        var res = await http.PostAsync("/mcp", new StringContent("{}", MediaTypeHeaderValue.Parse("application/json")), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }
}
