using System.ServiceModel;
using Gateway.Crm.SeedData;
using Gateway.Domain;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.PowerPlatform.Dataverse.Client.Utils;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace Gateway.Crm.Dataverse;

/// <summary>
/// Dynamics 365 Customer Service over the Dataverse SDK. At runtime the service runs as the signed-in
/// user (on-behalf-of), so Dataverse security roles decide what is visible. Reads use QueryExpression
/// only; mapping copies canonical fields only.
/// </summary>
public sealed partial class DataverseAdapter(IOrganizationServiceAsync2 service, Uri orgUrl) : ICrmAdapter, ICrmSeeder
{
    private IOrganizationServiceAsync2 Service => service; // for the seeding part in DataverseAdapter.Seed.cs

    public const int DuplicateKey = -2147220937; // 0x80040237
    public const int NotFound = -2147220969;     // 0x80040217


    public string Prefix => "d365";

    /// <summary>
    /// The safety check shared by all Calora demos: refuse to run unless the connected environment's display
    /// name is exactly the one configured in <c>DATAVERSE_ENV_NAME</c>, so nothing can touch another environment.
    /// </summary>
    public static void RequireEnvironment(string? connectedName, string? expectedName)
    {
        if (string.IsNullOrWhiteSpace(expectedName))
            throw new InvalidOperationException("DATAVERSE_ENV_NAME (Dataverse:EnvironmentName) is not set; refusing to connect.");
        if (!string.Equals(connectedName?.Trim(), expectedName.Trim(), StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Connected to Dataverse environment '{connectedName}', but DATAVERSE_ENV_NAME is '{expectedName}'. Refusing to continue.");
    }

    // ---- Reads ----

    public async Task<IReadOnlyList<Customer>> FindCustomersAsync(string query, int max, CancellationToken ct)
    {
        if (max <= 0) return [];
        var q = query.Trim();
        var like = $"%{EscapeLike(q)}%";
        var contacts = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("fullname", "address1_city", "mobilephone", "telephone1", "emailaddress1", "cal_vulnerable", "parentcustomerid"),
            TopCount = max,
        };
        var account = contacts.AddLink("account", "parentcustomerid", "accountid", JoinOperator.LeftOuter);
        account.EntityAlias = "acct";
        account.Columns = new ColumnSet("name");
        contacts.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
        var match = new FilterExpression(LogicalOperator.Or);
        match.AddCondition("fullname", ConditionOperator.Like, like);
        match.AddCondition("acct", "name", ConditionOperator.Like, like);
        match.AddCondition("address1_city", ConditionOperator.Equal, q);
        contacts.Criteria.AddFilter(match);
        contacts.AddOrder("fullname", OrderType.Ascending);

        var found = await RetrieveAsync(contacts, ct);
        return found.Select(MapCustomer).ToList();
    }

    public async Task<IReadOnlyList<Case>?> ListOpenCasesAsync(string customerId, CancellationToken ct)
    {
        if (!Guid.TryParse(customerId, out var id) || await ContactAsync(id, ct) is null) return null;
        var cases = new QueryExpression("incident") { ColumnSet = CaseColumns() };
        cases.Criteria.AddCondition("customerid", ConditionOperator.Equal, id);
        cases.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
        cases.AddOrder("createdon", OrderType.Descending);
        var found = await RetrieveAsync(cases, ct);
        return found.Select(MapCase).OrderByDescending(c => c.CreatedOn).ToList();
    }

    public async Task<CaseDetail?> GetCaseAsync(string caseId, CancellationToken ct)
    {
        if (!Guid.TryParse(caseId, out var id)) return null;
        var query = new QueryExpression("incident") { ColumnSet = CaseColumns(), TopCount = 1 };
        query.Criteria.AddCondition("incidentid", ConditionOperator.Equal, id);
        var incident = (await RetrieveAsync(query, ct)).FirstOrDefault();
        var customerRef = incident?.GetAttributeValue<EntityReference>("customerid");
        if (incident is null || customerRef?.LogicalName != "contact") return null;
        var contact = await ContactAsync(customerRef.Id, ct);
        if (contact is null) return null;

        var notes = new QueryExpression("annotation") { ColumnSet = new ColumnSet("subject", "notetext", "createdon"), TopCount = 10 };
        notes.Criteria.AddCondition("objectid", ConditionOperator.Equal, id);
        notes.AddOrder("createdon", OrderType.Descending);
        var activities = new QueryExpression("activitypointer") { ColumnSet = new ColumnSet("activitytypecode", "subject", "description", "createdon"), TopCount = 10 };
        activities.Criteria.AddCondition("regardingobjectid", ConditionOperator.Equal, id);
        activities.Criteria.AddCondition("activitytypecode", ConditionOperator.In, "task", "email");
        activities.AddOrder("createdon", OrderType.Descending);

        var canonicalId = $"{Prefix}:{id}";
        var merged = (await RetrieveAsync(notes, ct))
            .Select(n => new Activity(canonicalId, ActivityKind.Note, CreatedOn(n), n.GetAttributeValue<string>("subject") ?? "",
                new Untrusted(n.GetAttributeValue<string>("notetext") ?? "")))
            .Concat((await RetrieveAsync(activities, ct))
                .Select(a => new Activity(canonicalId, KindOf(a), CreatedOn(a), a.GetAttributeValue<string>("subject") ?? "",
                    new Untrusted(a.GetAttributeValue<string>("description") ?? ""))))
            .OrderByDescending(a => a.CreatedOn)
            .Take(10)
            .ToList();
        return new CaseDetail(MapCase(incident), MapCustomer(contact), merged);
    }

    // ---- Writes: the action ID is the record ID, so a retry hits a duplicate key and returns the same record ----

    public Task<CrmRecord> AddNoteAsync(string caseId, string text, Guid actionId, CancellationToken ct)
    {
        var id = ParseCaseId(caseId);
        return CreateOnceAsync(new Entity("annotation", actionId)
        {
            ["annotationid"] = actionId,
            ["objectid"] = new EntityReference("incident", id),
            ["objecttypecode"] = "incident",
            ["subject"] = "Note",
            ["notetext"] = text,
        }, id, ct);
    }

    public Task<CrmRecord> AddTaskAsync(string caseId, string subject, DateOnly dueOn, Guid actionId, CancellationToken ct)
    {
        var id = ParseCaseId(caseId);
        var due = TimeZoneInfo.ConvertTimeToUtc(dueOn.ToDateTime(new TimeOnly(9, 0)), Policy.Brussels);
        return CreateOnceAsync(new Entity("task", actionId)
        {
            ["activityid"] = actionId,
            ["regardingobjectid"] = new EntityReference("incident", id),
            ["subject"] = subject,
            ["scheduledend"] = due,
            ["prioritycode"] = new OptionSetValue(1), // Normal
        }, id, ct);
    }

    private async Task<CrmRecord> CreateOnceAsync(Entity record, Guid caseId, CancellationToken ct)
    {
        try
        {
            await Guard(() => service.CreateAsync(record, ct));
        }
        catch (Exception e) when (HasCode(e, DuplicateKey))
        {
            // Already written by an earlier attempt with the same action ID.
        }
        catch (Exception e) when (HasCode(e, NotFound))
        {
            throw new KeyNotFoundException($"Case {caseId} not found.", e);
        }
        var url = $"{orgUrl.ToString().TrimEnd('/')}/main.aspx?pagetype=entityrecord&etn=incident&id={caseId}";
        return new CrmRecord(record.Id.ToString(), url);
    }

    // ---- Plumbing ----

    private async Task<Entity?> ContactAsync(Guid id, CancellationToken ct)
    {
        var query = new QueryExpression("contact")
        {
            ColumnSet = new ColumnSet("fullname", "address1_city", "mobilephone", "telephone1", "emailaddress1", "cal_vulnerable", "parentcustomerid"),
            TopCount = 1,
        };
        query.Criteria.AddCondition("contactid", ConditionOperator.Equal, id);
        return (await RetrieveAsync(query, ct)).FirstOrDefault();
    }

    private async Task<IReadOnlyList<Entity>> RetrieveAsync(QueryExpression query, CancellationToken ct) =>
        (await Guard(() => service.RetrieveMultipleAsync(query, ct))).Entities;

    /// <summary>Turns transport and service failures into a safe <see cref="CrmUnavailableException"/>.</summary>
    private async Task<T> Guard<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception e) when (e is FaultException<OrganizationServiceFault> or HttpRequestException or TimeoutException
                                      or DataverseOperationException or DataverseConnectionException
                                  && !HasCode(e, DuplicateKey) && !HasCode(e, NotFound))
        {
            throw new CrmUnavailableException(Prefix, e);
        }
    }

    private static bool HasCode(Exception? e, int code)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is FaultException<OrganizationServiceFault> f && f.Detail?.ErrorCode == code) return true;
            if (e is DataverseOperationException && e.HResult == code) return true;
        }
        return false;
    }

    private static Guid ParseCaseId(string caseId) =>
        Guid.TryParse(caseId, out var id) ? id : throw new KeyNotFoundException($"Case {caseId} not found.");

    private static string EscapeLike(string value) =>
        value.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

    // ---- Mapping: only canonical fields are copied. Street, birth date and anything else stay behind. ----

    private static ColumnSet CaseColumns() =>
        new("ticketnumber", "title", "statuscode", "prioritycode", "subjectid", "createdon", "description", "customerid");

    private Customer MapCustomer(Entity e)
    {
        var fullName = e.GetAttributeValue<string>("fullname") ?? "";
        var parent = e.GetAttributeValue<EntityReference>("parentcustomerid");
        var account = e.GetAttributeValue<AliasedValue>("acct.name")?.Value as string
            ?? (parent?.LogicalName == "account" ? parent.Name : null);
        return new Customer(
            $"{Prefix}:{e.Id}",
            string.IsNullOrEmpty(account) ? fullName : $"{fullName} ({account})",
            e.GetAttributeValue<string>("address1_city") ?? "",
            e.GetAttributeValue<string>("mobilephone") ?? e.GetAttributeValue<string>("telephone1"),
            e.GetAttributeValue<string>("emailaddress1"),
            e.GetAttributeValue<bool?>("cal_vulnerable") ?? false,
            Prefix);
    }

    private Case MapCase(Entity e) => new(
        $"{Prefix}:{e.Id}",
        $"{Prefix}:{e.GetAttributeValue<EntityReference>("customerid")?.Id}",
        e.GetAttributeValue<string>("ticketnumber") ?? "",
        e.GetAttributeValue<string>("title") ?? "",
        Status(Label(e, "statuscode", v => v switch
        {
            1 => "In Progress",
            2 => "On Hold",
            3 => "Waiting for Details",
            4 => "Researching",
            5 => "Problem Solved",
            6 => "Cancelled",
            1000 => "Information Provided",
            2000 => "Merged",
            _ => v.ToString(),
        })),
        Label(e, "prioritycode", v => v switch { 1 => "High", 2 => "Normal", 3 => "Low", _ => v.ToString() }),
        e.GetAttributeValue<EntityReference>("subjectid")?.Name ?? "",
        CreatedOn(e),
        new Untrusted(e.GetAttributeValue<string>("description") ?? ""));

    private static string Status(string label) => label switch
    {
        "In Progress" or "Researching" => "In progress",
        "On Hold" or "Waiting for Details" => "On hold",
        "Problem Solved" => "Resolved",
        _ => label,
    };

    /// <summary>The option's label from the formatted values, or from the option value when they are absent.</summary>
    private static string Label(Entity e, string attribute, Func<int, string> fallback) =>
        e.FormattedValues.TryGetValue(attribute, out var label) ? label
        : e.GetAttributeValue<OptionSetValue>(attribute) is { } option ? fallback(option.Value) : "";

    private static ActivityKind KindOf(Entity e) =>
        e.GetAttributeValue<string>("activitytypecode") == "email" ? ActivityKind.Email : ActivityKind.Task;

    private static DateTimeOffset CreatedOn(Entity e) =>
        new(DateTime.SpecifyKind(e.GetAttributeValue<DateTime>("createdon"), DateTimeKind.Utc));
}
