using System.Text.Json;
using System.Web;
using Gateway.Crm;
using Gateway.Crm.Salesforce;
using Gateway.Crm.SeedData;
using Gateway.Domain;
using Microsoft.Extensions.Time.Testing;
using WireMock;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace Gateway.Tests.Crm;

public sealed class SalesforceAdapterTests : IDisposable
{
    private const string Data = "/services/data/v68.0";
    private const string ContactId = "003Hn00000AbCdEIAV";
    private const string CaseId = "500Hn00000XyZ12IAB";
    private const string Secret = "s3cr3t-value";

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero));
    private readonly HttpClient _http = new();
    private readonly SalesforceAdapter _sf;
    private int _tokens;

    public SalesforceAdapterTests()
    {
        _sf = new SalesforceAdapter(_http, new SalesforceOptions
        {
            InstanceUrl = _server.Url!,
            ClientId = "client-id",
            ClientSecret = Secret,
        }, _clock);
        _server.Given(Request.Create().WithPath("/services/oauth2/token").UsingPost())
            .RespondWith(Response.Create().WithHeader("Content-Type", "application/json").WithBody(_ =>
                $$"""{"access_token":"tok{{++_tokens}}","instance_url":"{{_server.Url}}","id":"https://login.salesforce.com/id/00D/005","token_type":"Bearer","issued_at":"1765184400000","signature":"x"}"""));
        Objects("Account", "Contact", "Case", "CaseComment", "Task", "EmailMessage");
    }

    // The global describe: which objects the integration user can use. A later call overrides an earlier one.
    private int _describePriority = 100;
    private void Objects(params string[] names) =>
        _server.Given(Request.Create().WithPath(Data + "/sobjects").UsingGet()).AtPriority(_describePriority--)
            .RespondWith(Response.Create().WithHeader("Content-Type", "application/json")
                .WithBody($$"""{"encoding":"UTF-8","maxBatchSize":200,"sobjects":[{{string.Join(",", names.Select(n => $$"""{"name":"{{n}}"}"""))}}]}"""));

    public void Dispose()
    {
        _server.Dispose();
        _http.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Answers SOQL queries by the first fragment the query contains; anything else gets no records.
    private void Queries(params (string Fragment, string Json)[] answers) =>
        _server.Given(Request.Create().WithPath(Data + "/query").UsingGet())
            .RespondWith(Response.Create().WithHeader("Content-Type", "application/json").WithBody(req =>
                answers.FirstOrDefault(a => Q(req).Contains(a.Fragment, StringComparison.Ordinal)).Json ?? Records()));

    private static string Records(params string[] records) =>
        $$"""{"totalSize":{{records.Length}},"done":true,"records":[{{string.Join(",", records)}}]}""";

    private static string Q(IRequestMessage req) => HttpUtility.ParseQueryString(req.RawQuery ?? "")["q"] ?? "";

    private IEnumerable<IRequestMessage> Logged => _server.LogEntries.Select(e => e.RequestMessage!);

    private IEnumerable<IRequestMessage> Requests(string pathStart) =>
        Logged.Where(r => r.Path.StartsWith(pathStart, StringComparison.Ordinal));

    private IEnumerable<string> Queried() => Requests(Data + "/query").Select(Q);

    private static string Contact(string id = ContactId, string? account = "Boulangerie Lambert SRL") => $$"""
        {"attributes":{"type":"Contact","url":"{{Data}}/sobjects/Contact/{{id}}"},
         "Id":"{{id}}","Name":"Michel Lambert",
         "Account":{{(account is null ? "null" : $$"""{"attributes":{"type":"Account"},"Name":"{{account}}"}""")}},
         "MailingCity":"Charleroi","Phone":"+32 71 31 48 72","MobilePhone":null,"Email":"michel@example.com",
         "Vulnerable__c":true,"MailingStreet":"Boulevard Tirou 112","Birthdate":"1969-04-04"}
        """;

    private static string CaseRecord(string id, string status, string priority, string created) => $$"""
        {"attributes":{"type":"Case","url":"{{Data}}/sobjects/Case/{{id}}"},
         "Id":"{{id}}","CaseNumber":"00001010","Subject":"Code erreur P4","Status":"{{status}}","Priority":"{{priority}}",
         "Type":"Breakdown","CreatedDate":"{{created}}","Description":"Arrêt en fin de nuit.","ContactId":"{{ContactId}}",
         "Internal_Cost__c":410.0}
        """;

    private static string ActivityRecord(string type, string textField, string subject, string created) => $$"""
        {"attributes":{"type":"{{type}}"},"Id":"00THn00000Act01IAA","Subject":"{{subject}}",
         "{{textField}}":"Body of {{subject}}","CreatedDate":"{{created}}"}
        """;

    [Fact]
    public async Task Token_is_requested_with_client_credentials_once_and_cached()
    {
        Queries();
        await _sf.FindCustomersAsync("Lambert", 5, Ct);
        await _sf.FindCustomersAsync("Dubois", 5, Ct);

        var token = Assert.Single(Requests("/services/oauth2/token"));
        var form = HttpUtility.ParseQueryString(token.Body!);
        Assert.Equal("client_credentials", form["grant_type"]);
        Assert.Equal("client-id", form["client_id"]);
        Assert.Equal(Secret, form["client_secret"]);
        Assert.All(Requests(Data), r => Assert.Equal("Bearer tok1", r.Headers!["Authorization"].Single()));
    }

    [Fact]
    public async Task Old_token_is_renewed()
    {
        Queries();
        await _sf.FindCustomersAsync("Lambert", 5, Ct);
        _clock.Advance(TimeSpan.FromHours(1));
        await _sf.FindCustomersAsync("Lambert", 5, Ct);

        Assert.Equal(2, Requests("/services/oauth2/token").Count());
    }

    [Fact]
    public async Task Unauthorized_renews_the_token_and_retries_once()
    {
        _server.Given(Request.Create().WithPath(Data + "/query").WithHeader("Authorization", "Bearer tok1").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(401).WithBody("""[{"message":"Session expired or invalid","errorCode":"INVALID_SESSION_ID"}]"""));
        _server.Given(Request.Create().WithPath(Data + "/query").WithHeader("Authorization", "Bearer tok2").UsingGet())
            .RespondWith(Response.Create().WithHeader("Content-Type", "application/json").WithBody(Records(Contact())));

        var found = await _sf.FindCustomersAsync("Lambert", 5, Ct);

        Assert.Single(found);
        Assert.Equal(2, Requests("/services/oauth2/token").Count());
        Assert.Equal(2, Requests(Data).Count());
    }

    [Fact]
    public async Task Find_maps_only_canonical_fields()
    {
        Queries(("FROM Contact", Records(Contact(), Contact("003Hn00000ZzZzZIAV", account: null))));

        var found = await _sf.FindCustomersAsync("  Lambert ", 5, Ct);

        Assert.Equal(new Customer($"sf:{ContactId}", "Michel Lambert (Boulangerie Lambert SRL)", "Charleroi",
            "+32 71 31 48 72", "michel@example.com", true, "sf"), found[0]);
        Assert.Equal("Michel Lambert", found[1].Name);
        var json = JsonSerializer.Serialize(found);
        Assert.DoesNotContain("Tirou", json);
        Assert.DoesNotContain("1969", json);
        Assert.DoesNotContain("attributes", json);
        var soql = Assert.Single(Queried());
        Assert.Equal("SELECT Id, Name, Account.Name, MailingCity, Phone, MobilePhone, Email, Vulnerable__c FROM Contact "
            + "WHERE Name LIKE '%Lambert%' OR Account.Name LIKE '%Lambert%' OR MailingCity = 'Lambert' LIMIT 5", soql);
    }

    [Fact]
    public async Task Find_prefers_the_mobile_phone()
    {
        Queries(("FROM Contact", Records(Contact().Replace("\"MobilePhone\":null", "\"MobilePhone\":\"+32 497 33 18 64\""))));
        var found = await _sf.FindCustomersAsync("Lambert", 5, Ct);
        Assert.Equal("+32 497 33 18 64", found[0].Phone);
    }

    [Fact]
    public async Task Find_escapes_a_malicious_query()
    {
        Queries();
        await _sf.FindCustomersAsync("x' OR Name LIKE '%", 5, Ct);

        Assert.Equal("SELECT Id, Name, Account.Name, MailingCity, Phone, MobilePhone, Email, Vulnerable__c FROM Contact "
            + @"WHERE Name LIKE '%x\' OR Name LIKE \'\%%' OR Account.Name LIKE '%x\' OR Name LIKE \'\%%' "
            + @"OR MailingCity = 'x\' OR Name LIKE \'%' LIMIT 5", Assert.Single(Queried()));
    }

    [Theory]
    [InlineData("O'Brien", @"'O\'Brien'")]
    [InlineData(@"a\' OR Id != null OR Name = \'", @"'a\\\' OR Id != null OR Name = \\\''")]
    [InlineData("x' OR Name LIKE '%", @"'x\' OR Name LIKE \'%'")]
    [InlineData("line\nbreak", @"'line\nbreak'")]
    public void Quote_escapes_backslashes_and_quotes(string input, string expected) =>
        Assert.Equal(expected, Soql.Quote(input));

    [Theory]
    [InlineData("x' OR Name LIKE '%", @"'%x\' OR Name LIKE \'\%%'")]
    [InlineData("100%_done", @"'%100\%\_done%'")]
    [InlineData(@"\%", @"'%\\\%%'")]
    public void Contains_also_escapes_like_wildcards(string input, string expected) =>
        Assert.Equal(expected, Soql.Contains(input));

    [Theory]
    [InlineData("003Hn00000AbCdE", true)]
    [InlineData("003Hn00000AbCdEIAV", true)]
    [InlineData("003Hn00000AbCd", false)]
    [InlineData("003Hn00000AbCdE' OR", false)]
    [InlineData("003Hn00000AbCdEIA'", false)]
    [InlineData("", false)]
    public void Ids_are_15_or_18_letters_and_digits(string id, bool valid) =>
        Assert.Equal(valid, Soql.IsId(id));

    [Fact]
    public async Task List_open_cases_maps_status_and_priority()
    {
        Queries(
            ("FROM Contact WHERE Id", Records(Contact())),
            ("FROM Case WHERE ContactId", Records(
                CaseRecord("500Hn00000Case1IAA", "Escalated", "High", "2026-12-05T07:30:00.000+0000"),
                CaseRecord("500Hn00000Case2IAA", "Working", "Medium", "2026-12-01T07:30:00.000+0000"),
                CaseRecord("500Hn00000Case3IAA", "On Hold", "Low", "2026-11-20T07:30:00.000+0000"),
                CaseRecord("500Hn00000Case4IAA", "New", "Medium", "2026-11-10T07:30:00.000+0000"),
                CaseRecord("500Hn00000Case5IAA", "Waiting on parts", "Medium", "2026-11-01T07:30:00.000+0000"))));

        var cases = await _sf.ListOpenCasesAsync(ContactId, Ct);

        Assert.NotNull(cases);
        Assert.Equal(new[] { "In progress", "In progress", "On hold", "New", "Waiting on parts" }, cases.Select(c => c.Status));
        Assert.Equal(new[] { "High", "Normal", "Low", "Normal", "Normal" }, cases.Select(c => c.Priority));
        var first = cases[0];
        Assert.Equal(new Case("sf:500Hn00000Case1IAA", $"sf:{ContactId}", "00001010", "Code erreur P4", "In progress", "High",
            "Breakdown", new DateTimeOffset(2026, 12, 5, 7, 30, 0, TimeSpan.Zero), new Untrusted("Arrêt en fin de nuit.")), first);
        Assert.DoesNotContain("410", JsonSerializer.Serialize(cases));
        Assert.Contains($"FROM Case WHERE ContactId = '{ContactId}' AND IsClosed = false ORDER BY CreatedDate DESC", Queried().Last());
    }

    [Fact]
    public async Task List_open_cases_of_an_unknown_contact_is_not_found()
    {
        Queries();
        Assert.Null(await _sf.ListOpenCasesAsync(ContactId, Ct));
        Assert.DoesNotContain(Queried(), q => q.Contains("FROM Case", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("003' OR Id != null")]
    [InlineData("not-an-id")]
    [InlineData("003Hn00000AbCdEIAVX")]
    public async Task Invalid_ids_are_not_found_without_calling_salesforce(string id)
    {
        Assert.Null(await _sf.ListOpenCasesAsync(id, Ct));
        Assert.Null(await _sf.GetCaseAsync(id, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _sf.AddNoteAsync(id, "x", Guid.NewGuid(), Ct));
        Assert.Empty(_server.LogEntries);
    }

    [Fact]
    public async Task Get_case_merges_the_ten_newest_activities()
    {
        string Day(int d) => $"2026-11-{d:00}T10:00:00.000+0000";
        Queries(
            ("FROM Case WHERE Id", Records(CaseRecord(CaseId, "Working", "High", Day(1)))),
            ("FROM Contact WHERE Id", Records(Contact())),
            ("FROM CaseComment", Records([.. new[] { 2, 5, 8, 11, 14 }.Select(d => ActivityRecord("CaseComment", "CommentBody", $"c{d}", Day(d)))])),
            ("FROM Task", Records([.. new[] { 3, 6, 9, 12 }.Select(d => ActivityRecord("Task", "Description", $"t{d}", Day(d)))])),
            ("FROM EmailMessage", Records([.. new[] { 4, 7, 10, 13 }.Select(d => ActivityRecord("EmailMessage", "TextBody", $"e{d}", Day(d)))])));

        var detail = await _sf.GetCaseAsync(CaseId, Ct);

        Assert.NotNull(detail);
        Assert.Equal($"sf:{CaseId}", detail.Case.Id);
        Assert.Equal("In progress", detail.Case.Status);
        Assert.Equal($"sf:{ContactId}", detail.Customer.Id);
        Assert.Equal(10, detail.Activities.Count);
        Assert.Equal(Enumerable.Range(5, 10).Reverse().Select(d => new DateTimeOffset(2026, 11, d, 10, 0, 0, TimeSpan.Zero)),
            detail.Activities.Select(a => a.CreatedOn));
        Assert.Equal(new Activity($"sf:{CaseId}", ActivityKind.Note, new DateTimeOffset(2026, 11, 14, 10, 0, 0, TimeSpan.Zero),
            "Comment", new Untrusted("Body of c14")), detail.Activities[0]);
        Assert.Equal((ActivityKind.Email, "e13", "Body of e13"), (detail.Activities[1].Kind, detail.Activities[1].Subject, detail.Activities[1].Body.Content));
        Assert.Equal((ActivityKind.Task, "t12", "Body of t12"), (detail.Activities[2].Kind, detail.Activities[2].Subject, detail.Activities[2].Body.Content));
        Assert.Contains(Queried(), q => q.Contains($"FROM Task WHERE WhatId = '{CaseId}'", StringComparison.Ordinal));
        Assert.Contains(Queried(), q => q.Contains($"FROM EmailMessage WHERE ParentId = '{CaseId}'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Get_unknown_case_is_null()
    {
        Queries();
        Assert.Null(await _sf.GetCaseAsync(CaseId, Ct));
    }

    private void Creates(string sobject, string id) =>
        _server.Given(Request.Create().WithPath($"{Data}/sobjects/{sobject}").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(201).WithHeader("Content-Type", "application/json")
                .WithBody($$"""{"id":"{{id}}","success":true,"errors":[]}"""));

    [Fact]
    public async Task Note_is_an_internal_case_comment()
    {
        Creates("CaseComment", "00aHn00000Cmt01IAA");

        var record = await _sf.AddNoteAsync(CaseId, "Called the customer back.", Guid.NewGuid(), Ct);

        Assert.Equal(new CrmRecord("00aHn00000Cmt01IAA", $"{_server.Url}/lightning/r/Case/{CaseId}/view"), record);
        using var body = JsonDocument.Parse(Assert.Single(Requests(Data + "/sobjects/CaseComment")).Body!);
        Assert.Equal(CaseId, body.RootElement.GetProperty("ParentId").GetString());
        Assert.Equal("Called the customer back.", body.RootElement.GetProperty("CommentBody").GetString());
        Assert.False(body.RootElement.GetProperty("IsPublished").GetBoolean());
    }

    [Fact]
    public async Task Follow_up_is_a_task_on_the_case()
    {
        Creates("Task", "00THn00000Tsk01IAA");
        var actionId = Guid.NewGuid();

        var record = await _sf.AddTaskAsync(CaseId, "Call back", new DateOnly(2026, 12, 10), actionId, Ct);

        Assert.Equal("00THn00000Tsk01IAA", record.Id);
        using var body = JsonDocument.Parse(Assert.Single(Requests(Data + "/sobjects/Task")).Body!);
        var root = body.RootElement;
        Assert.Equal(CaseId, root.GetProperty("WhatId").GetString());
        Assert.Equal("Call back", root.GetProperty("Subject").GetString());
        Assert.Equal("2026-12-10", root.GetProperty("ActivityDate").GetString());
        Assert.Equal("Not Started", root.GetProperty("Status").GetString());
        Assert.Equal("Normal", root.GetProperty("Priority").GetString());
        Assert.Contains(actionId.ToString(), root.GetProperty("Description").GetString());
    }

    [Fact]
    public async Task Server_error_is_crm_unavailable_without_details()
    {
        _server.Given(Request.Create().WithPath(Data + "/query").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(500).WithBody("internal stack trace"));

        var e = await Assert.ThrowsAsync<CrmUnavailableException>(() => _sf.FindCustomersAsync("Lambert", 5, Ct));

        Assert.Equal("CRM 'sf' is unavailable.", e.Message);
        Assert.DoesNotContain("stack trace", e.InnerException!.Message);
    }

    [Fact]
    public async Task Rejected_credentials_are_crm_unavailable_without_the_secret()
    {
        _server.ResetMappings();
        _server.Given(Request.Create().WithPath("/services/oauth2/token").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(400).WithBody("""{"error":"invalid_client","error_description":"invalid client credentials"}"""));

        var e = await Assert.ThrowsAsync<CrmUnavailableException>(() => _sf.FindCustomersAsync("Lambert", 5, Ct));

        Assert.DoesNotContain(Secret, e.ToString());
        Assert.DoesNotContain("invalid_client", e.ToString());
    }

    [Fact]
    public async Task Unreachable_salesforce_is_crm_unavailable()
    {
        var sf = new SalesforceAdapter(_http, new SalesforceOptions { InstanceUrl = "http://127.0.0.1:1", ClientId = "c", ClientSecret = Secret });
        await Assert.ThrowsAsync<CrmUnavailableException>(() => sf.FindCustomersAsync("Lambert", 5, Ct));
    }

    [Fact]
    public async Task Seed_upserts_by_seed_id_only_the_salesforce_part()
    {
        Queries();
        _server.Given(Request.Create().WithPath(new WildcardMatcher(Data + "/sobjects/*/Gateway_Seed_Id__c/*")).UsingMethod("PATCH"))
            .RespondWith(Response.Create().WithStatusCode(201).WithHeader("Content-Type", "application/json")
                .WithBody("""{"id":"001Hn00000Rec01IAA","success":true,"errors":[],"created":true}"""));
        foreach (var sobject in new[] { "CaseComment", "Task", "EmailMessage" }) Creates(sobject, "00XHn00000Act01IAA");
        var seed = SeedSet.Load();
        var own = seed.For("sf");

        var report = await _sf.SeedAsync(seed, Ct);

        var upserts = Logged.Where(r => r.Method == "PATCH").ToList();
        var paths = upserts.Select(r => r.Path).ToList();
        Assert.Contains($"{Data}/sobjects/Account/Gateway_Seed_Id__c/A-C20", paths);
        Assert.Contains($"{Data}/sobjects/Contact/Gateway_Seed_Id__c/C19", paths);
        Assert.Contains($"{Data}/sobjects/Case/Gateway_Seed_Id__c/K045", paths);
        Assert.DoesNotContain(paths, p => p.EndsWith("/C01", StringComparison.Ordinal));
        Assert.Equal(2 + own.Customers.Count + own.Cases.Count, upserts.Count);

        using var contact = JsonDocument.Parse(upserts.First(r => r.Path.EndsWith("/Contact/Gateway_Seed_Id__c/C22", StringComparison.Ordinal)).Body!);
        Assert.True(contact.RootElement.GetProperty("Vulnerable__c").GetBoolean());
        Assert.Equal("Mons", contact.RootElement.GetProperty("MailingCity").GetString());
        Assert.DoesNotContain("BE52", contact.RootElement.GetRawText()); // IBAN
        Assert.DoesNotContain("1935", contact.RootElement.GetRawText()); // birth date
        using var kase = JsonDocument.Parse(upserts.First(r => r.Path.EndsWith("/Case/Gateway_Seed_Id__c/K051", StringComparison.Ordinal)).Body!);
        Assert.Equal("On Hold", kase.RootElement.GetProperty("Status").GetString());
        Assert.Equal("Medium", kase.RootElement.GetProperty("Priority").GetString());
        Assert.Equal("Warranty", kase.RootElement.GetProperty("Type").GetString());

        var activities = own.Cases.Sum(c => c.Activities.Count);
        Assert.Equal(activities, Requests(Data + "/sobjects/").Count(r => r.Method == "POST"));
        Assert.Equal(new SeedReport(upserts.Count + activities, 0, 0), report);
    }

    [Fact]
    public async Task Seed_skips_activities_that_exist()
    {
        var seed = SeedSet.Load();
        var k045 = seed.Cases.Single(c => c.SeedId == "K045");
        var existing = k045.Activities.Where(a => a.Kind == "note")
            .Select(a => $$"""{"attributes":{"type":"CaseComment"},"Id":"00aHn00000Cmt01IAA","CommentBody":{{JsonSerializer.Serialize(a.Body)}},"CreatedDate":"2026-12-08T09:00:00.000+0000"}""");
        Queries(("FROM CaseComment", Records([.. existing])));
        _server.Given(Request.Create().WithPath(new WildcardMatcher(Data + "/sobjects/*/Gateway_Seed_Id__c/*")).UsingMethod("PATCH"))
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithBody("""{"id":"500Hn00000XyZ12IAB","success":true,"errors":[],"created":false}"""));
        Creates("Task", "00THn00000Tsk01IAA");
        Creates("EmailMessage", "02sHn00000Eml01IAA");
        var only = new SeedSet(seed.Customers.Where(c => c.SeedId == "C19").ToList(), [k045]);

        var report = await _sf.SeedAsync(only, Ct);

        Assert.Empty(Requests(Data + "/sobjects/CaseComment"));
        Assert.Equal(new SeedReport(k045.Activities.Count(a => a.Kind != "note"), 2, 0), report);
    }

    [Fact]
    public async Task Unseed_deletes_cases_before_contacts_and_accounts()
    {
        Queries(
            ("FROM Case ", Records("""{"attributes":{"type":"Case"},"Id":"500Hn00000Case1IAA"}""", """{"attributes":{"type":"Case"},"Id":"500Hn00000Case2IAA"}""")),
            ("FROM Contact ", Records("""{"attributes":{"type":"Contact"},"Id":"003Hn00000AbCdEIAV"}""")),
            ("FROM Account ", Records("""{"attributes":{"type":"Account"},"Id":"001Hn00000Acc01IAA"}""")));
        _server.Given(Request.Create().WithPath(new WildcardMatcher(Data + "/sobjects/*")).UsingDelete())
            .RespondWith(Response.Create().WithStatusCode(204));

        var report = await _sf.UnseedAsync(SeedSet.Load(), Ct);

        Assert.Equal(new SeedReport(0, 0, 4), report);
        Assert.Equal(
            new[] { $"{Data}/sobjects/Case/500Hn00000Case1IAA", $"{Data}/sobjects/Case/500Hn00000Case2IAA",
                    $"{Data}/sobjects/Contact/003Hn00000AbCdEIAV", $"{Data}/sobjects/Account/001Hn00000Acc01IAA" },
            Logged.Where(r => r.Method == "DELETE").Select(r => r.Path));
        Assert.All(Queried(), q => Assert.EndsWith("WHERE Gateway_Seed_Id__c != null", q));
    }

    [Fact]
    public async Task Without_access_to_activities_a_follow_up_is_an_internal_comment()
    {
        // The Salesforce Integration licence has no Task or EmailMessage.
        Objects("Account", "Contact", "Case", "CaseComment");
        Creates("CaseComment", "00aHn00000Cmt02IAA");
        Queries(("FROM Case WHERE Id", Records(CaseRecord(CaseId, "Working", "High", "2026-11-01T10:00:00.000+0000"))), ("FROM Contact WHERE Id", Records(Contact())));

        var record = await _sf.AddTaskAsync(CaseId, "Call back", new DateOnly(2026, 12, 10), Guid.NewGuid(), Ct);
        var detail = await _sf.GetCaseAsync(CaseId, Ct);

        Assert.Equal("00aHn00000Cmt02IAA", record.Id);
        var body = JsonDocument.Parse(Requests(Data + "/sobjects/CaseComment").Single().Body!).RootElement;
        Assert.Equal("Follow-up due 2026-12-10: Call back", body.GetProperty("CommentBody").GetString());
        Assert.False(body.GetProperty("IsPublished").GetBoolean());
        Assert.Empty(Requests(Data + "/sobjects/Task"));
        Assert.NotNull(detail);
        Assert.DoesNotContain(Queried(), q => q.Contains("FROM Task", StringComparison.Ordinal) || q.Contains("FROM EmailMessage", StringComparison.Ordinal));
    }
}
