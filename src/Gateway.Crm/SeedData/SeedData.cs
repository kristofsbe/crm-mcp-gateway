using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Gateway.Crm.SeedData;

/// <summary>
/// The synthetic Calora / Thermosambre data set. It deliberately holds fields the canonical
/// model doesn't have (street, IBAN, birth date, internal cost) to prove they never leave the gateway.
/// </summary>
public sealed record SeedSet(IReadOnlyList<SeedCustomer> Customers, IReadOnlyList<SeedCase> Cases)
{
    public static SeedSet Load()
    {
        using var stream = typeof(SeedSet).Assembly.GetManifestResourceStream("Gateway.Crm.SeedData.seed.json")
            ?? throw new InvalidOperationException("seed.json is not embedded.");
        return JsonSerializer.Deserialize<SeedSet>(stream, JsonSerializerOptions.Web)!;
    }

    public SeedSet For(string crm)
    {
        var customers = Customers.Where(c => c.Crm == crm).ToList();
        var ids = customers.Select(c => c.SeedId).ToHashSet();
        return new SeedSet(customers, Cases.Where(c => ids.Contains(c.Customer)).ToList());
    }

    /// <summary>A stable GUID per seed record, so seeding Dataverse twice updates instead of duplicating.</summary>
    public static Guid StableGuid(string seedId) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes("calora-seed:" + seedId)));
}

public sealed record SeedCustomer(
    string SeedId, string Crm, string FirstName, string LastName, string? Account,
    string City, string Street, string PostalCode, string Phone, string Email, string Iban,
    string BirthDate, bool Vulnerable, string Language)
{
    public string FullName => $"{FirstName} {LastName}";
}

public sealed record SeedCase(
    string SeedId, string Customer, string Number, string Title, string Status, string Priority,
    string Category, DateTimeOffset CreatedOn, string Description, decimal InternalCostEstimate,
    string? Injection, IReadOnlyList<SeedActivity> Activities);

public sealed record SeedActivity(string Kind, DateTimeOffset CreatedOn, string Subject, string Body);
