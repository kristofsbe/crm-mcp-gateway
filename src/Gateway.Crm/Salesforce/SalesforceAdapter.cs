using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Gateway.Crm.SeedData;
using Gateway.Domain;

namespace Gateway.Crm.Salesforce;

public sealed class SalesforceOptions
{
    /// <summary>The org's My Domain URL, for example <c>https://xyz.my.salesforce.com</c>.</summary>
    public string InstanceUrl { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    /// <summary>The REST API version (v68.0 = Winter '27).</summary>
    public string ApiVersion { get; set; } = "v68.0";
}

/// <summary>
/// Salesforce over the REST API with a plain <see cref="HttpClient"/>, as an integration user
/// (OAuth 2.0 client-credentials flow). Contact is the customer, Case the case, and CaseComment,
/// Task and EmailMessage the activities. Reads are SOQL; only canonical fields are mapped.
/// </summary>
public sealed partial class SalesforceAdapter(HttpClient http, SalesforceOptions options, TimeProvider? clock = null)
    : ICrmAdapter, ICrmSeeder
{
    private const string ContactFields = "Id, Name, Account.Name, MailingCity, Phone, MobilePhone, Email, Vulnerable__c";
    private const string CaseFields = "Id, CaseNumber, Subject, Status, Priority, Type, CreatedDate, Description, ContactId";

    /// <summary>Tokens don't say when they expire, so we renew before the shortest usual session timeout.</summary>
    private static readonly TimeSpan TokenMaxAge = TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new SalesforceDateConverter() },
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private volatile Token? _token;
    private volatile HashSet<string>? _objects;

    private sealed record Token(string AccessToken, string InstanceUrl, DateTimeOffset IssuedAt);

    public string Prefix => "sf";

    // Reads

    public async Task<IReadOnlyList<Customer>> FindCustomersAsync(string query, int max, CancellationToken ct)
    {
        if (max <= 0) return [];
        var q = query.Trim();
        var contacts = await QueryAsync<SfContact>(
            $"SELECT {ContactFields} FROM Contact WHERE Name LIKE {Soql.Contains(q)} "
            + $"OR Account.Name LIKE {Soql.Contains(q)} OR MailingCity = {Soql.Quote(q)} LIMIT {Math.Min(max, 200)}", ct);
        return contacts.Select(MapCustomer).ToList();
    }

    public async Task<IReadOnlyList<Case>?> ListOpenCasesAsync(string customerId, CancellationToken ct)
    {
        if (await GetContactAsync(customerId, ct) is null) return null;
        var cases = await QueryAsync<SfCase>(
            $"SELECT {CaseFields} FROM Case WHERE ContactId = {Soql.Quote(customerId)} AND IsClosed = false "
            + "ORDER BY CreatedDate DESC", ct);
        return cases.Select(MapCase).ToList();
    }

    /// <remarks>A case without a contact has no customer to show it under, so it counts as not found.</remarks>
    public async Task<CaseDetail?> GetCaseAsync(string caseId, CancellationToken ct)
    {
        if (!Soql.IsId(caseId)) return null;
        var id = Soql.Quote(caseId);
        var c = (await QueryAsync<SfCase>($"SELECT {CaseFields} FROM Case WHERE Id = {id}", ct)).FirstOrDefault();
        if (c?.ContactId is null || await GetContactAsync(c.ContactId, ct) is not { } contact) return null;

        var comments = QueryAsync<SfCaseComment>(
            $"SELECT Id, CommentBody, CreatedDate FROM CaseComment WHERE ParentId = {id} ORDER BY CreatedDate DESC LIMIT 10", ct);
        var tasks = await CanUseAsync("Task", ct)
            ? QueryAsync<SfTask>($"SELECT Id, Subject, Description, CreatedDate FROM Task WHERE WhatId = {id} ORDER BY CreatedDate DESC LIMIT 10", ct)
            : Task.FromResult<IReadOnlyList<SfTask>>([]);
        var emails = await CanUseAsync("EmailMessage", ct)
            ? QueryAsync<SfEmailMessage>($"SELECT Id, Subject, TextBody, CreatedDate FROM EmailMessage WHERE ParentId = {id} ORDER BY CreatedDate DESC LIMIT 10", ct)
            : Task.FromResult<IReadOnlyList<SfEmailMessage>>([]);
        await Task.WhenAll(comments, tasks, emails);

        var caseRef = $"{Prefix}:{c.Id}";
        var activities = (await comments).Select(x => Activity(caseRef, ActivityKind.Note, x.CreatedDate, "Comment", x.CommentBody))
            .Concat((await tasks).Select(x => Activity(caseRef, ActivityKind.Task, x.CreatedDate, x.Subject, x.Description)))
            .Concat((await emails).Select(x => Activity(caseRef, ActivityKind.Email, x.CreatedDate, x.Subject, x.TextBody)))
            .OrderByDescending(a => a.CreatedOn)
            .Take(10)
            .ToList();
        return new CaseDetail(MapCase(c), MapCustomer(contact), activities);
    }

    private async Task<SfContact?> GetContactAsync(string contactId, CancellationToken ct) =>
        Soql.IsId(contactId)
            ? (await QueryAsync<SfContact>($"SELECT {ContactFields} FROM Contact WHERE Id = {Soql.Quote(contactId)}", ct)).FirstOrDefault()
            : null;

    // Writes. Salesforce has no client-supplied IDs, so write-once relies on the gateway claiming the action before it writes.

    /// <summary>Adds an internal CaseComment (not published to the customer). Write-once relies on the gateway's claim.</summary>
    public async Task<CrmRecord> AddNoteAsync(string caseId, string text, Guid actionId, CancellationToken ct)
    {
        RequireId(caseId);
        var id = await CreateAsync("CaseComment", new { ParentId = caseId, CommentBody = text, IsPublished = false }, ct);
        return new CrmRecord(id, CaseUrl(caseId));
    }

    /// <summary>Adds an open Task on the case. Write-once relies on the gateway's claim.</summary>
    public async Task<CrmRecord> AddTaskAsync(string caseId, string subject, DateOnly dueOn, Guid actionId, CancellationToken ct)
    {
        RequireId(caseId);
        var id = await CanUseAsync("Task", ct)
            ? await CreateAsync("Task", new
            {
                WhatId = caseId,
                Subject = subject,
                ActivityDate = dueOn,
                Status = "Not Started",
                Priority = "Normal",
                Description = $"Created through the CRM gateway (action {actionId}).",
            }, ct)
            // The Salesforce Integration user licence has no access to activities: record the follow-up
            // as an internal case comment instead.
            : await CreateAsync("CaseComment", new { ParentId = caseId, CommentBody = FollowUpComment(subject, dueOn), IsPublished = false }, ct);
        return new CrmRecord(id, CaseUrl(caseId));
    }

    private static void RequireId(string id)
    {
        if (!Soql.IsId(id)) throw new KeyNotFoundException("Case not found.");
    }

    private string? CaseUrl(string caseId) => _token is { } t ? $"{t.InstanceUrl}/lightning/r/Case/{caseId}/view" : null;
    // Mapping: only canonical fields are copied.

    private Customer MapCustomer(SfContact c) => new(
        $"{Prefix}:{c.Id}",
        c.Account?.Name is { } account ? $"{c.Name} ({account})" : c.Name ?? "",
        c.MailingCity ?? "", c.MobilePhone ?? c.Phone, c.Email, c.Vulnerable, Prefix);

    private Case MapCase(SfCase c) => new(
        $"{Prefix}:{c.Id}", $"{Prefix}:{c.ContactId}", c.CaseNumber ?? "", c.Subject ?? "", ToCanonicalStatus(c.Status),
        c.Priority == "Medium" ? "Normal" : c.Priority ?? "", c.Type ?? "", c.CreatedDate, new Untrusted(c.Description ?? ""));

    private static Activity Activity(string caseRef, ActivityKind kind, DateTimeOffset createdOn, string? subject, string? body) =>
        new(caseRef, kind, createdOn, subject ?? "", new Untrusted(body ?? ""));

    private static string ToCanonicalStatus(string? status) => status switch
    {
        "Working" or "Escalated" => "In progress",
        "On Hold" => "On hold",
        "Closed" => "Resolved",
        _ => status ?? "",
    };

    private static string ToSalesforceStatus(string status) => status switch
    {
        "In progress" => "Working",
        "On hold" => "On Hold",
        "Resolved" or "Cancelled" => "Closed",
        _ => status,
    };

    internal static string FollowUpComment(string subject, DateOnly dueOn) => $"Follow-up due {dueOn:yyyy-MM-dd}: {subject}";

    /// <summary>
    /// Whether the integration user can use an object at all. The shared integration user has the
    /// Salesforce Integration licence, which excludes activities (Task) and, without Email-to-Case,
    /// EmailMessage; the adapter then falls back to case comments. Asked once, from the global describe.
    /// </summary>
    private async Task<bool> CanUseAsync(string sobject, CancellationToken ct)
    {
        if (_objects is null)
        {
            using var response = await SendAsync(HttpMethod.Get, "/sobjects", null, ct);
            _objects = (await ReadAsync<GlobalDescribe>(response, ct)).Sobjects.Select(o => o.Name).ToHashSet();
        }
        return _objects.Contains(sobject);
    }

    // HTTP. Every failure becomes CrmUnavailableException, without secrets or response bodies.

    /// <remarks>Results are small (LIMIT or a single case's records), so the first batch of 2,000 is enough.</remarks>
    private async Task<IReadOnlyList<T>> QueryAsync<T>(string soql, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "/query?q=" + Uri.EscapeDataString(soql), null, ct);
        return (await ReadAsync<QueryResult<T>>(response, ct)).Records;
    }

    private async Task<string> CreateAsync(string sobject, object body, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/sobjects/{sobject}", body, ct);
        return (await ReadAsync<SaveResult>(response, ct)).Id;
    }

    /// <remarks>The URL sets Gateway_Seed_Id__c, so the body must not repeat it.</remarks>
    private async Task<SaveResult> UpsertAsync(string sobject, string seedId, object body, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Patch, $"/sobjects/{sobject}/Gateway_Seed_Id__c/{Uri.EscapeDataString(seedId)}", body, ct);
        return await ReadAsync<SaveResult>(response, ct);
    }

    /// <summary>Sends a request to the data API, renewing the token and retrying once on a 401.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        try
        {
            var response = await http.SendAsync(Build(await TokenAsync(ct)), ct);
            if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
            response.Dispose();
            _token = null;
            return await http.SendAsync(Build(await TokenAsync(ct)), ct);
        }
        catch (HttpRequestException e) { throw new CrmUnavailableException(Prefix, e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new CrmUnavailableException(Prefix, e); }

        HttpRequestMessage Build(Token token)
        {
            var request = new HttpRequestMessage(method, $"{token.InstanceUrl}/services/data/{options.ApiVersion}{path}");
            request.Headers.Authorization = new("Bearer", token.AccessToken);
            if (body is not null) request.Content = JsonContent.Create(body, options: Json);
            return request;
        }
    }

    private async Task<Token> TokenAsync(CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        if (_token is { } cached && now - cached.IssuedAt < TokenMaxAge) return cached;

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = options.ClientId,
            ["client_secret"] = options.ClientSecret,
        });
        using var response = await http.PostAsync($"{options.InstanceUrl.TrimEnd('/')}/services/oauth2/token", form, ct);
        var token = await ReadAsync<TokenResponse>(response, ct);
        return _token = new Token(token.AccessToken, token.InstanceUrl.TrimEnd('/'), now);
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        EnsureSuccess(response);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new JsonException("Empty response.");
        }
        catch (JsonException e) { throw new CrmUnavailableException(Prefix, e); }
    }

    private void EnsureSuccess(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new CrmUnavailableException(Prefix,
                new HttpRequestException($"Salesforce returned {(int)response.StatusCode}.", null, response.StatusCode));
    }
}

/// <summary>Builds SOQL literals from untrusted input.</summary>
public static class Soql
{
    /// <summary>A string literal, quotes included.</summary>
    public static string Quote(string value) => $"'{Escape(value)}'";

    /// <summary>A LIKE pattern matching <paramref name="value"/> anywhere, with <c>%</c> and <c>_</c> taken literally.</summary>
    public static string Contains(string value) => $"'%{Escape(value).Replace("%", @"\%").Replace("_", @"\_")}%'";

    /// <summary>A Salesforce record ID is 15 or 18 letters and digits. Anything else never reaches a query.</summary>
    public static bool IsId(string? value) => value is { Length: 15 or 18 } && value.All(char.IsAsciiLetterOrDigit);

    private static string Escape(string value) => value
        .Replace(@"\", @"\\").Replace("'", @"\'").Replace("\n", @"\n").Replace("\r", @"\r").Replace("\t", @"\t");
}
