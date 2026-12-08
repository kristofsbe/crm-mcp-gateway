using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using static Gateway.Tests.Integration.GatewayFixture;

namespace Gateway.Tests.Integration;

/// <summary>The approval and audit pages, driven over HTTP like a browser (cookies, antiforgery, redirects).</summary>
[Collection("gateway")]
public sealed partial class PageTests(GatewayFixture f)
{
    private async Task<HttpClient> SignInAsync(string key)
    {
        var browser = f.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var form = await browser.GetStringAsync("/signin", TestContext.Current.CancellationToken);
        var res = await browser.PostAsync("/signin", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["key"] = key,
            ["__RequestVerificationToken"] = Token(form),
        }), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
        return browser;
    }

    private static string Token(string html) => TokenPattern().Match(html).Groups[1].Value;

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    [Fact]
    public async Task Approve_on_the_page_writes_once_and_a_second_click_is_a_no_op()
    {
        await using var mcp = await f.ClientAsync(Agent);
        var caseId = "d365:" + f.Crm("d365").LocalId("K001");
        var proposal = await mcp.CallAsync("propose_note", new { caseId, text = "Ventilatormotor besteld, levering donderdag." });
        var id = proposal.Json.GetProperty("action_id").GetGuid();

        var browser = await SignInAsync(Agent);
        var page = await browser.GetStringAsync($"/approvals/{id}", TestContext.Current.CancellationToken);
        Assert.Contains("CAS-01042", page);
        Assert.Contains("Ventilatormotor besteld, levering donderdag.", page);
        Assert.Contains("Approve and write", page);

        async Task<string> Approve()
        {
            var res = await browser.PostAsync($"/approvals/{id}?handler=Approve", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["actionId"] = id.ToString(),
                ["__RequestVerificationToken"] = Token(page),
            }), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            return await browser.GetStringAsync(res.Headers.Location!, TestContext.Current.CancellationToken);
        }

        Assert.Contains("Approved and written to the CRM.", await Approve());
        Assert.Contains("This action is already executed.", await Approve());
        Assert.Single(f.Crm("d365").WrittenTo(f.Crm("d365").LocalId("K001")), a => a.Body == "Ventilatormotor besteld, levering donderdag.");
    }

    [Fact]
    public async Task Api_key_mode_signs_out_locally_and_shows_only_the_key_form()
    {
        var browser = await SignInAsync(Agent);
        var page = await browser.GetStringAsync("/approvals", TestContext.Current.CancellationToken);
        var res = await browser.PostAsync("/signout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = Token(page),
        }), TestContext.Current.CancellationToken);
        Assert.Equal("/signin", res.Headers.Location!.ToString());
        var signin = await browser.GetStringAsync("/signin", TestContext.Current.CancellationToken);
        Assert.DoesNotContain("Sign in with Microsoft", signin);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.GetAsync("/approvals", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Pages_need_a_sign_in()
    {
        var anonymous = f.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var res = await anonymous.GetAsync("/approvals", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
        Assert.StartsWith("/signin", res.Headers.Location!.PathAndQuery);
    }

    [Fact]
    public async Task Audit_page_needs_audit_read_and_highlights_denied_calls()
    {
        var agent = await SignInAsync(Agent);
        var denied = await agent.GetAsync("/audit", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.StartsWith("/denied", denied.Headers.Location!.PathAndQuery);

        await using var viewer = await f.ClientAsync(Viewer);
        await viewer.CallAsync("propose_note", new { caseId = "d365:" + f.Crm("d365").LocalId("K001"), text = "no" });

        var admin = await SignInAsync(Admin);
        var html = await admin.GetStringAsync("/audit?denied=true", TestContext.Current.CancellationToken);
        Assert.Contains("class=\"denied\"", html);
        Assert.Contains("noor.elhadi", html);
    }
}
