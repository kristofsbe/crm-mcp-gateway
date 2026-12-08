using Gateway.Domain;

namespace Gateway.Crm;

/// <summary>
/// One CRM. Adapters take the CRM's own IDs (without prefix), return canonical records with
/// prefixed IDs, and map only the fields in the canonical model (BR2). Adding a CRM means
/// writing one class that implements this interface and registering it.
/// </summary>
public interface ICrmAdapter
{
    /// <summary>The ID prefix, for example <c>d365</c> or <c>sf</c>.</summary>
    string Prefix { get; }

    Task<IReadOnlyList<Customer>> FindCustomersAsync(string query, int max, CancellationToken ct);

    /// <returns>Open cases, newest first, or <c>null</c> if the customer doesn't exist.</returns>
    Task<IReadOnlyList<Case>?> ListOpenCasesAsync(string customerId, CancellationToken ct);

    /// <returns>The case, its customer and its last 10 activities, or <c>null</c> if it doesn't exist.</returns>
    Task<CaseDetail?> GetCaseAsync(string caseId, CancellationToken ct);

    /// <summary>Adds an internal note. Calling it twice with the same <paramref name="actionId"/> writes once.</summary>
    Task<CrmRecord> AddNoteAsync(string caseId, string text, Guid actionId, CancellationToken ct);

    /// <summary>Adds a follow-up task. Calling it twice with the same <paramref name="actionId"/> writes once.</summary>
    Task<CrmRecord> AddTaskAsync(string caseId, string subject, DateOnly dueOn, Guid actionId, CancellationToken ct);
}

public sealed record CrmRecord(string Id, string? Url);

/// <summary>The CRM couldn't be reached or refused the call. The message is safe to show.</summary>
public sealed class CrmUnavailableException(string crm, Exception? inner = null)
    : Exception($"CRM '{crm}' is unavailable.", inner);

public static class CaseStatus
{
    public static readonly IReadOnlySet<string> Open = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "New", "In progress", "On hold" };
}

/// <summary>
/// Loads the seed set into a live CRM and removes it again. Implementations must be idempotent
/// (seeding twice updates instead of duplicating) and touch only records they created.
/// </summary>
public interface ICrmSeeder
{
    Task<SeedReport> SeedAsync(SeedData.SeedSet seed, CancellationToken ct);
    Task<SeedReport> UnseedAsync(SeedData.SeedSet seed, CancellationToken ct);
}

public sealed record SeedReport(int Created, int Updated, int Deleted);
