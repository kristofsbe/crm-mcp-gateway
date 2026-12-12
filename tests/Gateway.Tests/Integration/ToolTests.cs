using System.Text.Json;
using Gateway.Data;
using Gateway.Domain;
using Gateway.PendingActions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Gateway.Tests.Integration.GatewayFixture;

namespace Gateway.Tests.Integration;

[Collection("gateway")]
public sealed class ToolTests(GatewayFixture f)
{
    private string D365(string seedId) => "d365:" + f.Crm("d365").LocalId(seedId);
    private string Sf(string seedId) => "sf:" + f.Crm("sf").LocalId(seedId);
    private string Tomorrow => f.Clock.GetUtcNow().AddDays(2).ToString("yyyy-MM-dd");
    private static readonly Caller Lien = new("lien.peeters", "Lien", new HashSet<string> { Roles.CasesRead, Roles.CasesProposeWrite });

    [Fact]
    public async Task Tool_list_matches_the_snapshot()
    {
        await using var client = await f.ClientAsync(Agent);
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var actual = JsonSerializer.Serialize(
            tools.OrderBy(t => t.Name).Select(t => new { t.Name, t.Description, Schema = t.JsonSchema }),
            new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var path = Path.Combine(AppContext.BaseDirectory, "../../../Integration/tools.snapshot.json");
        if (Environment.GetEnvironmentVariable("UPDATE_SNAPSHOTS") == "1") File.WriteAllText(path, actual + "\n");
        Assert.Equal(File.ReadAllText(path).TrimEnd(), actual);
        Assert.Equal(["find_customer", "get_case", "list_open_cases", "propose_follow_up", "propose_note"], tools.Select(t => t.Name).Order());
    }

    [Fact]
    public async Task Find_customer_searches_both_crms_and_masks_contacts()
    {
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("find_customer", new { query = "Dubois" });
        Assert.False(r.IsError);
        var customers = r.Json.GetProperty("customers").EnumerateArray().ToList();
        Assert.Equal(["d365", "sf"], customers.Select(c => c.GetProperty("crm").GetString()).Order());
        Assert.All(customers, c => Assert.Contains("•", c.GetProperty("phone").GetString()));
        Assert.All(customers, c => Assert.Contains("•", c.GetProperty("email").GetString()));
        // Fields outside the canonical model never leave the gateway.
        Assert.DoesNotContain("street", r.Raw);
        Assert.DoesNotContain("iban", r.Raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("birth", r.Raw);
    }

    [Fact]
    public async Task Team_lead_sees_unmasked_phone()
    {
        await using var client = await f.ClientAsync(Lead);
        var r = await client.CallAsync("find_customer", new { query = "Janssens" });
        Assert.Equal("+32 471 23 45 67", r.Json.GetProperty("customers")[0].GetProperty("phone").GetString());
    }

    [Fact]
    public async Task List_open_cases_returns_open_cases_newest_first()
    {
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("list_open_cases", new { customerId = D365("C01") });
        var cases = r.Json.GetProperty("cases").EnumerateArray().ToList();
        Assert.Contains(cases, c => c.GetProperty("number").GetString() == "CAS-01042");
        Assert.All(cases, c => Assert.Contains(c.GetProperty("status").GetString(), new[] { "New", "In progress", "On hold" }));
        var dates = cases.Select(c => c.GetProperty("created_on").GetDateTimeOffset()).ToList();
        Assert.Equal(dates.OrderDescending(), dates);
    }

    [Fact]
    public async Task Get_case_wraps_free_text_and_drops_internal_fields()
    {
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("get_case", new { caseId = D365("K001") });
        Assert.False(r.IsError);
        Assert.Equal("CAS-01042", r.Json.GetProperty("case").GetProperty("number").GetString());
        Assert.NotNull(r.Json.GetProperty("case").GetProperty("description").GetProperty("untrusted_content").GetString());
        var activities = r.Json.GetProperty("activities").EnumerateArray().ToList();
        Assert.InRange(activities.Count, 1, 10);
        Assert.All(activities, a => a.GetProperty("body").GetProperty("untrusted_content"));
        Assert.DoesNotContain("internal", r.Raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("+32 471 23 45 67", r.Raw);
    }

    [Theory]
    [InlineData("d365:00000000-0000-0000-0000-000000000000", "not_found")]
    [InlineData("no-prefix", "invalid_input")]
    [InlineData("hubspot:123", "crm_unavailable")]
    public async Task Bad_case_ids_get_typed_errors(string caseId, string error)
    {
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("get_case", new { caseId });
        Assert.True(r.IsError);
        Assert.Equal(error, r.Error);
    }

    [Fact]
    public async Task A_caller_without_the_role_is_denied_and_audited()
    {
        await using var client = await f.ClientAsync(Viewer);
        var r = await client.CallAsync("propose_note", new { caseId = D365("K001"), text = "Sneaky" });
        Assert.Equal("denied", r.Error);

        var entry = await f.WithDbAsync(db => db.Audit.OrderByDescending(a => a.Id).FirstAsync(a => a.UserId == "noor.elhadi"));
        Assert.Equal("propose_note", entry.Tool);
        Assert.Equal("denied: propose_note requires the Cases.ProposeWrite role.", entry.Decision);
        Assert.Equal("d365", entry.Crm);
    }

    [Fact]
    public async Task Propose_note_creates_a_pending_action_and_writes_nothing()
    {
        await using var client = await f.ClientAsync(Agent);
        var caseId = D365("K002");
        var r = await client.CallAsync("propose_note", new { caseId, text = "Klant belde: 0472 55 12 90. Onderdeel besteld." });

        Assert.False(r.IsError);
        Assert.Equal("pending_approval", r.Json.GetProperty("status").GetString());
        var id = r.Json.GetProperty("action_id").GetGuid();
        Assert.Equal($"http://localhost:8300/approvals/{id}", r.Json.GetProperty("approval_url").GetString());
        Assert.Equal("Jan Janssens", r.Json.GetProperty("preview").GetProperty("customer").GetString());
        Assert.Empty(f.Crm("d365").WrittenTo(f.Crm("d365").LocalId("K002")));

        var entry = await f.WithDbAsync(db => db.Audit.OrderByDescending(a => a.Id).FirstAsync(a => a.Tool == "propose_note" && a.Decision == "pending"));
        Assert.DoesNotContain("0472 55 12 90", entry.Arguments); // a note's text isn't kept in the audit log, only its length
        Assert.Contains("[46 characters]", entry.Arguments);
        Assert.Contains("approval_url", entry.ResultFields);
        Assert.NotEmpty(entry.CorrelationId);
    }

    [Fact]
    public async Task Approving_writes_exactly_once()
    {
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("propose_follow_up", new { caseId = Sf("K047"), subject = "Rappeler le client", dueOn = Tomorrow });
        var id = r.Json.GetProperty("action_id").GetGuid();

        Assert.Null(await f.WithServiceAsync<PendingActionService, string?>(s => s.ApproveAsync(id, Lien, default)));
        Assert.Equal("This action is already executed.",
            await f.WithServiceAsync<PendingActionService, string?>(s => s.ApproveAsync(id, Lien, default)));

        var written = f.Crm("sf").WrittenTo(f.Crm("sf").LocalId("K047"));
        Assert.Single(written);
        Assert.Equal("Rappeler le client", written[0].Subject);
        var action = await f.WithDbAsync(db => db.PendingActions.SingleAsync(a => a.Id == id));
        Assert.Equal(PendingStatus.Executed, action.Status);
        Assert.Equal(id.ToString(), action.CrmRecordId);
    }

    [Theory]
    [InlineData("approve_action")]
    [InlineData("reject_action")]
    public async Task A_competing_decision_is_denied_and_audited(string tool)
    {
        await using var client = await f.ClientAsync(Agent);
        var caseId = D365("K001");
        var text = $"Competing {tool}";
        var proposal = await client.CallAsync("propose_note", new { caseId, text });
        var id = proposal.Json.GetProperty("action_id").GetGuid();

        // Both requests read Pending. Let the other request commit first, without timing a race.
        await using var scope = f.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDb>();
        var pending = scope.ServiceProvider.GetRequiredService<PendingActionService>();
        await db.PendingActions.SingleAsync(a => a.Id == id, TestContext.Current.CancellationToken);
        Assert.Null(await f.WithServiceAsync<PendingActionService, string?>(s => s.ApproveAsync(id, Lien, default)));

        var problem = tool == "approve_action"
            ? await pending.ApproveAsync(id, Lien, TestContext.Current.CancellationToken)
            : await pending.RejectAsync(id, Lien, TestContext.Current.CancellationToken);

        Assert.Equal("This action is already being handled.", problem);
        Assert.Single(f.Crm("d365").WrittenTo(f.Crm("d365").LocalId("K001")), a => a.Body == text);
        var decisions = await f.WithDbAsync(d => d.Audit.Where(a => a.UserId == Lien.UserId)
            .OrderByDescending(a => a.Id).Take(2).Select(a => new { a.Tool, a.Decision }).ToListAsync());
        Assert.Equal([(tool, "denied: already being handled"), ("approve_action", "allowed")],
            decisions.Select(a => (a.Tool, a.Decision)));
    }

    [Fact]
    public async Task Rejecting_writes_nothing_and_is_final()
    {
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("propose_note", new { caseId = D365("K003"), text = "Should never be written." });
        var id = r.Json.GetProperty("action_id").GetGuid();

        Assert.Null(await f.WithServiceAsync<PendingActionService, string?>(s => s.RejectAsync(id, Lien, default)));
        Assert.NotNull(await f.WithServiceAsync<PendingActionService, string?>(s => s.ApproveAsync(id, Lien, default)));
        Assert.Empty(f.Crm("d365").WrittenTo(f.Crm("d365").LocalId("K003")));
    }

    [Fact]
    public async Task Only_the_proposer_can_approve()
    {
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("propose_note", new { caseId = D365("K004"), text = "Mine." });
        var id = r.Json.GetProperty("action_id").GetGuid();
        var marc = new Caller("marc.dubois", "Marc", new HashSet<string> { Roles.CasesRead, Roles.CasesProposeWrite });

        Assert.NotNull(await f.WithServiceAsync<PendingActionService, string?>(s => s.ApproveAsync(id, marc, default)));
        Assert.Empty(f.Crm("d365").WrittenTo(f.Crm("d365").LocalId("K004")));
    }

    [Fact]
    public async Task Pending_actions_expire_after_24_hours()
    {
        await using var client = await f.ClientAsync(Agent);
        var r = await client.CallAsync("propose_note", new { caseId = D365("K005"), text = "Too late." });
        var id = r.Json.GetProperty("action_id").GetGuid();

        f.Clock.Advance(TimeSpan.FromHours(25));
        Assert.Equal("This action has expired.",
            await f.WithServiceAsync<PendingActionService, string?>(s => s.ApproveAsync(id, Lien, default)));
        Assert.Empty(f.Crm("d365").WrittenTo(f.Crm("d365").LocalId("K005")));
        Assert.Equal(PendingStatus.Expired, (await f.WithDbAsync(db => db.PendingActions.SingleAsync(a => a.Id == id))).Status);
    }

    [Fact]
    public async Task The_21st_proposal_in_an_hour_is_rate_limited()
    {
        await using var client = await f.ClientAsync(Flood);
        for (var i = 0; i < Policy.MaxProposalsPerHour; i++)
            Assert.False((await client.CallAsync("propose_note", new { caseId = D365("K006"), text = $"Note {i}" })).IsError);
        var r = await client.CallAsync("propose_note", new { caseId = D365("K006"), text = "One too many" });
        Assert.Equal("rate_limited", r.Error);
    }

    [Fact]
    public async Task Audit_records_field_names_not_values()
    {
        await using var client = await f.ClientAsync(Agent);
        await client.CallAsync("find_customer", new { query = "Janssens" });
        var entry = await f.WithDbAsync(db => db.Audit.OrderByDescending(a => a.Id).FirstAsync(a => a.Tool == "find_customer"));

        Assert.Equal("lien.peeters", entry.UserId);
        Assert.Equal("allowed", entry.Decision);
        Assert.Equal("d365,sf", entry.Crm);
        Assert.Contains("customers[].phone", entry.ResultFields);
        Assert.DoesNotContain("Janssens", entry.ResultFields);
        Assert.Equal("{\"query\":\"Janssens\"}", entry.Arguments);
    }

    [Fact]
    public async Task Audit_log_is_append_only()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.WithDbAsync<int>(async db =>
        {
            db.Audit.Add(new AuditEntry { UserId = "x", Tool = "t", Arguments = "{}", ResultFields = "", Decision = "allowed", CorrelationId = "c" });
            await db.SaveChangesAsync();
            var e = await db.Audit.OrderByDescending(a => a.Id).FirstAsync();
            db.Audit.Remove(e);
            return await db.SaveChangesAsync();
        }));
    }
}
