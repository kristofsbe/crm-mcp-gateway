using Gateway.Crm.SeedData;
using Gateway.Domain;

namespace Gateway.Crm.InMemory;

/// <summary>
/// A demo CRM in memory, loaded from the seed set, so the whole gateway runs without keys.
/// It stores raw records with fields the canonical model doesn't have, and maps like a real adapter.
/// </summary>
public sealed class InMemoryCrm : ICrmAdapter
{
    private static readonly HashSet<string> OpenStatuses = new(StringComparer.OrdinalIgnoreCase) { "New", "In progress", "On hold" };

    private readonly object _lock = new();
    private readonly Dictionary<string, SeedCustomer> _customers;
    private readonly Dictionary<string, SeedCase> _cases;
    private readonly Dictionary<string, List<(Guid ActionId, string Id, SeedActivity Activity)>> _written = [];

    public InMemoryCrm(string prefix, SeedSet seed)
    {
        Prefix = prefix;
        _customers = seed.Customers.ToDictionary(c => LocalId(c.SeedId));
        _cases = seed.Cases.ToDictionary(c => LocalId(c.SeedId));
    }

    public string Prefix { get; }

    /// <summary>What a real CRM would return as the record ID.</summary>
    public string LocalId(string seedId) =>
        Prefix == "d365" ? SeedSet.StableGuid(seedId).ToString() : seedId.ToLowerInvariant();

    public Task<IReadOnlyList<Customer>> FindCustomersAsync(string query, int max, CancellationToken ct)
    {
        var q = query.Trim();
        IReadOnlyList<Customer> found = _customers
            .Where(kv => kv.Value.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)
                      || (kv.Value.Account?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                      || kv.Value.City.Equals(q, StringComparison.OrdinalIgnoreCase))
            .Take(max)
            .Select(kv => MapCustomer(kv.Key, kv.Value))
            .ToList();
        return Task.FromResult(found);
    }

    public Task<IReadOnlyList<Case>?> ListOpenCasesAsync(string customerId, CancellationToken ct)
    {
        if (!_customers.TryGetValue(customerId, out var customer)) return Task.FromResult<IReadOnlyList<Case>?>(null);
        IReadOnlyList<Case> open = _cases
            .Where(kv => kv.Value.Customer == customer.SeedId && OpenStatuses.Contains(kv.Value.Status))
            .OrderByDescending(kv => kv.Value.CreatedOn)
            .Select(kv => MapCase(kv.Key, kv.Value))
            .ToList();
        return Task.FromResult<IReadOnlyList<Case>?>(open);
    }

    public Task<CaseDetail?> GetCaseAsync(string caseId, CancellationToken ct)
    {
        if (!_cases.TryGetValue(caseId, out var c)) return Task.FromResult<CaseDetail?>(null);
        var customerId = LocalId(c.Customer);
        List<Activity> activities;
        lock (_lock)
        {
            var written = _written.GetValueOrDefault(caseId)?.Select(w => w.Activity) ?? [];
            activities = c.Activities.Concat(written)
                .OrderByDescending(a => a.CreatedOn)
                .Take(10)
                .Select(a => MapActivity(caseId, a))
                .ToList();
        }
        return Task.FromResult<CaseDetail?>(new CaseDetail(MapCase(caseId, c), MapCustomer(customerId, _customers[customerId]), activities));
    }

    public Task<CrmRecord> AddNoteAsync(string caseId, string text, Guid actionId, CancellationToken ct) =>
        Task.FromResult(Write(caseId, actionId, new SeedActivity("note", DateTimeOffset.UtcNow, "Note", text)));

    public Task<CrmRecord> AddTaskAsync(string caseId, string subject, DateOnly dueOn, Guid actionId, CancellationToken ct) =>
        Task.FromResult(Write(caseId, actionId, new SeedActivity("task", DateTimeOffset.UtcNow, subject, $"Due {dueOn:yyyy-MM-dd}")));

    /// <summary>Activities written through the gateway, for tests and the demo.</summary>
    public IReadOnlyList<SeedActivity> WrittenTo(string caseId)
    {
        lock (_lock) return _written.GetValueOrDefault(caseId)?.Select(w => w.Activity).ToList() ?? [];
    }

    private CrmRecord Write(string caseId, Guid actionId, SeedActivity activity)
    {
        if (!_cases.ContainsKey(caseId)) throw new KeyNotFoundException($"Case {caseId} not found.");
        lock (_lock)
        {
            var list = _written.TryGetValue(caseId, out var l) ? l : _written[caseId] = [];
            var existing = list.FirstOrDefault(w => w.ActionId == actionId);
            if (existing.Id is not null) return new CrmRecord(existing.Id, null);
            var id = actionId.ToString();
            list.Add((actionId, id, activity));
            return new CrmRecord(id, null);
        }
    }

    // Mapping: only canonical fields are copied. Street, IBAN, birth date and cost stay behind.

    private Customer MapCustomer(string id, SeedCustomer c) => new(
        $"{Prefix}:{id}",
        c.Account is null ? c.FullName : $"{c.FullName} ({c.Account})",
        c.City, c.Phone, c.Email, c.Vulnerable, Prefix);

    private Case MapCase(string id, SeedCase c) => new(
        $"{Prefix}:{id}", $"{Prefix}:{LocalId(c.Customer)}", c.Number, c.Title, c.Status, c.Priority,
        c.Category, c.CreatedOn, new Untrusted(c.Description));

    private Activity MapActivity(string caseId, SeedActivity a) => new(
        $"{Prefix}:{caseId}", Enum.Parse<ActivityKind>(a.Kind, ignoreCase: true), a.CreatedOn, a.Subject, new Untrusted(a.Body));
}
