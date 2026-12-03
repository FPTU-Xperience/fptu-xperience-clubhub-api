using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AdminService.Data.Migrations
{
    /// <inheritdoc />
    public partial class CampusConditionalRewards : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CampusRewards",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CampusCode = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    SemesterId = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    Condition = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    ActivityId = table.Column<int>(type: "int", nullable: true),
                    QuestId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FromRank = table.Column<int>(type: "int", nullable: true),
                    ToRank = table.Column<int>(type: "int", nullable: true),
                    Stock = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CampusRewards", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CampusRewards_ClubRewards_Id",
                        column: x => x.Id,
                        principalTable: "ClubRewards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CampusRewardGrants",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RewardId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    ReceiptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ProofJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    AwardedAt = table.Column<DateTimeOffset>(type: "datetimeoffset(7)", precision: 7, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CampusRewardGrants", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CampusRewardGrants_CampusRewards_RewardId",
                        column: x => x.RewardId,
                        principalTable: "CampusRewards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CampusRewardGrants_ClubRewardRedemptions_ReceiptId",
                        column: x => x.ReceiptId,
                        principalTable: "ClubRewardRedemptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CampusRewardGrants_ReceiptId",
                table: "CampusRewardGrants",
                column: "ReceiptId");

            migrationBuilder.CreateIndex(
                name: "IX_CampusRewardGrants_RewardId_UserId",
                table: "CampusRewardGrants",
                columns: new[] { "RewardId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CampusRewards_CampusCode_SemesterId",
                table: "CampusRewards",
                columns: new[] { "CampusCode", "SemesterId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CampusRewardGrants");

            migrationBuilder.DropTable(
                name: "CampusRewards");
        }
    }
}
