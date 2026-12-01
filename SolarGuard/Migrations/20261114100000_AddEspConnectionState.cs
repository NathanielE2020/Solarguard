using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SolarGuard.Data;

#nullable disable

namespace SolarGuard.Migrations;

[DbContext(typeof(SolarDbContext))]
[Migration("20261114100000_AddEspConnectionState")]
public sealed class AddEspConnectionState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "EspWifiConnected", table: "Devices", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<bool>(
            name: "EspMqttConnected", table: "Devices", type: "INTEGER", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "EspWifiConnected", table: "Devices");
        migrationBuilder.DropColumn(name: "EspMqttConnected", table: "Devices");
    }
}
