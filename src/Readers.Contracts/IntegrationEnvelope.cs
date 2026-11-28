using System.Text.Json;

namespace soft.square.net.Readers.Contracts;

/// <summary>
/// The platform's integration envelope as it arrives from the broker. This is Readers' own copy: the two sides share the
/// JSON (web defaults, camelCase), never a type.
/// </summary>
public sealed record IntegrationEnvelope(
    Guid Id,
    string Type,
    string TenantId,
    string Subject,
    DateTimeOffset OccurredAt,
    string CorrelationId,
    string Source,
    JsonElement Data,
    string? OrgId = null,
    string? UnitPath = null)
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);

    public byte[] ToUtf8Bytes() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);

    public static IntegrationEnvelope Parse(ReadOnlySpan<byte> utf8) =>
        JsonSerializer.Deserialize<IntegrationEnvelope>(utf8, JsonOptions)
        ?? throw new JsonException("Empty integration envelope.");

    public static IntegrationEnvelope Create(string type, string tenantId, string subject, object data,
        DateTimeOffset? occurredAt = null, Guid? id = null)
    {
        var eventId = id ?? Guid.NewGuid();
        return new IntegrationEnvelope(eventId, type, tenantId, subject, occurredAt ?? DateTimeOffset.UtcNow,
            eventId.ToString("n"), ReaderEventTypes.Source, JsonSerializer.SerializeToElement(data, data.GetType(), JsonOptions));
    }
}
