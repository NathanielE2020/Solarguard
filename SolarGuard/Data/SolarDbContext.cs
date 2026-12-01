using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using SolarGuard.Models;

namespace SolarGuard.Data;

public sealed class SolarDbContext(DbContextOptions<SolarDbContext> options) : IdentityDbContext<ApplicationUser, IdentityRole, string>(options)
{
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Telemetry> Telemetry => Set<Telemetry>();
    public DbSet<DeviceEvent> DeviceEvents => Set<DeviceEvent>();
    public DbSet<DeviceConfiguration> DeviceConfigurations => Set<DeviceConfiguration>();
    public DbSet<DeviceCommand> DeviceCommands => Set<DeviceCommand>();
    public DbSet<SecurityAuditEntry> SecurityAuditEntries => Set<SecurityAuditEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<ApplicationUser>(entity =>
        {
            entity.Property(x => x.DisplayName).HasMaxLength(120).IsRequired();
            entity.Property(x => x.IsActive).HasDefaultValue(true);
            entity.Property(x => x.MustChangePassword).HasDefaultValue(false);
            entity.Property(x => x.IsRootAdministrator).HasDefaultValue(false);
            entity.Property(x => x.LastLoginAtUtc);
            entity.HasIndex(x => x.NormalizedEmail).IsUnique().HasDatabaseName("EmailIndex");
            entity.HasIndex(x => x.IsRootAdministrator).IsUnique()
                .HasDatabaseName("UX_AspNetUsers_OneRootAdministrator")
                .HasFilter("\"IsRootAdministrator\" = 1");
        });

        modelBuilder.Entity<SecurityAuditEntry>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.OccurredAtUtc);
            entity.HasIndex(x => x.ActorId);
            entity.Property(x => x.ActorId).HasMaxLength(450);
            entity.Property(x => x.ActorEmail).HasMaxLength(256);
            entity.Property(x => x.Action).HasMaxLength(80).IsRequired();
            entity.Property(x => x.Target).HasMaxLength(320);
            entity.Property(x => x.Outcome).HasMaxLength(40).IsRequired();
            entity.Property(x => x.IpAddress).HasMaxLength(45);
        });

        modelBuilder.Entity<Device>(entity =>
        {
            entity.HasIndex(x => x.DeviceIdentifier).IsUnique();
            entity.Property(x => x.DeviceIdentifier).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Name).HasMaxLength(120).IsRequired();
            entity.Property(x => x.Location).HasMaxLength(160);
            entity.Property(x => x.WifiIpAddress).HasMaxLength(45);
            entity.Property(x => x.LastDisconnectReason).HasMaxLength(160);
            entity.HasMany(x => x.Telemetry).WithOne(x => x.Device).HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Events).WithOne(x => x.Device).HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(x => x.Commands).WithOne(x => x.Device).HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(x => x.Configuration).WithOne(x => x.Device).HasForeignKey<DeviceConfiguration>(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Telemetry>(entity =>
        {
            entity.HasIndex(x => new { x.DeviceId, x.RecordedAt });
            entity.Property(x => x.ChargerState).HasMaxLength(16).IsRequired();
        });

        modelBuilder.Entity<DeviceEvent>(entity =>
        {
            entity.HasIndex(x => new { x.DeviceId, x.RecordedAt });
            entity.Property(x => x.EventType).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(500).IsRequired();
            entity.Property(x => x.Severity).HasMaxLength(16).IsRequired();
        });

        modelBuilder.Entity<DeviceConfiguration>(entity =>
        {
            entity.HasIndex(x => x.DeviceId).IsUnique();
        });

        modelBuilder.Entity<DeviceCommand>(entity =>
        {
            entity.HasIndex(x => x.CommandId).IsUnique();
            entity.HasIndex(x => new { x.DeviceId, x.CreatedAt });
            entity.Property(x => x.CommandId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.CommandType).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Status).HasMaxLength(16).IsRequired();
            entity.Property(x => x.Payload).HasMaxLength(2000).IsRequired();
            entity.Property(x => x.ResultMessage).HasMaxLength(500);
            entity.Property(x => x.RequestedBy).HasMaxLength(256);
        });
    }
}
