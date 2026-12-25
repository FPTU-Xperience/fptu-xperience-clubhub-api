using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AdminService.Data.Migrations;

[DbContext(typeof(AdminDbContext))]
[Migration("20261226090000_ConsolidateRawFunding")]
public sealed class ConsolidateRawFunding : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            SET XACT_ABORT ON;

            DECLARE @Moved TABLE (
                ClubId int NOT NULL, CampusCode nvarchar(40) NOT NULL, SemesterId nvarchar(40) NOT NULL,
                Granted decimal(18,4) NOT NULL, Available decimal(18,4) NOT NULL,
                Reserved decimal(18,4) NOT NULL, Spent decimal(18,4) NOT NULL,
                PRIMARY KEY (ClubId, CampusCode, SemesterId)
            );
            INSERT @Moved
            SELECT a.ClubId, a.CampusCode, a.SemesterId, a.Granted, a.Available, a.Reserved, a.Spent
            FROM dbo.RawFundingAccount a WITH (TABLOCKX, HOLDLOCK)
            WHERE a.ClubId > 0 AND (
                a.Granted <> 0 OR a.Available <> 0 OR a.Reserved <> 0 OR a.Spent <> 0
                OR EXISTS (SELECT 1 FROM dbo.RawFundingReservation r WHERE r.ClubId = a.ClubId
                    AND r.CampusCode = a.CampusCode AND r.SemesterId = a.SemesterId)
            );

            DECLARE @Totals TABLE (
                CampusCode nvarchar(40) NOT NULL, SemesterId nvarchar(40) NOT NULL,
                Granted decimal(18,4) NOT NULL, Available decimal(18,4) NOT NULL,
                Reserved decimal(18,4) NOT NULL, Spent decimal(18,4) NOT NULL,
                PRIMARY KEY (CampusCode, SemesterId)
            );
            INSERT @Totals
            SELECT CampusCode, SemesterId, SUM(Granted), SUM(Available), SUM(Reserved), SUM(Spent)
            FROM @Moved GROUP BY CampusCode, SemesterId;

            IF EXISTS (
                SELECT 1 FROM dbo.RawFundingAccount a
                JOIN @Totals t ON t.CampusCode = a.CampusCode AND t.SemesterId = a.SemesterId
                CROSS APPLY (
                    SELECT COALESCE(SUM(e.GrantedDelta),0) Granted, COALESCE(SUM(e.AvailableDelta),0) Available,
                        COALESCE(SUM(e.ReservedDelta),0) Reserved, COALESCE(SUM(e.SpentDelta),0) Spent
                    FROM dbo.RawFundingEntry e
                    WHERE e.ClubId = a.ClubId AND e.CampusCode = a.CampusCode AND e.SemesterId = a.SemesterId
                ) book
                WHERE a.Granted <> book.Granted OR a.Available <> book.Available
                    OR a.Reserved <> book.Reserved OR a.Spent <> book.Spent
                    OR a.Granted <> a.Available + a.Reserved + a.Spent
                    OR a.Available < 0 OR a.Reserved < 0 OR a.Spent < 0
            ) THROW 51000, 'Reconcile raw funding balances before consolidating accounts.', 1;

            INSERT dbo.RawFundingAccount (ClubId, CampusCode, SemesterId, Granted, Available, Reserved, Spent, Version)
            SELECT 0, t.CampusCode, t.SemesterId, 0, 0, 0, 0, NEWID() FROM @Totals t
            WHERE NOT EXISTS (SELECT 1 FROM dbo.RawFundingAccount a WHERE a.ClubId = 0
                AND a.CampusCode = t.CampusCode AND a.SemesterId = t.SemesterId);

            DECLARE @Now datetimeoffset(7) = SYSUTCDATETIME();
            DECLARE @Reason nvarchar(1000) = N'Chuyển số dư và các khoản giữ điểm sang quỹ chung của cơ sở.';
            INSERT dbo.RawFundingEntry (Id, ClubId, CampusCode, SemesterId, OperationKey, Kind,
                GrantedDelta, AvailableDelta, ReservedDelta, SpentDelta, ActorId, RecordedAt, Reason)
            SELECT NEWID(), ClubId, CampusCode, SemesterId,
                CONCAT(N'raw-campus-consolidation:out:', CampusCode, N':', SemesterId, N':', ClubId),
                N'POOL_TRANSFER_OUT', -Granted, -Available, -Reserved, -Spent, NULL, @Now, @Reason
            FROM @Moved WHERE Granted <> 0;
            INSERT dbo.RawFundingEntry (Id, ClubId, CampusCode, SemesterId, OperationKey, Kind,
                GrantedDelta, AvailableDelta, ReservedDelta, SpentDelta, ActorId, RecordedAt, Reason)
            SELECT NEWID(), 0, CampusCode, SemesterId,
                CONCAT(N'raw-campus-consolidation:in:', CampusCode, N':', SemesterId),
                N'POOL_TRANSFER_IN', Granted, Available, Reserved, Spent, NULL, @Now, @Reason
            FROM @Totals WHERE Granted <> 0;

            UPDATE a SET Granted = a.Granted + t.Granted, Available = a.Available + t.Available,
                Reserved = a.Reserved + t.Reserved, Spent = a.Spent + t.Spent, Version = NEWID()
            FROM dbo.RawFundingAccount a JOIN @Totals t ON t.CampusCode = a.CampusCode AND t.SemesterId = a.SemesterId
            WHERE a.ClubId = 0;

            UPDATE r SET ClubId = 0, Version = NEWID()
            FROM dbo.RawFundingReservation r JOIN @Moved m ON m.ClubId = r.ClubId
                AND m.CampusCode = r.CampusCode AND m.SemesterId = r.SemesterId;

            UPDATE a SET Granted = 0, Available = 0, Reserved = 0, Spent = 0, Version = NEWID()
            FROM dbo.RawFundingAccount a JOIN @Moved m ON m.ClubId = a.ClubId
                AND m.CampusCode = a.CampusCode AND m.SemesterId = a.SemesterId;

            IF EXISTS (
                SELECT 1 FROM dbo.RawFundingAccount a
                WHERE a.ClubId > 0 AND (a.Granted <> 0 OR a.Available <> 0 OR a.Reserved <> 0 OR a.Spent <> 0)
            ) OR EXISTS (SELECT 1 FROM dbo.RawFundingReservation WHERE ClubId > 0)
                THROW 51001, 'All funding balances and reservations must use the campus account.', 1;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Restore the pre-migration funding database backup to reverse the ledger transfer.");
}
