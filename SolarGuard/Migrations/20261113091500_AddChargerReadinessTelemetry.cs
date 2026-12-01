using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SolarGuard.Migrations
{
    /// <inheritdoc />
    public partial class AddChargerReadinessTelemetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<double>(
                name: "SolarVoltage",
                table: "Telemetry",
                type: "REAL",
                nullable: true,
                oldClrType: typeof(double),
                oldType: "REAL");

            migrationBuilder.AlterColumn<double>(
                name: "BatteryVoltage",
                table: "Telemetry",
                type: "REAL",
                nullable: true,
                oldClrType: typeof(double),
                oldType: "REAL");

            migrationBuilder.AddColumn<bool>(
                name: "ChargerReady",
                table: "Telemetry",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ChargerState",
                table: "Telemetry",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "unavailable");

            migrationBuilder.AddColumn<bool>(
                name: "ChargingFeedbackAvailable",
                table: "Telemetry",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "VoltageValid",
                table: "Telemetry",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChargerReady",
                table: "Telemetry");

            migrationBuilder.DropColumn(
                name: "ChargerState",
                table: "Telemetry");

            migrationBuilder.DropColumn(
                name: "ChargingFeedbackAvailable",
                table: "Telemetry");

            migrationBuilder.DropColumn(
                name: "VoltageValid",
                table: "Telemetry");

            migrationBuilder.AlterColumn<double>(
                name: "SolarVoltage",
                table: "Telemetry",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0,
                oldClrType: typeof(double),
                oldType: "REAL",
                oldNullable: true);

            migrationBuilder.AlterColumn<double>(
                name: "BatteryVoltage",
                table: "Telemetry",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0,
                oldClrType: typeof(double),
                oldType: "REAL",
                oldNullable: true);
        }
    }
}
