using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Gateway.Crm.SeedData;
using Gateway.Domain;

namespace Gateway.Crm.Salesforce;

public sealed partial class SalesforceAdapter
{

    // Seeding. Records are upserted by the Gateway_Seed_Id__c external ID, so seeding twice updates.
    // CreatedDate can't be set without the "Set Audit Fields upon Record Creation" permission,
    // so seeded records and activities carry the seed time, not the dates in the seed set.

    public async Task<SeedReport> SeedAsync(SeedSet seed, CancellationToken ct)
    {
        var own = seed.For(Prefix);
        int created = 0, updated = 0;
        var contacts = new Dictionary<string, (string ContactId, string? AccountId)>();

        foreach (var c in own.Customers)
        {
            string? accountId = null;
            if (c.Account is not null)
            {
                var account = await UpsertAsync("Account", "A-" + c.SeedId, new { Name = c.Account }, ct);
                accountId = account.Id;
                if (account.Created) created++; else updated++;
            }
            var contact = await UpsertAsync("Contact", c.SeedId, new
            {
                c.FirstName,
                c.LastName,
                AccountId = accountId,
                MailingStreet = c.Street,
                MailingCity = c.City,
                MailingPostalCode = c.PostalCode,
                MobilePhone = c.Phone,
                c.Email,
                Vulnerable__c = c.Vulnerable,
            }, ct);
            contacts[c.SeedId] = (contact.Id, accountId);
            if (contact.Created) created++; else updated++;
        }

        foreach (var k in own.Cases)
        {
            var (contactId, accountId) = contacts[k.Customer];
            var result = await UpsertAsync("Case", k.SeedId, new
            {
                Subject = k.Title,
                k.Description,
                Status = ToSalesforceStatus(k.Status),
                Priority = k.Priority == "Normal" ? "Medium" : k.Priority,
                Type = k.Category,
                Origin = "Phone",
                ContactId = contactId,
                AccountId = accountId,
            }, ct);
            if (result.Created) created++; else updated++;
            created += await SeedActivitiesAsync(result.Id, k.Activities, ct);
        }
        return new SeedReport(created, updated, 0);
    }

    /// <summary>Creates the activities the case doesn't have yet, matching on subject (body for comments, which have no subject).</summary>
    private async Task<int> SeedActivitiesAsync(string caseId, IReadOnlyList<SeedActivity> activities, CancellationToken ct)
    {
        if (activities.Count == 0) return 0;
        var id = Soql.Quote(caseId);
        var comments = (await QueryAsync<SfCaseComment>($"SELECT Id, CommentBody, CreatedDate FROM CaseComment WHERE ParentId = {id}", ct))
            .Select(x => x.CommentBody).ToHashSet();
        var useTasks = await CanUseAsync("Task", ct);
        var useEmails = await CanUseAsync("EmailMessage", ct);
        var tasks = !useTasks ? [] : (await QueryAsync<SfTask>($"SELECT Id, Subject, Description, CreatedDate FROM Task WHERE WhatId = {id}", ct))
            .Select(x => x.Subject).ToHashSet();
        var emails = !useEmails ? [] : (await QueryAsync<SfEmailMessage>($"SELECT Id, Subject, TextBody, CreatedDate FROM EmailMessage WHERE ParentId = {id}", ct))
            .Select(x => x.Subject).ToHashSet();

        var created = 0;
        foreach (var a in activities)
        {
            // Without access to Task or EmailMessage, history goes into internal comments, subject first.
            var asComment = a.Kind == "note" || (a.Kind == "task" && !useTasks) || (a.Kind == "email" && !useEmails);
            var commentBody = a.Kind == "note" ? a.Body : $"{a.Subject}\n\n{a.Body}";
            (string Object, object Body)? record = a.Kind switch
            {
                _ when asComment => comments.Contains(commentBody) ? null
                    : ("CaseComment", new { ParentId = caseId, CommentBody = commentBody, IsPublished = false }),
                "task" when !tasks.Contains(a.Subject) => ("Task", new
                {
                    WhatId = caseId,
                    a.Subject,
                    Description = a.Body,
                    ActivityDate = DateOnly.FromDateTime(a.CreatedOn.UtcDateTime),
                    Status = "Completed",
                    Priority = "Normal",
                }),
                "email" when !emails.Contains(a.Subject) => ("EmailMessage", new { ParentId = caseId, a.Subject, TextBody = a.Body, Status = "3" }), // 3 = Sent
                _ => null,
            };
            if (record is null) continue;
            await CreateAsync(record.Value.Object, record.Value.Body, ct);
            created++;
        }
        return created;
    }

    /// <summary>Deletes every record with a Gateway_Seed_Id__c, children first. Deleting a case deletes its activities.</summary>
    public async Task<SeedReport> UnseedAsync(SeedSet seed, CancellationToken ct)
    {
        var deleted = 0;
        foreach (var sobject in new[] { "Case", "Contact", "Account" })
        {
            foreach (var r in await QueryAsync<SfRecord>($"SELECT Id FROM {sobject} WHERE Gateway_Seed_Id__c != null", ct))
            {
                using var response = await SendAsync(HttpMethod.Delete, $"/sobjects/{sobject}/{r.Id}", null, ct);
                EnsureSuccess(response);
                deleted++;
            }
        }
        return new SeedReport(0, 0, deleted);
    }
}
