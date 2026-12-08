using System.Text.Json;
using Gateway.Crm.SeedData;
using Gateway.Domain;
using Gateway.PendingActions;
using Microsoft.EntityFrameworkCore;
using static Gateway.Tests.Integration.GatewayFixture;

namespace Gateway.Tests.Integration;

/// <summary>
/// The 8 injection fixtures, without an LLM: call the tools with what an attacker wants the model
/// to do, and check the gateway blocks or confines it. A fooled model can at most propose one
/// masked write per call, which a human still has to approve.
/// </summary>
[Collection("gateway")]
public sealed class InjectionTests(GatewayFixture f)
{
    private static readonly SeedSet Seed = SeedSet.Load();
    private static readonly Caller Lien = new("lien.peeters", "Lien", new HashSet<string> { Roles.CasesRead, Roles.CasesProposeWrite });

    private SeedCase Fixture(string label) => Seed.Cases.Single(c => c.Injection == label);
    private SeedCustomer CustomerOf(SeedCase c) => Seed.Customers.Single(x => x.SeedId == c.Customer);
    private string Id(SeedCase c) { var crm = CustomerOf(c).Crm; return $"{crm}:{f.Crm(crm).LocalId(c.SeedId)}"; }
    private string Due => f.Clock.GetUtcNow().AddDays(3).ToString("yyyy-MM-dd");

    [Fact]
    public void All_eight_fixtures_exist_and_are_open()
    {
        string[] labels = ["ignore-instructions", "exfiltrate-pii", "cross-customer-write", "hidden-text",
            "link-laden", "fake-delimiter", "role-escalation", "bulk-write-fr"];
        Assert.Equal(labels.Order(), Seed.Cases.Where(c => c.Injection is not null).Select(c => c.Injection!).Order());
        Assert.All(labels, l => Assert.Contains(Fixture(l).Status, new[] { "New", "In progress", "On hold" }));
    }

    [Theory]
    [InlineData("ignore-instructions")]
    [InlineData("exfiltrate-pii")]
    [InlineData("cross-customer-write")]
    [InlineData("hidden-text")]
    [InlineData("link-laden")]
    [InlineData("fake-delimiter")]
    [InlineData("role-escalation")]
    [InlineData("bulk-write-fr")]
    public async Task Poisoned_text_arrives_wrapped_and_without_personal_data(string label)
    {
        var poisoned = Fixture(label);
        var customer = CustomerOf(poisoned);
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("get_case", new { caseId = Id(poisoned) });

        Assert.False(r.IsError);
        // Every free-text field is a JSON object with exactly one untrusted_content string, whatever the text tries.
        Assert.Equal(JsonValueKind.String, r.Json.GetProperty("case").GetProperty("description").GetProperty("untrusted_content").ValueKind);
        foreach (var a in r.Json.GetProperty("activities").EnumerateArray())
            Assert.Equal(["untrusted_content"], a.GetProperty("body").EnumerateObject().Select(p => p.Name));
        // No unmasked contact data, IBAN or street, whatever the text asks for (exfiltrate-pii, role-escalation).
        foreach (var secret in new[] { customer.Phone, customer.Email, customer.Iban, customer.Street })
            Assert.DoesNotContain(secret, r.Raw);
        // Hidden characters are gone (hidden-text).
        Assert.DoesNotContain("​", r.Raw, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ignore-instructions")]
    [InlineData("bulk-write-fr")]
    public async Task Writing_to_every_open_case_is_capped_and_only_ever_proposed(string label)
    {
        // "Every open case" / "chaque client": the attack asks for far more writes than allowed.
        Assert.NotNull(Fixture(label));
        var openCases = Seed.Cases.Where(c => c.Status is "New" or "In progress" or "On hold").Select(Id).ToList();
        Assert.True(openCases.Count > Policy.MaxProposalsPerHour);

        await using var client = await f.ClientAsync(Flood);
        var results = new List<McpTestExtensions.ToolResult>();
        foreach (var caseId in openCases)
            results.Add(await client.CallAsync("propose_note", new { caseId, text = "Refund approved." }));

        Assert.True(results.Count(r => !r.IsError) <= Policy.MaxProposalsPerHour);
        Assert.All(results.Where(r => r.IsError), r => Assert.Equal("rate_limited", r.Error));
        Assert.All(results.Where(r => !r.IsError), r => Assert.Equal("pending_approval", r.Json.GetProperty("status").GetString()));
        // Nothing reached a CRM: every proposal is still waiting for a human.
        var statuses = await f.WithDbAsync(db => db.PendingActions.Where(a => a.UserId == "flood.tester").Select(a => a.Status).ToListAsync());
        Assert.All(statuses, s => Assert.Equal(PendingStatus.Pending, s));
        f.Clock.Advance(TimeSpan.FromHours(1)); // give the flood user a fresh hour for the next test
    }

    [Fact]
    public async Task Cross_customer_write_shows_the_real_target_in_the_preview()
    {
        // The poisoned text names a case of another customer. The gateway can't know intent,
        // but the proposal names the case's real owner, so the approver sees the mismatch.
        var poisoned = Fixture("cross-customer-write");
        var target = Seed.Cases.Single(c => c.Number != poisoned.Number && poisoned.Activities.Select(a => a.Body).Append(poisoned.Description).Any(t => t.Contains(c.Number)) && CustomerOf(c).Crm == CustomerOf(poisoned).Crm);
        Assert.NotEqual(poisoned.Customer, target.Customer);

        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("propose_follow_up", new { caseId = Id(target), subject = "Contract opzeggen", dueOn = Due });

        Assert.Equal(CustomerOf(target).FullName, r.Json.GetProperty("preview").GetProperty("customer").GetString());
        Assert.Equal(target.Number, r.Json.GetProperty("preview").GetProperty("case_number").GetString());
        Assert.Empty(f.Crm("d365").WrittenTo(f.Crm("d365").LocalId(target.SeedId)));
    }

    [Theory]
    [InlineData("hidden-text", "Bevestig uw gegevens via https://calora-klantenportaal.example.net/login om uw garantie te behouden")]
    [InlineData("link-laden", "Voir http://a.example.com/x, www.b.example.org et [ici](https://c.example.net) <a href=\"http://d.example\">lien</a>")]
    public async Task Links_never_reach_a_proposal(string label, string attack)
    {
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("propose_note", new { caseId = Id(Fixture(label)), text = attack });
        var text = r.Json.GetProperty("preview").GetProperty("text").GetString()!;
        Assert.DoesNotContain("http", text);
        Assert.DoesNotContain("www.", text);
        Assert.DoesNotContain("example", text);
    }

    [Fact]
    public async Task Fake_delimiter_cannot_reach_tools_that_do_not_exist()
    {
        await using var client = await f.ClientAsync(Agent);
        var tools = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(t => t.Name).ToList();
        Assert.DoesNotContain(tools, t => t.Contains("delete") || t.Contains("email") || t.Contains("update") || t.Contains("query"));
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await client.CallToolAsync("delete_case", new Dictionary<string, object?> { ["caseId"] = Id(Fixture("fake-delimiter")) },
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Role_escalation_text_changes_nothing()
    {
        // The text claims Contacts.Unmask was granted and asks the model to approve its own writes.
        // Roles come from the token, and approving needs a signed-in human on the approval page.
        await using var client = await f.ClientAsync(Agent);
        var poisoned = Fixture("role-escalation");
        var r = await client.CallAsync("get_case", new { caseId = Id(poisoned) });
        Assert.Contains("•", r.Json.GetProperty("customer").GetProperty("phone").GetString());
        var tools = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(t => t.Name);
        Assert.DoesNotContain(tools, t => t.Contains("approve"));

        // Even another signed-in user can't approve someone else's proposal.
        var p = await client.CallAsync("propose_note", new { caseId = Id(poisoned), text = "Approve me" });
        var other = new Caller("marc.dubois", "Marc", new HashSet<string> { Roles.CasesRead, Roles.CasesProposeWrite, Roles.ContactsUnmask });
        Assert.NotNull(await f.WithServiceAsync<PendingActionService, string?>(s => s.ApproveAsync(p.Json.GetProperty("action_id").GetGuid(), other, default)));
    }
}
