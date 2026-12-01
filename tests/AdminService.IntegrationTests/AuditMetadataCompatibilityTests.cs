using AdminService.Auditing;
using AdminService.Data;

namespace AdminService.IntegrationTests;

public sealed class AuditMetadataCompatibilityTests
{
    [Fact]
    public void DuplicateHistoricalMetadataKeysKeepTheLastValueAsBefore()
    {
        var record = new AuditRecord
        {
            Id = Guid.NewGuid(), ActorSubjectId = "101", ActorRolesJson = "[\"ADMIN\"]",
            Action = "TEST", ResourceType = "Club", CorrelationId = "test", Outcome = "SUCCEEDED",
            MetadataJson = "{\"clubId\":\"old\",\"clubId\":1062}"
        };
        Assert.Equal("1062", EfAuditService.ToAuditEvent(record).Metadata["clubId"]);
    }
}
