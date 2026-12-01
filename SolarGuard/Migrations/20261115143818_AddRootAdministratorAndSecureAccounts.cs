using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SolarGuard.Migrations
{
    /// <inheritdoc />
    public partial class AddRootAdministratorAndSecureAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "EmailIndex",
                table: "AspNetUsers");

            migrationBuilder.AddColumn<DateTime>(
                name: "CreatedAtUtc",
                table: "AspNetUsers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DisplayName",
                table: "AspNetUsers",
                type: "TEXT",
                maxLength: 120,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "AspNetUsers",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsRootAdministrator",
                table: "AspNetUsers",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastLoginAtUtc",
                table: "AspNetUsers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MustChangePassword",
                table: "AspNetUsers",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "SecurityAuditEntries",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ActorId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    ActorEmail = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    Action = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    Target = table.Column<string>(type: "TEXT", maxLength: 320, nullable: true),
                    OccurredAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Outcome = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    IpAddress = table.Column<string>(type: "TEXT", maxLength: 45, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SecurityAuditEntries", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "EmailIndex",
                table: "AspNetUsers",
                column: "NormalizedEmail",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_AspNetUsers_OneRootAdministrator",
                table: "AspNetUsers",
                column: "IsRootAdministrator",
                unique: true,
                filter: "\"IsRootAdministrator\" = 1");

            migrationBuilder.CreateIndex(
                name: "IX_SecurityAuditEntries_ActorId",
                table: "SecurityAuditEntries",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_SecurityAuditEntries_OccurredAtUtc",
                table: "SecurityAuditEntries",
                column: "OccurredAtUtc");

            migrationBuilder.Sql("""
                CREATE TRIGGER TR_AspNetUsers_PreventRootDelete
                BEFORE DELETE ON AspNetUsers
                WHEN OLD.IsRootAdministrator = 1
                BEGIN
                    SELECT RAISE(ABORT, 'Root Administrator cannot be deleted');
                END;

                CREATE TRIGGER TR_AspNetUsers_PreventRootDemotion
                BEFORE UPDATE OF IsRootAdministrator ON AspNetUsers
                WHEN OLD.IsRootAdministrator = 1 AND NEW.IsRootAdministrator <> 1
                BEGIN
                    SELECT RAISE(ABORT, 'Root Administrator privileges are permanent');
                END;

                CREATE TRIGGER TR_AspNetUsers_PreventRootDeactivation
                BEFORE UPDATE OF IsActive ON AspNetUsers
                WHEN OLD.IsRootAdministrator = 1 AND NEW.IsActive <> 1
                BEGIN
                    SELECT RAISE(ABORT, 'Root Administrator cannot be deactivated');
                END;

                CREATE TRIGGER TR_AspNetUsers_PreventRootLockout
                BEFORE UPDATE OF LockoutEnabled, LockoutEnd ON AspNetUsers
                WHEN OLD.IsRootAdministrator = 1 AND (NEW.LockoutEnabled = 1 OR NEW.LockoutEnd IS NOT NULL)
                BEGIN
                    SELECT RAISE(ABORT, 'Root Administrator cannot be locked out');
                END;

                CREATE TRIGGER TR_AspNetUserRoles_RequireRootMarker
                BEFORE INSERT ON AspNetUserRoles
                WHEN (SELECT NormalizedName FROM AspNetRoles WHERE Id = NEW.RoleId) = 'ROOTADMINISTRATOR'
                     AND COALESCE((SELECT IsRootAdministrator FROM AspNetUsers WHERE Id = NEW.UserId), 0) <> 1
                BEGIN
                    SELECT RAISE(ABORT, 'Root role can only be assigned to the marked Root Administrator');
                END;

                CREATE TRIGGER TR_AspNetUserRoles_PreventRootRoleRemoval
                BEFORE DELETE ON AspNetUserRoles
                WHEN (SELECT NormalizedName FROM AspNetRoles WHERE Id = OLD.RoleId) = 'ROOTADMINISTRATOR'
                     AND COALESCE((SELECT IsRootAdministrator FROM AspNetUsers WHERE Id = OLD.UserId), 0) = 1
                BEGIN
                    SELECT RAISE(ABORT, 'Root Administrator role membership is permanent');
                END;

                CREATE TRIGGER TR_AspNetRoles_PreventRootRoleDelete
                BEFORE DELETE ON AspNetRoles
                WHEN OLD.NormalizedName = 'ROOTADMINISTRATOR'
                     AND EXISTS (SELECT 1 FROM AspNetUsers WHERE IsRootAdministrator = 1)
                BEGIN
                    SELECT RAISE(ABORT, 'Root Administrator role cannot be deleted');
                END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS TR_AspNetRoles_PreventRootRoleDelete;
                DROP TRIGGER IF EXISTS TR_AspNetUserRoles_PreventRootRoleRemoval;
                DROP TRIGGER IF EXISTS TR_AspNetUserRoles_RequireRootMarker;
                DROP TRIGGER IF EXISTS TR_AspNetUsers_PreventRootLockout;
                DROP TRIGGER IF EXISTS TR_AspNetUsers_PreventRootDeactivation;
                DROP TRIGGER IF EXISTS TR_AspNetUsers_PreventRootDemotion;
                DROP TRIGGER IF EXISTS TR_AspNetUsers_PreventRootDelete;
                """);
            migrationBuilder.DropTable(
                name: "SecurityAuditEntries");

            migrationBuilder.DropIndex(
                name: "EmailIndex",
                table: "AspNetUsers");

            migrationBuilder.DropIndex(
                name: "UX_AspNetUsers_OneRootAdministrator",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "CreatedAtUtc",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "DisplayName",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "IsRootAdministrator",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "LastLoginAtUtc",
                table: "AspNetUsers");

            migrationBuilder.DropColumn(
                name: "MustChangePassword",
                table: "AspNetUsers");

            migrationBuilder.CreateIndex(
                name: "EmailIndex",
                table: "AspNetUsers",
                column: "NormalizedEmail");
        }
    }
}
