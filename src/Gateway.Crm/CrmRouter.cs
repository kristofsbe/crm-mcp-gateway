using Gateway.Domain;

namespace Gateway.Crm;

/// <summary>Routes a prefixed ID to its adapter, and fans customer search out to all of them (BR10).</summary>
public sealed class CrmRouter(IEnumerable<ICrmAdapter> adapters)
{
    private readonly Dictionary<string, ICrmAdapter> _byPrefix = adapters.ToDictionary(a => a.Prefix);

    public IReadOnlySet<string> Connected => _byPrefix.Keys.ToHashSet();

    public ICrmAdapter For(CrmId id) => _byPrefix[id.Crm];

    /// <summary>Searches every CRM in parallel. A CRM that fails is reported, not fatal.</summary>
    public async Task<(IReadOnlyList<Customer> Customers, IReadOnlyList<string> Unavailable)> FindCustomersAsync(
        string query, int max, CancellationToken ct)
    {
        var searches = _byPrefix.Values.Select(async a =>
        {
            try { return (a.Prefix, Found: await a.FindCustomersAsync(query, max, ct)); }
            catch (CrmUnavailableException) { return (a.Prefix, Found: (IReadOnlyList<Customer>?)null); }
        });
        var results = await Task.WhenAll(searches);

        var customers = results
            .Where(r => r.Found is not null)
            .SelectMany(r => r.Found!)
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .Take(max)
            .ToList();
        var unavailable = results.Where(r => r.Found is null).Select(r => r.Prefix).Order().ToList();
        return (customers, unavailable);
    }
}
