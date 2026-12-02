using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdminService.Migrations
{
    /// <inheritdoc />
    public partial class ActivityContestPrizes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ActivityContestGrants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ActivityId = table.Column<int>(type: "int", nullable: false),
                    ClubId = table.Column<int>(type: "int", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    Rank = table.Column<int>(type: "int", nullable: false),
                    ContestVersion = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RewardId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AlreadyOwned = table.Column<bool>(type: "bit", nullable: false),
                    AwardedAt = table.Column<DateTimeOffset>(type: "datetimeoffset(7)", precision: 7, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ActivityContestGrants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ActivityContestGrants_ClubRewardRedemptions_ReceiptId",
                        column: x => x.ReceiptId,
                        principalTable: "ClubRewardRedemptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ActivityContestGrants_ActivityId_UserId_RewardId",
                table: "ActivityContestGrants",
                columns: new[] { "ActivityId", "UserId", "RewardId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ActivityContestGrants_ReceiptId",
                table: "ActivityContestGrants",
                column: "ReceiptId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ActivityContestGrants");
        }
    }
}
