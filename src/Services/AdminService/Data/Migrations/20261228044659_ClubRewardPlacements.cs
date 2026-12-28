using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdminService.Data.Migrations
{
    /// <inheritdoc />
    public partial class ClubRewardPlacements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ActivityClubRewards",
                columns: table => new
                {
                    ActivityId = table.Column<int>(type: "int", nullable: false),
                    RewardId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClubId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ActivityClubRewards", x => new { x.ActivityId, x.RewardId });
                    table.ForeignKey(
                        name: "FK_ActivityClubRewards_ClubRewards_RewardId",
                        column: x => x.RewardId,
                        principalTable: "ClubRewards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ClubTenureRewards",
                columns: table => new
                {
                    ClubId = table.Column<int>(type: "int", nullable: false),
                    RewardId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Months = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClubTenureRewards", x => new { x.ClubId, x.RewardId });
                    table.CheckConstraint("CK_ClubTenureReward_Months", "[Months] BETWEEN 1 AND 120");
                    table.ForeignKey(
                        name: "FK_ClubTenureRewards_ClubRewards_RewardId",
                        column: x => x.RewardId,
                        principalTable: "ClubRewards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ActivityClubRewards_RewardId",
                table: "ActivityClubRewards",
                column: "RewardId");

            migrationBuilder.CreateIndex(
                name: "IX_ClubTenureRewards_RewardId",
                table: "ClubTenureRewards",
                column: "RewardId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ActivityClubRewards");

            migrationBuilder.DropTable(
                name: "ClubTenureRewards");
        }
    }
}
