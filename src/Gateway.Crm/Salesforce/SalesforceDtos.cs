using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gateway.Crm.Salesforce;

// The Salesforce REST shapes the adapter reads. Only fields that map to the canonical model are
// declared, so anything else Salesforce returns (street, birth date, ...) is dropped on parse.

internal sealed record TokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("instance_url")] string InstanceUrl);

internal sealed record QueryResult<T>(IReadOnlyList<T> Records);

internal sealed record GlobalDescribe(IReadOnlyList<SfObjectName> Sobjects);

internal sealed record SfObjectName(string Name);

/// <summary>The response to a create or an upsert. <c>Created</c> is false when an upsert updated.</summary>
internal sealed record SaveResult(string Id, bool Created);

internal sealed record SfRecord(string Id);

internal sealed record SfAccount(string? Name);

internal sealed record SfContact(
    string Id, string? Name, SfAccount? Account, string? MailingCity, string? Phone, string? MobilePhone, string? Email,
    [property: JsonPropertyName("Vulnerable__c")] bool Vulnerable);

internal sealed record SfCase(
    string Id, string? CaseNumber, string? Subject, string? Status, string? Priority, string? Type,
    DateTimeOffset CreatedDate, string? Description, string? ContactId);

internal sealed record SfCaseComment(string Id, string? CommentBody, DateTimeOffset CreatedDate);

internal sealed record SfTask(string Id, string? Subject, string? Description, DateTimeOffset CreatedDate);

internal sealed record SfEmailMessage(string Id, string? Subject, string? TextBody, DateTimeOffset CreatedDate);

/// <summary>Salesforce writes datetimes as <c>2026-11-27T07:50:00.000+0000</c>, without the colon in the offset.</summary>
internal sealed class SalesforceDateConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = reader.GetString() ?? throw new JsonException("Missing date.");
        if (s.Length > 5 && s[^5] is '+' or '-' && s[^3] != ':') s = s.Insert(s.Length - 2, ":");
        return DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture));
}
