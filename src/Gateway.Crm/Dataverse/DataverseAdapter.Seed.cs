using System.ServiceModel;
using Gateway.Crm.SeedData;
using Gateway.Domain;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.PowerPlatform.Dataverse.Client.Utils;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

namespace Gateway.Crm.Dataverse;

public sealed partial class DataverseAdapter
{
    // ---- Schema: the shared Calora publisher, this demo's own solution, and the shared cal_vulnerable column.
    // support-triage normally creates the publisher and the column first; this only fills in what's missing.

    public const string PublisherName = "calora";
    public const string SolutionName = "CrmMcpGateway";

    public async Task EnsureSchemaAsync(CancellationToken ct)
    {
        var publisher = (await RetrieveAsync(ByName("publisher", "uniquename", PublisherName, "customizationprefix"), ct)).FirstOrDefault();
        Guid publisherId;
        if (publisher is null)
        {
            publisherId = await Guard(() => Service.CreateAsync(new Entity("publisher")
            {
                ["uniquename"] = PublisherName,
                ["friendlyname"] = "Calora (demo)",
                ["customizationprefix"] = "cal",
                ["customizationoptionvalueprefix"] = 10000,
            }, ct));
        }
        else if (publisher.GetAttributeValue<string>("customizationprefix") != "cal")
        {
            throw new InvalidOperationException($"Publisher '{PublisherName}' exists with another prefix; expected 'cal'.");
        }
        else
        {
            publisherId = publisher.Id;
        }

        if ((await RetrieveAsync(ByName("solution", "uniquename", SolutionName), ct)).Count == 0)
        {
            await Guard(() => Service.CreateAsync(new Entity("solution")
            {
                ["uniquename"] = SolutionName,
                ["friendlyname"] = "CRM MCP Gateway",
                ["version"] = "1.0.0.0",
                ["publisherid"] = new EntityReference("publisher", publisherId),
            }, ct));
        }

        try
        {
            await Guard(() => Service.ExecuteAsync(new RetrieveAttributeRequest { EntityLogicalName = "contact", LogicalName = "cal_vulnerable" }, ct));
        }
        catch (Exception e) when (HasCode(e, NotFound))
        {
            await Guard(() => Service.ExecuteAsync(new CreateAttributeRequest
            {
                EntityName = "contact",
                SolutionUniqueName = SolutionName,
                Attribute = new BooleanAttributeMetadata
                {
                    SchemaName = "cal_Vulnerable",
                    DisplayName = new Label("Vulnerable", 1033),
                    Description = new Label("Needs priority service (e.g. elderly, medical equipment at home).", 1033),
                    RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None),
                    DefaultValue = false,
                    OptionSet = new BooleanOptionSetMetadata(
                        new OptionMetadata(new Label("Yes", 1033), 1), new OptionMetadata(new Label("No", 1033), 0)),
                },
            }, ct));
        }
    }

    private static QueryExpression ByName(string entity, string attribute, string value, params string[] columns)
    {
        var query = new QueryExpression(entity) { ColumnSet = new ColumnSet(columns), TopCount = 1 };
        query.Criteria.AddCondition(attribute, ConditionOperator.Equal, value);
        return query;
    }

    // ---- Seeding: deterministic IDs, so seeding twice updates instead of duplicating ----

    public async Task<SeedReport> SeedAsync(SeedSet seed, CancellationToken ct)
    {
        await EnsureSchemaAsync(ct);
        seed = seed.For(Prefix);
        int created = 0, updated = 0;
        async Task Upsert(Entity e)
        {
            var response = (UpsertResponse)await Guard(() => Service.ExecuteAsync(new UpsertRequest { Target = e }, ct));
            if (response.RecordCreated) created++; else updated++;
        }

        foreach (var category in seed.Cases.Select(c => c.Category).Distinct())
            await Upsert(new Entity("subject", SubjectId(category)) { ["title"] = category });

        foreach (var c in seed.Customers)
        {
            var contact = new Entity("contact", SeedSet.StableGuid(c.SeedId))
            {
                ["firstname"] = c.FirstName,
                ["lastname"] = c.LastName,
                ["address1_line1"] = c.Street,
                ["address1_city"] = c.City,
                ["address1_postalcode"] = c.PostalCode,
                ["mobilephone"] = c.Phone,
                ["emailaddress1"] = c.Email,
                ["cal_vulnerable"] = c.Vulnerable,
                ["birthdate"] = DateOnly.ParseExact(c.BirthDate, "yyyy-MM-dd").ToDateTime(TimeOnly.MinValue),
            };
            if (c.Account is not null)
            {
                var accountId = SeedSet.StableGuid("A-" + c.SeedId);
                await Upsert(new Entity("account", accountId) { ["name"] = c.Account });
                contact["parentcustomerid"] = new EntityReference("account", accountId);
            }
            await Upsert(contact);
        }

        // A closed incident can't be updated; it already holds its final seed state, so skip it.
        var closed = await ClosedIncidentsAsync(seed.Cases.Select(c => SeedSet.StableGuid(c.SeedId)), ct);
        foreach (var c in seed.Cases)
        {
            var id = SeedSet.StableGuid(c.SeedId);
            if (closed.Contains(id)) continue;
            var incidentRef = new EntityReference("incident", id);
            await Upsert(new Entity("incident", id)
            {
                ["title"] = c.Title,
                ["description"] = c.Description,
                ["customerid"] = new EntityReference("contact", SeedSet.StableGuid(c.Customer)),
                ["subjectid"] = new EntityReference("subject", SubjectId(c.Category)),
                ["prioritycode"] = new OptionSetValue(c.Priority switch { "High" => 1, "Low" => 3, _ => 2 }),
                ["caseorigincode"] = new OptionSetValue(1), // Phone
                ["statuscode"] = new OptionSetValue(c.Status == "On hold" ? 2 : 1),
                ["ticketnumber"] = c.Number,            // honoured on create, ignored on update
                ["overriddencreatedon"] = c.CreatedOn.UtcDateTime,
            });

            for (var i = 0; i < c.Activities.Count; i++)
            {
                var a = c.Activities[i];
                var activityId = SeedSet.StableGuid($"{c.SeedId}:{i}");
                await Upsert(a.Kind == "note"
                    ? new Entity("annotation", activityId)
                    {
                        ["objectid"] = incidentRef,
                        ["objecttypecode"] = "incident",
                        ["subject"] = a.Subject,
                        ["notetext"] = a.Body,
                        ["overriddencreatedon"] = a.CreatedOn.UtcDateTime,
                    }
                    : new Entity(a.Kind == "email" ? "email" : "task", activityId)
                    {
                        ["regardingobjectid"] = incidentRef,
                        ["subject"] = a.Subject,
                        ["description"] = a.Body,
                        ["overriddencreatedon"] = a.CreatedOn.UtcDateTime,
                    });
            }

            if (c.Status == "Resolved")
                await Guard(() => Service.ExecuteAsync(new CloseIncidentRequest
                {
                    IncidentResolution = new Entity("incidentresolution") { ["incidentid"] = incidentRef, ["subject"] = "Resolved" },
                    Status = new OptionSetValue(5), // Problem Solved
                }, ct));
            else if (c.Status == "Cancelled")
                await Guard(() => Service.ExecuteAsync(new SetStateRequest
                {
                    EntityMoniker = incidentRef,
                    State = new OptionSetValue(2),
                    Status = new OptionSetValue(6),
                }, ct));
        }
        return new SeedReport(created, updated, 0);
    }

    public async Task<SeedReport> UnseedAsync(SeedSet seed, CancellationToken ct)
    {
        seed = seed.For(Prefix);
        var targets = seed.Cases.Select(c => ("incident", SeedSet.StableGuid(c.SeedId)))
            .Concat(seed.Customers.Select(c => ("contact", SeedSet.StableGuid(c.SeedId))))
            .Concat(seed.Customers.Where(c => c.Account is not null).Select(c => ("account", SeedSet.StableGuid("A-" + c.SeedId))))
            .Concat(seed.Cases.Select(c => c.Category).Distinct().Select(n => ("subject", SubjectId(n))));
        var deleted = 0;
        foreach (var (entity, id) in targets)
        {
            try
            {
                await Guard(async () => { await Service.DeleteAsync(entity, id, ct); return true; });
                deleted++;
            }
            catch (Exception e) when (HasCode(e, NotFound))
            {
            }
        }
        return new SeedReport(0, 0, deleted);
    }

    private async Task<HashSet<Guid>> ClosedIncidentsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var values = ids.Cast<object>().ToArray();
        if (values.Length == 0) return [];
        var query = new QueryExpression("incident") { ColumnSet = new ColumnSet("incidentid") };
        query.Criteria.AddCondition("incidentid", ConditionOperator.In, values);
        query.Criteria.AddCondition("statecode", ConditionOperator.NotEqual, 0);
        return (await RetrieveAsync(query, ct)).Select(e => e.Id).ToHashSet();
    }

    private static Guid SubjectId(string category) => SeedSet.StableGuid("subject:" + category);
}
