using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdminService.Data.Migrations
{
    /// <inheritdoc />
    public partial class AchievementMissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AchievementMissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Version = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CampusCode = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    ClubId = table.Column<int>(type: "int", nullable: false),
                    SemesterCode = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: true),
                    SemesterId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Title = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Target = table.Column<int>(type: "int", nullable: false),
                    TenureClubId = table.Column<int>(type: "int", nullable: true),
                    TenureClubName = table.Column<string>(type: "nvarchar(250)", maxLength: 250, nullable: true),
                    ActivitiesJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    RewardId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Published = table.Column<bool>(type: "bit", nullable: false),
                    CreatedBy = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AchievementMissions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AchievementMissions_ClubRewards_RewardId",
                        column: x => x.RewardId,
                        principalTable: "ClubRewards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AchievementMissionAwards",
                columns: table => new
                {
                    MissionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    ReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AwardedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AchievementMissionAwards", x => new { x.MissionId, x.UserId });
                    table.ForeignKey(
                        name: "FK_AchievementMissionAwards_AchievementMissions_MissionId",
                        column: x => x.MissionId,
                        principalTable: "AchievementMissions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AchievementMissionAwards_ClubRewardRedemptions_ReceiptId",
                        column: x => x.ReceiptId,
                        principalTable: "ClubRewardRedemptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AchievementMissionAwards_ReceiptId",
                table: "AchievementMissionAwards",
                column: "ReceiptId");

            migrationBuilder.CreateIndex(
                name: "IX_AchievementMissionAwards_UserId",
                table: "AchievementMissionAwards",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_AchievementMissions_CampusCode_ClubId_Published",
                table: "AchievementMissions",
                columns: new[] { "CampusCode", "ClubId", "Published" });

            migrationBuilder.CreateIndex(
                name: "IX_AchievementMissions_RewardId",
                table: "AchievementMissions",
                column: "RewardId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AchievementMissionAwards");

            migrationBuilder.DropTable(
                name: "AchievementMissions");
        }
    }
}
