using System.Text.Json;
using AdminService.Data;
using AdminService.Errors;
using AdminService.Observability;
using AdminService.Security;

namespace AdminService.Auditing;

public sealed class EfAuditService(
    AdminDbContext dbContext,
    ICurrentActor currentActor,
    ICorrelationContext correlationContext) : IAuditService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<AuditEvent> WriteAsync(
        AuditWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!currentActor.IsAuthenticated || string.IsNullOrWhiteSpace(currentActor.SubjectId))
        {
            throw new OperationForbiddenException("An authenticated actor is required for audit writes.");
        }

        var roles = currentActor.Roles.ToArray();
        var metadata = request.Metadata is null
            ? new Dictionary<string, string?>()
            : new Dictionary<string, string?>(request.Metadata, StringComparer.OrdinalIgnoreCase);
        var record = new AuditRecord
        {
            Id = Guid.NewGuid(),
            ActorSubjectId = currentActor.SubjectId,
            ActorEmail = currentActor.Email,
            ActorRolesJson = JsonSerializer.Serialize(roles, JsonOptions),
            Action = request.Action,
            ResourceType = request.ResourceType,
            ResourceId = request.ResourceId,
            CorrelationId = correlationContext.Id,
            TimestampUtc = DateTimeOffset.UtcNow,
            Outcome = request.Outcome,
            MetadataJson = JsonSerializer.Serialize(metadata, JsonOptions)
        };

        dbContext.AuditRecords.Add(record);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToAuditEvent(record);
    }

    public static AuditEvent ToAuditEvent(AuditRecord record) => new(
        record.Id,
        record.ActorSubjectId,
        record.ActorEmail,
        DeserializeRoles(record.ActorRolesJson),
        record.Action,
        record.ResourceType,
        record.ResourceId,
        record.CorrelationId,
        record.TimestampUtc,
        record.Outcome,
        DeserializeMetadata(record.MetadataJson));

    private static string[] DeserializeRoles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var roles = new List<string>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var value = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    _ => item.GetRawText()
                };

                if (!string.IsNullOrWhiteSpace(value))
                {
                    roles.Add(value);
                }
            }

            return [.. roles];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static Dictionary<string, string?> DeserializeMetadata(string? json)
    {
        var metadata = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return metadata;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return metadata;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                metadata[property.Name] = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => property.Value.GetRawText()
                };
            }
        }
        catch (JsonException)
        {
            return new Dictionary<string, string?>(StringComparer.Ordinal);
        }

        return metadata;
    }
}
