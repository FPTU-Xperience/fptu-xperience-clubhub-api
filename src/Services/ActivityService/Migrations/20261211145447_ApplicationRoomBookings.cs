using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ActivityService.Migrations
{
    /// <inheritdoc />
    public partial class ApplicationRoomBookings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey("FK_ActivityBooking_Sessions_SessionId", "ActivityBooking");
            migrationBuilder.DropIndex("IX_ActivityBooking_SessionId", "ActivityBooking");

            migrationBuilder.AlterColumn<int>(
                name: "SessionId",
                table: "ActivityBooking",
                type: "int",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "int");

            migrationBuilder.CreateIndex("IX_ActivityBooking_SessionId", "ActivityBooking", "SessionId");
            migrationBuilder.AddForeignKey(
                name: "FK_ActivityBooking_Sessions_SessionId",
                table: "ActivityBooking",
                column: "SessionId",
                principalTable: "Sessions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddColumn<int>(
                name: "ActivityId",
                table: "ActivityBooking",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApplicationClubName",
                table: "ActivityBooking",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ApplicationId",
                table: "ActivityBooking",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ApplicationRevision",
                table: "ActivityBooking",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApplicationTitle",
                table: "ActivityBooking",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ActivityBooking_ActivityId",
                table: "ActivityBooking",
                column: "ActivityId");

            migrationBuilder.CreateIndex(
                name: "IX_ActivityBooking_ApplicationId_ApplicationRevision",
                table: "ActivityBooking",
                columns: new[] { "ApplicationId", "ApplicationRevision" },
                unique: true,
                filter: "[ApplicationId] IS NOT NULL AND [ApplicationRevision] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ActivityBooking_Source",
                table: "ActivityBooking",
                sql: "(SessionId IS NOT NULL OR ApplicationId IS NOT NULL) AND ((ApplicationId IS NULL AND ApplicationRevision IS NULL) OR (ApplicationId IS NOT NULL AND ApplicationRevision IS NOT NULL))");

            migrationBuilder.AddForeignKey(
                name: "FK_ActivityBooking_Activities_ActivityId",
                table: "ActivityBooking",
                column: "ActivityId",
                principalTable: "Activities",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ActivityBooking_ActivityApplication_ApplicationId",
                table: "ActivityBooking",
                column: "ApplicationId",
                principalTable: "ActivityApplication",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [ActivityBooking] WHERE [SessionId] IS NULL)
                    THROW 51000, 'Application bookings without sessions must be archived before rollback.', 1;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_ActivityBooking_Activities_ActivityId",
                table: "ActivityBooking");

            migrationBuilder.DropForeignKey(
                name: "FK_ActivityBooking_ActivityApplication_ApplicationId",
                table: "ActivityBooking");

            migrationBuilder.DropIndex(
                name: "IX_ActivityBooking_ActivityId",
                table: "ActivityBooking");

            migrationBuilder.DropIndex(
                name: "IX_ActivityBooking_ApplicationId_ApplicationRevision",
                table: "ActivityBooking");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ActivityBooking_Source",
                table: "ActivityBooking");

            migrationBuilder.DropColumn(
                name: "ActivityId",
                table: "ActivityBooking");

            migrationBuilder.DropColumn(
                name: "ApplicationClubName",
                table: "ActivityBooking");

            migrationBuilder.DropColumn(
                name: "ApplicationId",
                table: "ActivityBooking");

            migrationBuilder.DropColumn(
                name: "ApplicationRevision",
                table: "ActivityBooking");

            migrationBuilder.DropColumn(
                name: "ApplicationTitle",
                table: "ActivityBooking");

            migrationBuilder.DropForeignKey("FK_ActivityBooking_Sessions_SessionId", "ActivityBooking");
            migrationBuilder.DropIndex("IX_ActivityBooking_SessionId", "ActivityBooking");

            migrationBuilder.AlterColumn<int>(
                name: "SessionId",
                table: "ActivityBooking",
                type: "int",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "int",
                oldNullable: true);

            migrationBuilder.CreateIndex("IX_ActivityBooking_SessionId", "ActivityBooking", "SessionId");
            migrationBuilder.AddForeignKey(
                name: "FK_ActivityBooking_Sessions_SessionId",
                table: "ActivityBooking",
                column: "SessionId",
                principalTable: "Sessions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }
    }
}
