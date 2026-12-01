using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SolarGuard.Migrations
{
    /// <inheritdoc />
    public partial class RemoveOperatingModeAndAddMasterLightState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OperatingMode",
                table: "Telemetry");

            migrationBuilder.DropColumn(
                name: "ManualModeTimeoutMinutes",
                table: "DeviceConfigurations");

            migrationBuilder.DropColumn(
                name: "OperatingMode",
                table: "DeviceConfigurations");

            migrationBuilder.AddColumn<bool>(
                name: "MasterLightEnabled",
                table: "Telemetry",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MasterLightEnabled",
                table: "Telemetry");

            migrationBuilder.AddColumn<string>(
                name: "OperatingMode",
                table: "Telemetry",
                type: "TEXT",
                maxLength: 12,
                nullable: false,
                defaultValue: "AUTO");

            migrationBuilder.AddColumn<int>(
                name: "ManualModeTimeoutMinutes",
                table: "DeviceConfigurations",
                type: "INTEGER",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<string>(
                name: "OperatingMode",
                table: "DeviceConfigurations",
                type: "TEXT",
                maxLength: 12,
                nullable: false,
                defaultValue: "AUTO");
        }
    }
}
