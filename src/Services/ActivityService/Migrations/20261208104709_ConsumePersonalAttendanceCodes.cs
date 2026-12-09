using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ActivityService.Migrations
{
    /// <inheritdoc />
    public partial class ConsumePersonalAttendanceCodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ParticipantUserId",
                table: "AttendanceQrCodes",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RedeemedAt",
                table: "AttendanceQrCodes",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RedeemedByUserId",
                table: "AttendanceQrCodes",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ParticipantUserId",
                table: "AttendanceQrCodes");

            migrationBuilder.DropColumn(
                name: "RedeemedAt",
                table: "AttendanceQrCodes");

            migrationBuilder.DropColumn(
                name: "RedeemedByUserId",
                table: "AttendanceQrCodes");
        }
    }
}
