using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ActivityService.Migrations
{
    /// <inheritdoc />
    public partial class CampusAttendanceLocations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "AttendanceLatitude",
                table: "CampusBookingLayout",
                type: "float",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "AttendanceLongitude",
                table: "CampusBookingLayout",
                type: "float",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AttendanceLatitude",
                table: "CampusBookingLayout");

            migrationBuilder.DropColumn(
                name: "AttendanceLongitude",
                table: "CampusBookingLayout");
        }
    }
}
