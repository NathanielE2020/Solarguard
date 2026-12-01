using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SolarGuard.Migrations;

/// <inheritdoc />
public partial class AddDeviceConnectionAndSensorTelemetry : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "LastAvailabilityAt", table: "Devices", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "LastConnectedAt", table: "Devices", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "LastDisconnectReason", table: "Devices", type: "TEXT", maxLength: 160, nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "LastTelemetryAt", table: "Devices", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "WifiIpAddress", table: "Devices", type: "TEXT", maxLength: 45, nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "WifiRssiDbm", table: "Devices", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "WifiConnectionAttempts", table: "Devices", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "MqttConnectionAttempts", table: "Devices", type: "INTEGER", nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "BatteryVoltageValid", table: "Telemetry", type: "INTEGER", nullable: false, defaultValue: true);
        migrationBuilder.AddColumn<bool>(
            name: "SolarVoltageValid", table: "Telemetry", type: "INTEGER", nullable: false, defaultValue: true);
        migrationBuilder.AddColumn<bool>(
            name: "SolarAvailable", table: "Telemetry", type: "INTEGER", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<int>(
            name: "MotionHoldRemainingSeconds", table: "Telemetry", type: "INTEGER", nullable: true);

        migrationBuilder.Sql("UPDATE Telemetry SET BatteryVoltageValid = VoltageValid, SolarVoltageValid = VoltageValid;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "LastAvailabilityAt", table: "Devices");
        migrationBuilder.DropColumn(name: "LastConnectedAt", table: "Devices");
        migrationBuilder.DropColumn(name: "LastDisconnectReason", table: "Devices");
        migrationBuilder.DropColumn(name: "LastTelemetryAt", table: "Devices");
        migrationBuilder.DropColumn(name: "WifiIpAddress", table: "Devices");
        migrationBuilder.DropColumn(name: "WifiRssiDbm", table: "Devices");
        migrationBuilder.DropColumn(name: "WifiConnectionAttempts", table: "Devices");
        migrationBuilder.DropColumn(name: "MqttConnectionAttempts", table: "Devices");
        migrationBuilder.DropColumn(name: "BatteryVoltageValid", table: "Telemetry");
        migrationBuilder.DropColumn(name: "SolarVoltageValid", table: "Telemetry");
        migrationBuilder.DropColumn(name: "SolarAvailable", table: "Telemetry");
        migrationBuilder.DropColumn(name: "MotionHoldRemainingSeconds", table: "Telemetry");
    }
}
