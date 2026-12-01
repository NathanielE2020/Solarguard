using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SolarGuard.Data;

#nullable disable

namespace SolarGuard.Migrations;

[DbContext(typeof(SolarDbContext))]
[Migration("20261114150000_RemoveSimulationData")]
public sealed class RemoveSimulationData : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE IF NOT EXISTS "ArchivedDeviceCommands" (
                "Id" INTEGER NOT NULL PRIMARY KEY,
                "OriginalDeviceId" INTEGER NOT NULL,
                "DeviceIdentifier" TEXT NOT NULL,
                "CommandId" TEXT NOT NULL,
                "CommandType" TEXT NOT NULL,
                "Payload" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "ExpiresAt" TEXT NOT NULL,
                "AcknowledgedAt" TEXT NULL,
                "ResultMessage" TEXT NULL
            );

            INSERT OR IGNORE INTO "ArchivedDeviceCommands" (
                "Id", "OriginalDeviceId", "DeviceIdentifier", "CommandId", "CommandType", "Payload",
                "Status", "CreatedAt", "ExpiresAt", "AcknowledgedAt", "ResultMessage")
            SELECT c."Id", c."DeviceId", d."DeviceIdentifier", c."CommandId", c."CommandType", c."Payload",
                   c."Status", c."CreatedAt", c."ExpiresAt", c."AcknowledgedAt", c."ResultMessage"
            FROM "DeviceCommands" AS c
            INNER JOIN "Devices" AS d ON d."Id" = c."DeviceId"
            WHERE d."IsSimulated" = 1
              AND (c."ResultMessage" IS NULL OR c."ResultMessage" <> 'Command applied by simulator.');

            DELETE FROM "DeviceCommands"
            WHERE "ResultMessage" = 'Command applied by simulator.';

            DELETE FROM "DeviceEvents"
            WHERE "IsSimulated" = 1;

            DELETE FROM "Telemetry"
            WHERE "IsSimulated" = 1;

            DELETE FROM "Devices"
            WHERE "IsSimulated" = 1;
            """);

        // The SQLite provider does not generate DropColumn. SQLite 3.35+ supports
        // native DROP COLUMN; IsSimulated has no index or constraint dependency.
        migrationBuilder.Sql("ALTER TABLE \"Devices\" DROP COLUMN \"IsSimulated\";");
        migrationBuilder.Sql("ALTER TABLE \"Telemetry\" DROP COLUMN \"IsSimulated\";");
        migrationBuilder.Sql("ALTER TABLE \"DeviceEvents\" DROP COLUMN \"IsSimulated\";");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(name: "IsSimulated", table: "Devices", type: "INTEGER", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<bool>(name: "IsSimulated", table: "Telemetry", type: "INTEGER", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<bool>(name: "IsSimulated", table: "DeviceEvents", type: "INTEGER", nullable: false, defaultValue: false);
        // The archive intentionally remains so a rollback cannot discard command history
        // whose execution origin was not confirmed.
    }
}
