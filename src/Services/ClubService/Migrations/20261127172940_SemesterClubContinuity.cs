using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClubService.Migrations
{
    /// <inheritdoc />
    public partial class SemesterClubContinuity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PausedAtUtc",
                table: "Clubs",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PausedReason",
                table: "Clubs",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ClubRolloverPreview",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClubId = table.Column<int>(type: "int", nullable: false),
                    ActorId = table.Column<int>(type: "int", nullable: false),
                    FromSemesterId = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ToSemesterId = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    SourceFingerprint = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    SnapshotJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClubRolloverPreview", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClubRolloverPreview_Clubs_ClubId",
                        column: x => x.ClubId,
                        principalTable: "Clubs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClubSemesterTransition",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClubId = table.Column<int>(type: "int", nullable: false),
                    TargetSemesterKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FromSemesterId = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ToSemesterId = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ActorId = table.Column<int>(type: "int", nullable: false),
                    CommittedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    SnapshotJson = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClubSemesterTransition", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClubSemesterTransition_Clubs_ClubId",
                        column: x => x.ClubId,
                        principalTable: "Clubs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ClubEmergencyNomination",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClubId = table.Column<int>(type: "int", nullable: false),
                    PauseTransitionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    StudentName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    SemesterId = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    RosterVersion = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    ProposedBy = table.Column<int>(type: "int", nullable: false),
                    ProposedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    DecidedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    Reason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClubEmergencyNomination", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClubEmergencyNomination_ClubSemesterTransition_PauseTransitionId",
                        column: x => x.PauseTransitionId,
                        principalTable: "ClubSemesterTransition",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ClubEmergencyNomination_Clubs_ClubId",
                        column: x => x.ClubId,
                        principalTable: "Clubs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ClubEmergencyNomination_ClubId",
                table: "ClubEmergencyNomination",
                column: "ClubId",
                unique: true,
                filter: "[Status] = 'PENDING'");

            migrationBuilder.CreateIndex(
                name: "IX_ClubEmergencyNomination_PauseTransitionId",
                table: "ClubEmergencyNomination",
                column: "PauseTransitionId");

            migrationBuilder.CreateIndex(
                name: "IX_ClubEmergencyNomination_UserId_Status",
                table: "ClubEmergencyNomination",
                columns: new[] { "UserId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_ClubRolloverPreview_ClubId_CreatedAtUtc",
                table: "ClubRolloverPreview",
                columns: new[] { "ClubId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ClubSemesterTransition_ClubId_TargetSemesterKey",
                table: "ClubSemesterTransition",
                columns: new[] { "ClubId", "TargetSemesterKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClubEmergencyNomination");

            migrationBuilder.DropTable(
                name: "ClubRolloverPreview");

            migrationBuilder.DropTable(
                name: "ClubSemesterTransition");

            migrationBuilder.DropColumn(
                name: "PausedAtUtc",
                table: "Clubs");

            migrationBuilder.DropColumn(
                name: "PausedReason",
                table: "Clubs");
        }
    }
}
