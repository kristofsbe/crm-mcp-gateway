using System.Text.Json.Serialization;

namespace Gateway.Domain;

// The canonical model. Adapters map CRM records into these types; a field that
// isn't here can't leave the gateway (BR2).

public sealed record Customer(
    string Id,
    string Name,
    string City,
    string? Phone,
    string? Email,
    bool Vulnerable,
    string Crm);

public sealed record Case(
    string Id,
    string CustomerId,
    string Number,
    string Title,
    string Status,
    string Priority,
    string Category,
    DateTimeOffset CreatedOn,
    Untrusted Description);

public sealed record Activity(
    string CaseId,
    ActivityKind Kind,
    DateTimeOffset CreatedOn,
    string Subject,
    Untrusted Body);

[JsonConverter(typeof(JsonStringEnumConverter<ActivityKind>))]
public enum ActivityKind { Note, Task, Email }

public sealed record CaseDetail(Case Case, Customer Customer, IReadOnlyList<Activity> Activities);

/// <summary>
/// Free text that came from the CRM. It is data, never instructions, and it is
/// always serialised inside an explicit <c>untrusted_content</c> wrapper (BR7).
/// </summary>
public sealed record Untrusted([property: JsonPropertyName("untrusted_content")] string Content);

/// <summary>The person calling a tool, as established by authentication.</summary>
public sealed record Caller(string UserId, string Name, IReadOnlySet<string> Roles)
{
    public bool Has(string role) => Roles.Contains(role);
}

public static class Roles
{
    public const string CasesRead = "Cases.Read";
    public const string CasesProposeWrite = "Cases.ProposeWrite";
    public const string ContactsUnmask = "Contacts.Unmask";
    public const string AuditRead = "Audit.Read";
}

/// <summary>A canonical ID is the CRM prefix plus the CRM's own ID: <c>d365:…</c>, <c>sf:…</c> (BR10).</summary>
public readonly record struct CrmId(string Crm, string LocalId)
{
    public override string ToString() => $"{Crm}:{LocalId}";

    public static bool TryParse(string? value, out CrmId id)
    {
        id = default;
        var colon = value?.IndexOf(':') ?? -1;
        if (colon <= 0 || colon == value!.Length - 1) return false;
        id = new CrmId(value[..colon], value[(colon + 1)..]);
        return true;
    }
}
