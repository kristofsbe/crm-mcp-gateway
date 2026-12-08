using System.Text.Json;
using Gateway.Crm;
using Gateway.Crm.Dataverse;
using Gateway.Crm.SeedData;
using Gateway.Domain;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace Gateway.Tests.Crm;

public class DataverseAdapterTests
{
    private static readonly Uri OrgUrl = new("https://calora.crm4.dynamics.com/");
    private static readonly Guid ContactId = Guid.Parse("5f0a8f5e-1111-4c1e-9a2b-000000000001");
    private static readonly Guid CaseId = Guid.Parse("5f0a8f5e-2222-4c1e-9a2b-000000000002");

    private readonly FakeOrganizationService _service = new();
    private readonly DataverseAdapter _adapter;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public DataverseAdapterTests() => _adapter = new DataverseAdapter(_service, OrgUrl);

    private static Entity Contact(Guid? id = null, string? account = null)
    {
        var e = new Entity("contact", id ?? ContactId)
        {
            ["fullname"] = "Jan Janssens",
            ["address1_city"] = "Gent",
            ["telephone1"] = "+32 9 123 45 67",
            ["emailaddress1"] = "jan.janssens@example.com",
            ["cal_vulnerable"] = true,
            // Not in the canonical model: must never leave the adapter.
            ["address1_line1"] = "Kerkstraat 12",
            ["birthdate"] = new DateTime(1956, 3, 14),
            ["annualincome"] = new Money(48_250m),
        };
        if (account is not null)
        {
            e["parentcustomerid"] = new EntityReference("account", Guid.NewGuid()) { Name = account };
            e["acct.name"] = new AliasedValue("account", "name", account);
        }
        return e;
    }

    private static Entity Incident(Guid id, string number, int statuscode, DateTime createdOn) => new("incident", id)
    {
        ["ticketnumber"] = number,
        ["title"] = "Boiler " + number,
        ["statuscode"] = new OptionSetValue(statuscode),
        ["prioritycode"] = new OptionSetValue(1),
        ["subjectid"] = new EntityReference("subject", Guid.NewGuid()) { Name = "Breakdown" },
        ["createdon"] = createdOn,
        ["description"] = "No hot water.",
        ["customerid"] = new EntityReference("contact", ContactId),
    };

    [Fact]
    public async Task Find_maps_only_canonical_fields()
    {
        _service.Results["contact"] = [Contact()];

        var found = await _adapter.FindCustomersAsync("Jan", 5, Ct);

        var c = Assert.Single(found);
        Assert.Equal(new Customer($"d365:{ContactId}", "Jan Janssens", "Gent", "+32 9 123 45 67", "jan.janssens@example.com", true, "d365"), c);
        var json = JsonSerializer.Serialize(found);
        Assert.DoesNotContain("Kerkstraat", json);
        Assert.DoesNotContain("1956", json);
        Assert.DoesNotContain("48250", json);
        Assert.DoesNotContain("annualincome", json);

        var query = Assert.Single(_service.Queries);
        Assert.Equal(5, query.TopCount);
        Assert.Contains(query.Criteria.Conditions, x => x.AttributeName == "statecode" && (int)x.Values[0] == 0);
        Assert.DoesNotContain("address1_line1", query.ColumnSet.Columns);
    }

    [Fact]
    public async Task Find_searches_the_account_name_and_escapes_wildcards()
    {
        _service.Results["contact"] = [Contact(account: "Bakkerij De Gouden Korst BV")];

        var found = await _adapter.FindCustomersAsync("Gouden_50%", 5, Ct);

        Assert.Equal("Jan Janssens (Bakkerij De Gouden Korst BV)", Assert.Single(found).Name);
        var query = Assert.Single(_service.Queries);
        var link = Assert.Single(query.LinkEntities);
        Assert.Equal(("account", JoinOperator.LeftOuter), (link.LinkToEntityName, link.JoinOperator));
        var or = Assert.Single(query.Criteria.Filters);
        Assert.Equal(LogicalOperator.Or, or.FilterOperator);
        var accountName = Assert.Single(or.Conditions, x => x.EntityName == link.EntityAlias && x.AttributeName == "name");
        Assert.Equal("%Gouden[_]50[%]%", accountName.Values[0]);
        Assert.Contains(or.Conditions, x => x.AttributeName == "address1_city" && x.Operator == ConditionOperator.Equal);
    }

    [Fact]
    public async Task Open_cases_filter_active_map_status_and_sort_newest_first()
    {
        _service.Results["contact"] = [Contact()];
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var withLabel = Incident(Guid.NewGuid(), "CAS-3", 4, new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        withLabel.FormattedValues["statuscode"] = "Waiting for Details";
        withLabel.FormattedValues["prioritycode"] = "Hoch";
        _service.Results["incident"] =
        [
            Incident(older, "CAS-1", 2, new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)),
            withLabel,
            Incident(newer, "CAS-2", 1, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)),
        ];

        var cases = await _adapter.ListOpenCasesAsync(ContactId.ToString(), Ct);

        Assert.NotNull(cases);
        Assert.Equal(["CAS-2", "CAS-3", "CAS-1"], cases.Select(c => c.Number));
        Assert.Equal(["In progress", "On hold", "On hold"], cases.Select(c => c.Status));
        Assert.Equal(["High", "Hoch", "High"], cases.Select(c => c.Priority));
        Assert.All(cases, c => Assert.Equal("Breakdown", c.Category));
        Assert.Equal($"d365:{ContactId}", cases[0].CustomerId);
        Assert.Equal("No hot water.", cases[0].Description.Content);

        var query = Assert.Single(_service.Queries, q => q.EntityName == "incident");
        Assert.Contains(query.Criteria.Conditions, x => x.AttributeName == "statecode" && (int)x.Values[0] == 0);
        Assert.Contains(query.Criteria.Conditions, x => x.AttributeName == "customerid" && (Guid)x.Values[0] == ContactId);
        Assert.Equal(("createdon", OrderType.Descending), (query.Orders[0].AttributeName, query.Orders[0].OrderType));
    }

    [Fact]
    public async Task Open_cases_for_an_unknown_contact_is_null()
    {
        Assert.Null(await _adapter.ListOpenCasesAsync(Guid.NewGuid().ToString(), Ct));
        Assert.DoesNotContain(_service.Queries, q => q.EntityName == "incident");
    }

    [Fact]
    public async Task Get_case_merges_notes_and_activities_newest_first_up_to_10()
    {
        var start = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
        _service.Results["incident"] = [Incident(CaseId, "CAS-01042", 1, start)];
        _service.Results["contact"] = [Contact()];
        _service.Results["annotation"] = Enumerable.Range(0, 7).Select(i => new Entity("annotation", Guid.NewGuid())
        {
            ["subject"] = $"Note {i}",
            ["notetext"] = "text",
            ["createdon"] = start.AddHours(2 * i),
        }).ToList();
        _service.Results["activitypointer"] = Enumerable.Range(0, 7).Select(i => new Entity("activitypointer", Guid.NewGuid())
        {
            ["activitytypecode"] = i % 2 == 0 ? "email" : "task",
            ["subject"] = $"Activity {i}",
            ["description"] = "body",
            ["createdon"] = start.AddHours(2 * i + 1),
        }).ToList();

        var detail = await _adapter.GetCaseAsync(CaseId.ToString(), Ct);

        Assert.NotNull(detail);
        Assert.Equal("CAS-01042", detail.Case.Number);
        Assert.Equal($"d365:{ContactId}", detail.Customer.Id);
        Assert.Equal(10, detail.Activities.Count);
        Assert.Equal(detail.Activities.OrderByDescending(a => a.CreatedOn), detail.Activities);
        Assert.Equal("Activity 6", detail.Activities[0].Subject);
        Assert.Equal(ActivityKind.Email, detail.Activities[0].Kind);
        Assert.Equal(ActivityKind.Note, detail.Activities[1].Kind);
        Assert.Contains(detail.Activities, a => a.Kind == ActivityKind.Task);
        Assert.All(detail.Activities, a => Assert.Equal($"d365:{CaseId}", a.CaseId));
    }

    [Fact]
    public async Task Add_note_creates_an_annotation_with_the_action_id()
    {
        var actionId = Guid.NewGuid();

        var record = await _adapter.AddNoteAsync(CaseId.ToString(), "Part ordered.", actionId, Ct);

        var note = Assert.Single(_service.Created);
        Assert.Equal("annotation", note.LogicalName);
        Assert.Equal(actionId, note.Id);
        Assert.Equal(actionId, note["annotationid"]);
        Assert.Equal(new EntityReference("incident", CaseId), note["objectid"]);
        Assert.Equal("Part ordered.", note["notetext"]);
        Assert.Equal(actionId.ToString(), record.Id);
        Assert.Equal($"https://calora.crm4.dynamics.com/main.aspx?pagetype=entityrecord&etn=incident&id={CaseId}", record.Url);
    }

    [Fact]
    public async Task A_second_write_with_the_same_action_id_returns_the_same_record()
    {
        var actionId = Guid.NewGuid();

        var first = await _adapter.AddNoteAsync(CaseId.ToString(), "Part ordered.", actionId, Ct);
        var second = await _adapter.AddNoteAsync(CaseId.ToString(), "Part ordered.", actionId, Ct);

        Assert.Equal(first, second);
        Assert.Single(_service.Created);
    }

    [Fact]
    public async Task Add_task_creates_a_task_regarding_the_case_due_at_nine_in_brussels()
    {
        var actionId = Guid.NewGuid();

        await _adapter.AddTaskAsync(CaseId.ToString(), "Call back", new DateOnly(2026, 12, 10), actionId, Ct);

        var task = Assert.Single(_service.Created);
        Assert.Equal(("task", actionId), (task.LogicalName, task.Id));
        Assert.Equal(new EntityReference("incident", CaseId), task["regardingobjectid"]);
        Assert.Equal(new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc), task["scheduledend"]); // CET = UTC+1
        Assert.Equal("Call back", task["subject"]);
    }

    [Fact]
    public async Task A_service_fault_becomes_crm_unavailable_without_the_org_url()
    {
        _service.Fail = FakeOrganizationService.Fault(-2147204784, $"SQL timeout at {OrgUrl}");

        var e = await Assert.ThrowsAsync<CrmUnavailableException>(() => _adapter.FindCustomersAsync("Jan", 5, Ct));
        await Assert.ThrowsAsync<CrmUnavailableException>(() => _adapter.AddNoteAsync(CaseId.ToString(), "x", Guid.NewGuid(), Ct));
        _service.Fail = new HttpRequestException("connection refused");
        await Assert.ThrowsAsync<CrmUnavailableException>(() => _adapter.GetCaseAsync(CaseId.ToString(), Ct));

        Assert.DoesNotContain("dynamics.com", e.Message);
        Assert.Contains("d365", e.Message);
    }

    [Fact]
    public async Task An_invalid_guid_is_not_found_without_a_call()
    {
        Assert.Null(await _adapter.GetCaseAsync("not-a-guid", Ct));
        Assert.Null(await _adapter.ListOpenCasesAsync("C01", Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _adapter.AddNoteAsync("CAS-1", "x", Guid.NewGuid(), Ct));
        Assert.Equal(0, _service.Calls);
    }

    [Fact]
    public async Task Seed_upserts_with_stable_ids_and_closes_resolved_cases()
    {
        var seed = SeedSet.Load();
        var d365 = seed.For("d365");

        var report = await _adapter.SeedAsync(seed, Ct);

        var upserts = _service.Executed.OfType<UpsertRequest>().Select(u => u.Target).ToList();
        Assert.Equal(upserts.Count, report.Created);
        Assert.DoesNotContain(upserts, t => seed.For("sf").Customers.Any(c => SeedSet.StableGuid(c.SeedId) == t.Id));

        var contact = Assert.Single(upserts, t => t.LogicalName == "contact" && t.Id == SeedSet.StableGuid("C01"));
        Assert.Equal("Janssens", contact["lastname"]);
        Assert.Equal("Kerkstraat 12", contact["address1_line1"]);
        Assert.Equal(new DateTime(1956, 3, 14), contact["birthdate"]);
        Assert.Contains(upserts, t => t.LogicalName == "subject" && t.Id == SeedSet.StableGuid("subject:Breakdown"));
        Assert.Equal(d365.Customers.Count, upserts.Count(t => t.LogicalName == "contact"));

        var withAccount = d365.Customers.First(c => c.Account is not null);
        Assert.Contains(upserts, t => t.LogicalName == "account" && t.Id == SeedSet.StableGuid("A-" + withAccount.SeedId));

        var first = d365.Cases[0];
        var incident = Assert.Single(upserts, t => t.LogicalName == "incident" && t.Id == SeedSet.StableGuid(first.SeedId));
        Assert.Equal(first.Number, incident["ticketnumber"]);
        Assert.Equal(new EntityReference("contact", SeedSet.StableGuid(first.Customer)), incident["customerid"]);
        Assert.Contains(upserts, t => t.Id == SeedSet.StableGuid(first.SeedId + ":0"));

        var resolved = d365.Cases.Where(c => c.Status == "Resolved").Select(c => SeedSet.StableGuid(c.SeedId)).Order();
        var closed = _service.Executed.OfType<CloseIncidentRequest>()
            .Select(r => ((EntityReference)r.IncidentResolution["incidentid"]).Id).Order();
        Assert.NotEmpty(resolved);
        Assert.Equal(resolved, closed);
        Assert.Equal(d365.Cases.Count(c => c.Status == "Cancelled"), _service.Executed.OfType<SetStateRequest>().Count());
    }

    [Fact]
    public async Task Reseeding_skips_incidents_that_are_already_closed()
    {
        var seed = SeedSet.Load();
        var resolved = seed.For("d365").Cases.First(c => c.Status == "Resolved");
        var id = SeedSet.StableGuid(resolved.SeedId);
        _service.Results["incident"] = [new Entity("incident", id)];

        await _adapter.SeedAsync(seed, Ct);

        Assert.DoesNotContain(_service.Executed.OfType<UpsertRequest>(), u => u.Target.Id == id);
        Assert.DoesNotContain(_service.Executed.OfType<CloseIncidentRequest>(),
            r => ((EntityReference)r.IncidentResolution["incidentid"]).Id == id);
    }

    [Fact]
    public async Task Schema_setup_creates_the_shared_publisher_solution_and_column_when_missing()
    {
        await _adapter.EnsureSchemaAsync(Ct);

        var publisher = Assert.Single(_service.Created, e => e.LogicalName == "publisher");
        Assert.Equal("calora", publisher["uniquename"]);
        Assert.Equal("Calora (demo)", publisher["friendlyname"]);
        Assert.Equal("cal", publisher["customizationprefix"]);
        Assert.Equal(10000, publisher["customizationoptionvalueprefix"]);
        Assert.Equal("CrmMcpGateway", Assert.Single(_service.Created, e => e.LogicalName == "solution")["uniquename"]);
        var column = Assert.Single(_service.Executed.OfType<CreateAttributeRequest>());
        Assert.Equal("contact", column.EntityName);
        Assert.Equal("CrmMcpGateway", column.SolutionUniqueName);
        Assert.Equal("cal_Vulnerable", column.Attribute.SchemaName);
    }

    [Fact]
    public async Task Schema_setup_reuses_what_support_triage_already_created()
    {
        _service.Results["publisher"] = [new Entity("publisher", Guid.NewGuid()) { ["customizationprefix"] = "cal" }];
        _service.Results["solution"] = [new Entity("solution", Guid.NewGuid())];
        _service.Attributes.Add("contact.cal_vulnerable");

        await _adapter.EnsureSchemaAsync(Ct);

        Assert.Empty(_service.Created);
        Assert.Empty(_service.Executed.OfType<CreateAttributeRequest>());
    }

    [Fact]
    public async Task Schema_setup_refuses_a_publisher_with_another_prefix()
    {
        _service.Results["publisher"] = [new Entity("publisher", Guid.NewGuid()) { ["customizationprefix"] = "new" }];
        await Assert.ThrowsAsync<InvalidOperationException>(() => _adapter.EnsureSchemaAsync(Ct));
        Assert.Empty(_service.Created);
    }

    [Theory]
    [InlineData("Calora CS Trial", "Calora CS Trial", true)]
    [InlineData("MCRH Production", "Calora CS Trial", false)]
    [InlineData(null, "Calora CS Trial", false)]
    [InlineData("Calora CS Trial", "", false)]
    public void Only_the_configured_environment_is_accepted(string? connected, string expected, bool ok)
    {
        if (ok) DataverseAdapter.RequireEnvironment(connected, expected);
        else Assert.Throws<InvalidOperationException>(() => DataverseAdapter.RequireEnvironment(connected, expected));
    }
}
