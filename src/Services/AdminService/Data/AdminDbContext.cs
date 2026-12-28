using Microsoft.EntityFrameworkCore;
using ClubReportHub.Shared.Data;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AdminService.Data;

public sealed class AdminDbContext(DbContextOptions<AdminDbContext> options) : DbContext(options)
{
    public DbSet<AuditRecord> AuditRecords => Set<AuditRecord>();
    public DbSet<SelfDeclaration> SelfDeclarations => Set<SelfDeclaration>();
    public DbSet<SemesterBenchmarkConfig> SemesterBenchmarkConfigs => Set<SemesterBenchmarkConfig>();
    public DbSet<BonusMatrixNode> BonusMatrixNodes => Set<BonusMatrixNode>();
    public DbSet<Quest> Quests => Set<Quest>();
    public DbSet<QuestParticipant> QuestParticipants => Set<QuestParticipant>();
    public DbSet<QuestCompletionRecord> QuestCompletionRecords => Set<QuestCompletionRecord>();
    public DbSet<XpAnomaly> XpAnomalies => Set<XpAnomaly>();
    public DbSet<XpLedgerEntry> XpLedgerEntries => Set<XpLedgerEntry>();
    public DbSet<PlatformSettings> PlatformSettings => Set<PlatformSettings>();
    public DbSet<Semester> Semesters => Set<Semester>();
    public DbSet<VerificationAssignment> VerificationAssignments => Set<VerificationAssignment>();
    public DbSet<VerifiedContribution> Contributions => Set<VerifiedContribution>();
    public DbSet<ContributionRevision> ContributionRevisions => Set<ContributionRevision>();
    public DbSet<ContributionDecision> ContributionDecisions => Set<ContributionDecision>();
    public DbSet<ContributionUpgradeRequest> ContributionUpgradeRequests => Set<ContributionUpgradeRequest>();
    public DbSet<ExperienceLedgerEffect> ExperienceLedgerEffects => Set<ExperienceLedgerEffect>();
    public DbSet<ExperienceLedgerAllocation> ExperienceLedgerAllocations => Set<ExperienceLedgerAllocation>();
    public DbSet<PrivateContributionEvidence> ContributionEvidence => Set<PrivateContributionEvidence>();
    public DbSet<ManualAttendanceRequest> ManualAttendanceRequests => Set<ManualAttendanceRequest>();
    public DbSet<ExperienceInbox> ExperienceInbox => Set<ExperienceInbox>();
    public DbSet<InvalidatedExperienceSource> InvalidatedExperienceSources => Set<InvalidatedExperienceSource>();
    public DbSet<ApprovedExperiencePolicy> ApprovedExperiencePolicies => Set<ApprovedExperiencePolicy>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<DiscoveryInteraction> DiscoveryInteractions => Set<DiscoveryInteraction>();

    public override int SaveChanges() => SaveChanges(true);
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ValidateAppendOnlyRecords();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }
    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) => SaveChangesAsync(true, cancellationToken);
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ValidateAppendOnlyRecords();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }
    private void ValidateAppendOnlyRecords()
    {
        ClubReportHub.Shared.Experience.RecommendationChangeCapture.Capture(this);
        ChangeTracker.DetectChanges();
        if (ChangeTracker.Entries<ExperienceLedgerEffect>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<RawFundingEntry>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ClubRewardRedemption>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<CampusRewardGrant>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<AchievementMissionAward>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ClubRewardAudit>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ClubCosmeticDefinition>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ClubCosmeticOwnership>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ExperienceLedgerAllocation>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ContributionRevision>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ContributionDecision>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<QuestCompletionRecord>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<ApprovedExperiencePolicy>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<SemesterRosterRevision>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<SemesterRosterRow>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<SemesterRosterImport>().Any(x => x.State is EntityState.Modified or EntityState.Deleted)
            || ChangeTracker.Entries<AcademicCalendarRevision>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Experience ledger, revisions, decisions and approved policies are append-only.");
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProfileAvatarFrame>(entity =>
        {
            entity.ToTable("ProfileAvatarFrames");
            entity.HasKey(row => row.UserId);
            entity.Property(row => row.UserId).ValueGeneratedNever();
            entity.Property(row => row.FrameId).HasMaxLength(36);
            entity.Property(row => row.Version).IsConcurrencyToken();
        });
        CampusRewardModel.Apply(modelBuilder, Database.ProviderName);
        ActivityContestGrantModel.Apply(modelBuilder, Database.ProviderName);
        ClubCreditModel.Apply(modelBuilder, Database.ProviderName);
        ClubRewardPlacementModel.Apply(modelBuilder);
        AchievementMissionModel.Apply(modelBuilder, Database.ProviderName);
        RawFundingModel.Apply(modelBuilder, Database.ProviderName);
        AcademicCalendarModel.Apply(modelBuilder);
        SemesterRosterModel.Apply(modelBuilder);
        VerifiedExperienceModel.Apply(modelBuilder, Database.ProviderName);
        var audit = modelBuilder.Entity<AuditRecord>();
        audit.ToTable("AuditRecords");
        audit.HasKey(record => record.Id);
        audit.Property(record => record.ActorSubjectId).HasMaxLength(200).IsRequired();
        audit.Property(record => record.ActorEmail).HasMaxLength(320);
        audit.Property(record => record.ActorRolesJson).IsRequired();
        audit.Property(record => record.Action).HasMaxLength(100).IsRequired();
        audit.Property(record => record.ResourceType).HasMaxLength(100).IsRequired();
        audit.Property(record => record.ResourceId).HasMaxLength(200);
        audit.Property(record => record.CorrelationId).HasMaxLength(128).IsRequired();
        var timestamp = audit.Property(record => record.TimestampUtc).IsRequired();
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            timestamp.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            timestamp.HasPrecision(7);
        }
        audit.Property(record => record.Outcome).HasMaxLength(30).IsRequired();
        audit.Property(record => record.MetadataJson).IsRequired();
        audit.HasIndex(record => record.TimestampUtc);
        audit.HasIndex(record => new { record.ActorSubjectId, record.TimestampUtc });
        audit.HasIndex(record => new { record.Action, record.TimestampUtc });

        var declaration = modelBuilder.Entity<SelfDeclaration>();
        declaration.ToTable("SelfDeclarations");
        declaration.HasKey(x => x.Id);
        declaration.Property(x => x.Title).HasMaxLength(200).IsRequired();
        declaration.Property(x => x.StudentName).HasMaxLength(150).IsRequired();
        declaration.Property(x => x.StudentEmail).HasMaxLength(320).IsRequired();
        declaration.Property(x => x.Category).HasMaxLength(50).IsRequired();
        declaration.Property(x => x.FinalCategory).HasMaxLength(50);
        declaration.Property(x => x.OrganizationSource).HasMaxLength(150).IsRequired();
        declaration.Property(x => x.EvidenceUrl).HasMaxLength(1000).IsRequired();
        declaration.Property(x => x.EvidenceDescription).HasMaxLength(2000).IsRequired();
        declaration.Property(x => x.RoleProposed).HasMaxLength(50);
        declaration.Property(x => x.CampusCode).HasMaxLength(20).HasDefaultValue(ClubReportHub.Shared.Auth.CampusCodes.Hanoi).IsRequired();
        declaration.Property(x => x.Status).HasMaxLength(30).IsRequired();
        declaration.Property(x => x.ReviewedByName).HasMaxLength(150);
        declaration.Property(x => x.ReviewNote).HasMaxLength(1000);
        declaration.Property(x => x.Tier).HasMaxLength(10);
        declaration.Property(x => x.Role).HasMaxLength(50);
        declaration.Property(x => x.Scale).HasMaxLength(50);
        declaration.Property(x => x.BonusResult).HasMaxLength(50);
        declaration.Property(x => x.RawPoints).HasPrecision(18, 4);

        var createdAt = declaration.Property(x => x.CreatedAtUtc).IsRequired();
        var reviewedAt = declaration.Property(x => x.ReviewedAtUtc);
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            createdAt.HasConversion(new DateTimeOffsetToBinaryConverter());
            reviewedAt.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            createdAt.HasPrecision(7);
            reviewedAt.HasPrecision(7);
        }

        declaration.HasIndex(x => x.StudentId);
        declaration.HasIndex(x => x.Status);
        declaration.HasIndex(x => x.Category);
        declaration.HasIndex(x => x.CampusCode);
        declaration.HasIndex(x => x.CreatedAtUtc);

        var benchmark = modelBuilder.Entity<SemesterBenchmarkConfig>();
        benchmark.ToTable("SemesterBenchmarkConfigs");
        benchmark.HasKey(x => x.Id);
        benchmark.Property(x => x.Version).IsConcurrencyToken();
        benchmark.Property(x => x.ApprovalStatus).HasMaxLength(20);
        benchmark.Property(x => x.Environment).HasMaxLength(20);
        benchmark.Property(x => x.ApprovalBasis).HasMaxLength(1000);
        benchmark.Property(x => x.SemesterCode).HasMaxLength(20).IsRequired();
        benchmark.Property(x => x.AcademicYear).HasMaxLength(20).IsRequired();
        benchmark.Property(x => x.CreatedByName).HasMaxLength(150);
        benchmark.Property(x => x.LockedByName).HasMaxLength(150);

        benchmark.Property(x => x.TauAcademic).HasPrecision(18, 4);
        benchmark.Property(x => x.TauResearch).HasPrecision(18, 4);
        benchmark.Property(x => x.TauGlobal).HasPrecision(18, 4);
        benchmark.Property(x => x.TauCultureSports).HasPrecision(18, 4);
        benchmark.Property(x => x.TauCommunity).HasPrecision(18, 4);
        benchmark.Property(x => x.TauEntrepreneurship).HasPrecision(18, 4);
        benchmark.Property(x => x.TauRealWorldWork).HasPrecision(18, 4);

        benchmark.Property(x => x.ThresholdStarter).HasPrecision(18, 4);
        benchmark.Property(x => x.ThresholdPractitioner).HasPrecision(18, 4);
        benchmark.Property(x => x.ThresholdLeader).HasPrecision(18, 4);
        benchmark.Property(x => x.MinPillarScoreAllRounder).HasPrecision(18, 4);
        benchmark.Property(x => x.MinJAllRounder).HasPrecision(18, 4);

        var benchmarkCreated = benchmark.Property(x => x.CreatedAtUtc).IsRequired();
        var benchmarkLocked = benchmark.Property(x => x.LockedAtUtc);
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            benchmarkCreated.HasConversion(new DateTimeOffsetToBinaryConverter());
            benchmarkLocked.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            benchmarkCreated.HasPrecision(7);
            benchmarkLocked.HasPrecision(7);
        }

        benchmark.HasIndex(x => x.SemesterCode).IsUnique();
        benchmark.HasIndex(x => x.IsActive);

        var node = modelBuilder.Entity<BonusMatrixNode>();
        node.ToTable("BonusMatrixNodes");
        node.HasKey(x => x.Id);
        node.Property(x => x.Position).IsRequired();
        node.Property(x => x.Label).HasMaxLength(60).IsRequired();
        node.Property(x => x.Multiplier).IsRequired();

        var nodeCreated = node.Property(x => x.CreatedAtUtc).IsRequired();
        var nodeUpdated = node.Property(x => x.UpdatedAtUtc).IsRequired();
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            nodeCreated.HasConversion(new DateTimeOffsetToBinaryConverter());
            nodeUpdated.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            nodeCreated.HasPrecision(7);
            nodeUpdated.HasPrecision(7);
        }

        node.HasIndex(x => x.Position).IsUnique();

        var quest = modelBuilder.Entity<Quest>();
        quest.ToTable("Quests");
        quest.HasKey(x => x.Id);
        quest.Property(x => x.Title).HasMaxLength(120).IsRequired();
        quest.Property(x => x.Description).HasMaxLength(2000).IsRequired();
        quest.Property(x => x.Category).HasMaxLength(50).IsRequired();
        quest.Property(x => x.Kind).HasMaxLength(50).IsRequired();
        quest.Property(x => x.Scope).HasMaxLength(50).IsRequired();
        quest.Property(x => x.SemesterCode).HasMaxLength(20).IsRequired();
        quest.Property(x => x.CampusCode).HasMaxLength(20).IsRequired();
        quest.Property(x => x.Icon).HasMaxLength(30).IsRequired();
        quest.Property(x => x.Status).HasMaxLength(20).IsRequired();
        quest.Property(x => x.CreatedByName).HasMaxLength(150);

        var questCreated = quest.Property(x => x.CreatedAtUtc).IsRequired();
        var questUpdated = quest.Property(x => x.UpdatedAtUtc).IsRequired();
        var questDeadline = quest.Property(x => x.DeadlineUtc);
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            questCreated.HasConversion(new DateTimeOffsetToBinaryConverter());
            questUpdated.HasConversion(new DateTimeOffsetToBinaryConverter());
            questDeadline.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            questCreated.HasPrecision(7);
            questUpdated.HasPrecision(7);
            questDeadline.HasPrecision(7);
        }

        quest.HasIndex(x => x.SemesterCode);
        quest.HasIndex(x => x.Status);
        quest.HasIndex(x => x.CampusCode);

        quest.HasMany(x => x.Participants)
            .WithOne(x => x.Quest)
            .HasForeignKey(x => x.QuestId)
            .OnDelete(DeleteBehavior.Cascade);

        var participant = modelBuilder.Entity<QuestParticipant>();
        participant.ToTable("QuestParticipants");
        participant.HasKey(x => x.Id);
        participant.Property(x => x.StudentName).HasMaxLength(150).IsRequired();
        participant.Property(x => x.StudentEmail).HasMaxLength(320).IsRequired();
        participant.Property(x => x.CampusCode).HasMaxLength(20).IsRequired();
        participant.Property(x => x.Status).HasMaxLength(20).IsRequired();
        participant.Property(x => x.VerifiedByName).HasMaxLength(150);
        participant.Property(x => x.Note).HasMaxLength(500);

        var partJoined = participant.Property(x => x.JoinedAtUtc).IsRequired();
        var partCompleted = participant.Property(x => x.CompletedAtUtc);
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            partJoined.HasConversion(new DateTimeOffsetToBinaryConverter());
            partCompleted.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            partJoined.HasPrecision(7);
            partCompleted.HasPrecision(7);
        }

        participant.HasIndex(x => new { x.QuestId, x.StudentUserId }).IsUnique();
        participant.Property(x => x.Version).IsConcurrencyToken();
        participant.Property(x => x.LinkedContributionIdsJson).HasDefaultValue("[]");
        modelBuilder.Entity<Quest>().Property(x => x.Version).IsConcurrencyToken();
        modelBuilder.Entity<QuestCompletionRecord>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.ParticipantId, x.CriteriaVersion, x.LedgerRevision }).IsUnique();
            entity.HasOne<QuestParticipant>().WithMany().HasForeignKey(x => x.ParticipantId).OnDelete(DeleteBehavior.Restrict);
            if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
                entity.Property(x => x.RecordedAt).HasConversion(new DateTimeOffsetToBinaryConverter());
        });
        participant.HasIndex(x => x.StudentUserId);

        var anomaly = modelBuilder.Entity<XpAnomaly>();
        anomaly.ToTable("XpAnomalies");
        anomaly.HasKey(x => x.Id);
        anomaly.Property(x => x.Title).HasMaxLength(200).IsRequired();
        anomaly.Property(x => x.Severity).HasMaxLength(20).IsRequired();
        anomaly.Property(x => x.Status).HasMaxLength(20).IsRequired();
        anomaly.Property(x => x.Club).HasMaxLength(150).IsRequired();
        anomaly.Property(x => x.Student).HasMaxLength(150).IsRequired();
        anomaly.Property(x => x.Source).HasMaxLength(100).IsRequired();
        anomaly.Property(x => x.Evidence).HasMaxLength(2000).IsRequired();
        anomaly.Property(x => x.SemesterCode).HasMaxLength(20).IsRequired();
        anomaly.Property(x => x.CampusCode).HasMaxLength(20).IsRequired();
        anomaly.Property(x => x.Decision).HasMaxLength(30);
        anomaly.Property(x => x.Reason).HasMaxLength(1500);
        anomaly.Property(x => x.ResolvedByName).HasMaxLength(150);

        var anomCreated = anomaly.Property(x => x.CreatedAtUtc).IsRequired();
        var anomUpdated = anomaly.Property(x => x.UpdatedAtUtc).IsRequired();
        var anomResolved = anomaly.Property(x => x.ResolvedAtUtc);
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            anomCreated.HasConversion(new DateTimeOffsetToBinaryConverter());
            anomUpdated.HasConversion(new DateTimeOffsetToBinaryConverter());
            anomResolved.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            anomCreated.HasPrecision(7);
            anomUpdated.HasPrecision(7);
            anomResolved.HasPrecision(7);
        }

        anomaly.HasIndex(x => x.Status);
        anomaly.HasIndex(x => x.Severity);
        anomaly.HasIndex(x => x.SemesterCode);
        anomaly.HasIndex(x => x.CampusCode);

        var ledger = modelBuilder.Entity<XpLedgerEntry>();
        ledger.ToTable("XpLedgerEntries");
        ledger.HasKey(x => x.Id);
        ledger.Property(x => x.StudentName).HasMaxLength(150).IsRequired();
        ledger.Property(x => x.Type).HasMaxLength(30).IsRequired();
        ledger.Property(x => x.Source).HasMaxLength(150).IsRequired();
        ledger.Property(x => x.Actor).HasMaxLength(150).IsRequired();
        ledger.Property(x => x.Reason).HasMaxLength(1500).IsRequired();
        ledger.Property(x => x.PillarCategory).HasMaxLength(50).IsRequired();
        ledger.Property(x => x.SemesterCode).HasMaxLength(20).IsRequired();
        ledger.Property(x => x.CampusCode).HasMaxLength(20).IsRequired();

        var ledgerCreated = ledger.Property(x => x.CreatedAtUtc).IsRequired();
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            ledgerCreated.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            ledgerCreated.HasPrecision(7);
        }

        ledger.HasIndex(x => x.StudentUserId);
        ledger.HasIndex(x => x.SemesterCode);
        ledger.HasIndex(x => x.CampusCode);
        ledger.HasIndex(x => x.CreatedAtUtc);

        var settings = modelBuilder.Entity<PlatformSettings>();
        settings.ToTable("PlatformSettings");
        settings.HasKey(x => x.Id);
        settings.Property(x => x.GoogleDomain).HasMaxLength(253).IsRequired();
        settings.Property(x => x.TimetableUrl).HasMaxLength(2000);
        settings.Property(x => x.Digest).HasMaxLength(30).IsRequired();
        settings.Property(x => x.UpdatedBy).HasMaxLength(150);
        var settingsUpdated = settings.Property(x => x.UpdatedAtUtc).IsRequired();
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            settingsUpdated.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            settingsUpdated.HasPrecision(7);
        }

        var semester = modelBuilder.Entity<Semester>();
        semester.ToTable("Semesters");
        semester.HasKey(x => x.Id);
        semester.Property(x => x.SemesterCode).HasMaxLength(30).IsRequired();
        semester.Property(x => x.Label).HasMaxLength(100);
        semester.Property(x => x.AcademicYear).HasMaxLength(30).IsRequired();
        var semesterStart = semester.Property(x => x.StartDate);
        var semesterEnd = semester.Property(x => x.EndDate);
        var semesterCreated = semester.Property(x => x.CreatedAtUtc).IsRequired();
        var semesterUpdated = semester.Property(x => x.UpdatedAtUtc);
        if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            semesterStart.HasConversion(new DateTimeOffsetToBinaryConverter());
            semesterEnd.HasConversion(new DateTimeOffsetToBinaryConverter());
            semesterCreated.HasConversion(new DateTimeOffsetToBinaryConverter());
            semesterUpdated.HasConversion(new DateTimeOffsetToBinaryConverter());
        }
        else
        {
            semesterStart.HasPrecision(7);
            semesterEnd.HasPrecision(7);
            semesterCreated.HasPrecision(7);
            semesterUpdated.HasPrecision(7);
        }
        semester.HasIndex(x => x.SemesterCode).IsUnique();
        semester.HasIndex(x => x.IsActive);
    }
}

