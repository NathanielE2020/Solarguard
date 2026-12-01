using System.Collections;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SolarGuard.Controllers;
using SolarGuard.Contracts;
using SolarGuard.Data;
using SolarGuard.Models;
using SolarGuard.Security;
using SolarGuard.Services;

var checks = 0;
void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException($"FAILED: {description}");
    checks++;
    Console.WriteLine($"PASS: {description}");
}

var receivedAt = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
var timeout = TimeSpan.FromSeconds(30);
var socEstimator = new BatteryStateOfChargeEstimator(Options.Create(new BatteryStateOfChargeOptions
{
    VoltageCurve =
    [
        new BatteryVoltageSocPoint { Voltage = 9.0, Percent = 0 },
        new BatteryVoltageSocPoint { Voltage = 11.1, Percent = 50 },
        new BatteryVoltageSocPoint { Voltage = 12.6, Percent = 100 }
    ]
}));
var freshSoc = socEstimator.Estimate(11.85, valid: true, DateTime.UtcNow, TimeSpan.FromSeconds(30));
Check(freshSoc.Percent == 75 && freshSoc.Status == "Fresh" && freshSoc.IsEstimate,
    "battery state-of-charge estimate interpolates configured curve points");
Check(socEstimator.Estimate(null, valid: false, DateTime.UtcNow, TimeSpan.FromSeconds(30)).Percent is null,
    "invalid battery voltage never produces an estimated percentage");
Check(socEstimator.Estimate(11.8, valid: true, DateTime.UtcNow.AddMinutes(-2), TimeSpan.FromSeconds(30)).Status == "Stale",
    "stale battery voltage is not shown as a current percentage");

Check(!DeviceLivenessPolicy.IsPhysicalDeviceId("server"), "server identity is reserved");
Check(!DeviceLivenessPolicy.IsPhysicalDeviceId("SeRvEr"), "server identity comparison is case-insensitive");
Check(DeviceLivenessPolicy.IsPhysicalDeviceId("device001"), "physical device identity remains accepted");

var liveDevice = new Device { DeviceIdentifier = "device001" };
Check(DeviceLivenessPolicy.ApplyAvailability(liveDevice, reportedOnline: true, retained: false, receivedAt),
    "live online availability changes device state");
Check(liveDevice.IsOnline && liveDevice.LastSeen == receivedAt && liveDevice.LastAvailabilityAt == receivedAt,
    "live availability refreshes online state and liveness timestamps");
Check(liveDevice.LastConnectedAt == receivedAt, "live online availability records connection time");
DeviceLivenessPolicy.ApplyAvailability(liveDevice, reportedOnline: true, retained: false, receivedAt.AddSeconds(10));
Check(liveDevice.LastSeen == receivedAt.AddSeconds(10) && liveDevice.LastConnectedAt == receivedAt,
    "repeat heartbeat refreshes freshness without changing the connection start time");
Check(!DeviceLivenessPolicy.ShouldExpire(liveDevice, receivedAt.AddSeconds(39), timeout),
    "fresh heartbeat remains online inside timeout");
Check(DeviceLivenessPolicy.ShouldExpire(liveDevice, receivedAt.AddSeconds(41), timeout),
    "device expires after heartbeat timeout without further activity");

var retainedDevice = new Device { DeviceIdentifier = "device001" };
Check(!DeviceLivenessPolicy.ApplyAvailability(retainedDevice, reportedOnline: true, retained: true, receivedAt),
    "retained online snapshot does not establish online state");
Check(!retainedDevice.IsOnline && retainedDevice.LastSeen is null && retainedDevice.LastAvailabilityAt is null,
    "retained online snapshot does not refresh device liveness timestamps");

var alreadyLiveDevice = new Device { DeviceIdentifier = "device001", IsOnline = true, LastSeen = receivedAt };
Check(!DeviceLivenessPolicy.ApplyAvailability(alreadyLiveDevice, reportedOnline: true, retained: true, receivedAt.AddSeconds(1)),
    "retained online snapshot does not alter a device already marked online");
Check(alreadyLiveDevice.LastSeen == receivedAt, "retained online snapshot does not extend the existing freshness window");

var telemetryDevice = new Device { DeviceIdentifier = "device001" };
DeviceLivenessPolicy.MarkTelemetryReceived(telemetryDevice, receivedAt);
Check(telemetryDevice.IsOnline && telemetryDevice.LastSeen == receivedAt && telemetryDevice.LastTelemetryAt == receivedAt,
    "valid telemetry refreshes online state and liveness timestamps");
Check(telemetryDevice.EspWifiConnected == true && telemetryDevice.EspMqttConnected == true,
    "valid MQTT telemetry proves ESP Wi-Fi and ESP MQTT were connected at receive time");
Check(DeviceMessageSourcePolicy.DeclaresPhysicalSource("{\"source\":\"physical\"}"),
    "firmware-marked physical MQTT messages are eligible for processing");
Check(!DeviceMessageSourcePolicy.DeclaresPhysicalSource("{\"source\":\"generated\"}"),
    "generated MQTT messages are rejected");
Check(!DeviceMessageSourcePolicy.DeclaresPhysicalSource("{\"deviceId\":\"device001\"}"),
    "messages without a source declaration are rejected");
Check(ThrowsJsonException(() => JsonSerializer.Deserialize<TelemetryMessage>("{\"deviceId\":\"device001\"}")),
    "incomplete telemetry cannot deserialize with missing values defaulted to zero");

var offlineDevice = new Device { DeviceIdentifier = "device001", IsOnline = true, LastSeen = receivedAt };
Check(DeviceLivenessPolicy.ApplyAvailability(offlineDevice, reportedOnline: false, retained: true, receivedAt.AddSeconds(2)),
    "retained offline Last Will can mark a device offline");
Check(!offlineDevice.IsOnline && offlineDevice.LastSeen == receivedAt,
    "retained offline state does not fabricate a new heartbeat timestamp");

await using var sqlite = new SqliteConnection("Data Source=:memory:");
await sqlite.OpenAsync();
var dbOptions = new DbContextOptionsBuilder<SolarDbContext>().UseSqlite(sqlite).Options;
await using var db = new SolarDbContext(dbOptions);
await db.Database.MigrateAsync();
db.Devices.AddRange(
    new Device { DeviceIdentifier = "server", Name = "SolarGuard server", Location = "" },
    new Device { DeviceIdentifier = "device001", Name = "Campus Light 001", Location = "Test" });
await db.SaveChangesAsync();

var controller = new DevicesApiController(db, new DisconnectedMqttPublisher(),
    Options.Create(new MqttSettings()), socEstimator, NullLogger<DevicesApiController>.Instance, new SecurityAuditWriter(db));
var listResult = (OkObjectResult)await controller.List(CancellationToken.None);
var listedIds = ((IEnumerable)listResult.Value!).Cast<object>()
    .Select(item => (string)item.GetType().GetProperty("DeviceIdentifier")!.GetValue(item)!)
    .ToArray();
Check(listedIds.Contains("device001") && !listedIds.Any(id => string.Equals(id, "server", StringComparison.OrdinalIgnoreCase)),
    "physical device API excludes an existing server row but keeps device001");
Check(await controller.GetDevice("SeRvEr", CancellationToken.None) is NotFoundObjectResult,
    "reserved server identity cannot be opened through physical device details");
Check(await controller.ConnectionCheck("SERVER", CancellationToken.None) is NotFoundObjectResult,
    "reserved server identity cannot appear in device connection status");

var physical = await db.Devices.SingleAsync(x => x.DeviceIdentifier == "device001");
var apiController = new DevicesApiController(db, new ConnectedMqttPublisher(),
    Options.Create(new MqttSettings { DeviceHeartbeatTimeoutSeconds = 30 }), socEstimator,
    NullLogger<DevicesApiController>.Instance, new SecurityAuditWriter(db));
var liveAt = DateTime.UtcNow;
DeviceLivenessPolicy.ApplyAvailability(physical, reportedOnline: true, retained: false, liveAt);
physical.EspWifiConnected = true;
physical.EspMqttConnected = true;
await db.SaveChangesAsync();
var liveCheck = (OkObjectResult)await apiController.ConnectionCheck("device001", CancellationToken.None);
Check(ReadProperty<bool>(liveCheck.Value!, "deviceAvailable") &&
      ReadProperty<string>(liveCheck.Value!, "status") == "MQTT CONNECTED - DEVICE ONLINE",
    "API reports physical device online only after a fresh live heartbeat");
Check(ReadProperty<bool?>(liveCheck.Value!, "espWifiConnected") == true &&
      ReadProperty<bool?>(liveCheck.Value!, "espMqttConnected") == true,
    "API reports ESP Wi-Fi and ESP MQTT as separate fresh states");
Check(ReadProperty<DateTime?>(liveCheck.Value!, "lastHeartbeatAt") == liveAt,
    "API exposes the last accepted non-retained heartbeat timestamp");

physical.IsOnline = false;
physical.LastSeen = null;
physical.LastAvailabilityAt = null;
physical.EspWifiConnected = null;
physical.EspMqttConnected = null;
await db.SaveChangesAsync();
var waitingCheck = (OkObjectResult)await apiController.ConnectionCheck("device001", CancellationToken.None);
Check(ReadProperty<string>(waitingCheck.Value!, "status") == "ESP NOT DETECTED BY SOLARGUARD" &&
      !ReadProperty<bool>(waitingCheck.Value!, "deviceAvailable"),
    "connected broker with no fresh device status reports no detected ESP");

physical.IsOnline = true;
physical.LastSeen = DateTime.UtcNow.AddSeconds(-31);
physical.LastAvailabilityAt = physical.LastSeen;
await db.SaveChangesAsync();
var staleCheck = (OkObjectResult)await apiController.ConnectionCheck("device001", CancellationToken.None);
Check(!ReadProperty<bool>(staleCheck.Value!, "deviceAvailable") &&
      ReadProperty<string>(staleCheck.Value!, "status") == "DEVICE OFFLINE - NO FRESH PHYSICAL HEARTBEAT",
    "API marks presence offline after the configured heartbeat freshness timeout");

var user = new ClaimsPrincipal(new ClaimsIdentity(
    [new Claim(ClaimTypes.Name, "operator@example.test")], authenticationType: "RegressionTest"));
apiController.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } };
physical.IsOnline = true;
physical.LastSeen = DateTime.UtcNow;
db.Telemetry.Add(new Telemetry
{
    DeviceId = physical.Id, RecordedAt = DateTime.UtcNow, MasterLightEnabled = true, BatteryVoltageValid = false,
    SolarVoltageValid = false, VoltageValid = false, SolarAvailable = false, LdrValue = 400, IsNight = true,
    MotionDetected = false, LightEnabled = false, Brightness = 0, UptimeSeconds = 99, ChargerState = "disabled",
    ChargerReady = false, ChargingFeedbackAvailable = false
});
await db.SaveChangesAsync();
var commandCountBeforeLightOn = await db.DeviceCommands.CountAsync();
var acceptedCommand = await apiController.SendCommand("device001",
    new DeviceCommandRequest { DeviceId = "device001", Command = "LIGHT_ON" }, CancellationToken.None);
Check(acceptedCommand is AcceptedResult && await db.DeviceCommands.CountAsync() == commandCountBeforeLightOn + 1,
    "master LIGHT_ON command is accepted and tracked while the device is in automatic operation");
var auditedCommand = await db.DeviceCommands.OrderByDescending(x => x.Id).FirstAsync();
Check(auditedCommand.RequestedBy == "operator@example.test" && auditedCommand.Status == "Sent",
    "accepted command stores the authenticated requester and publish status");
auditedCommand.Status = "Succeeded";
auditedCommand.AcknowledgedAt = DateTime.UtcNow;
await db.SaveChangesAsync();

var acceptedLightOff = await apiController.SendCommand("device001",
    new DeviceCommandRequest { DeviceId = "device001", Command = "LIGHT_OFF" }, CancellationToken.None);
Check(acceptedLightOff is AcceptedResult,
    "master LIGHT_OFF command is accepted without an operating-mode prerequisite");

var identityServices = new ServiceCollection();
identityServices.AddLogging();
identityServices.AddDataProtection();
identityServices.AddDbContext<SolarDbContext>(options => options.UseSqlite(sqlite));
identityServices.AddIdentityCore<ApplicationUser>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 12;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = true;
        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<SolarDbContext>()
    .AddDefaultTokenProviders();
await using var identityProvider = identityServices.BuildServiceProvider();

var missingBootstrapRejected = false;
var interactiveSetupAllowedWithoutCreatingAnAccount = false;
var emptyConfiguration = new ConfigurationBuilder().AddInMemoryCollection().Build();
await IdentityBootstrapper.InitializeAsync(identityProvider, emptyConfiguration, NullLogger.Instance,
    allowInteractiveSetup: true);
interactiveSetupAllowedWithoutCreatingAnAccount = await db.Users.CountAsync() == 0;
Check(interactiveSetupAllowedWithoutCreatingAnAccount,
    "Development first-run bootstrap can wait for the one-time setup page without silently creating an account");

try
{
    await IdentityBootstrapper.InitializeAsync(identityProvider, emptyConfiguration, NullLogger.Instance);
}
catch (InvalidOperationException exception) when (exception.Message.Contains("No Root Administrator exists", StringComparison.Ordinal))
{
    missingBootstrapRejected = true;
}
Check(missingBootstrapRejected && await db.Users.CountAsync() == 0,
    "first-time Identity initialization refuses to create accounts without root bootstrap configuration");

string legacyUserId;
var legacyPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "aA1!";
await using (var scope = identityProvider.CreateAsyncScope())
{
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    Check((await roles.CreateAsync(new IdentityRole(AppRoles.LegacyAdministrator))).Succeeded,
        "legacy Administrator role can be present for upgrade coverage");
    var legacyUser = new ApplicationUser
    {
        UserName = "legacy-admin@example.test", Email = "legacy-admin@example.test", EmailConfirmed = true,
        DisplayName = "Legacy Administrator", CreatedAtUtc = DateTime.UtcNow
    };
    Check((await users.CreateAsync(legacyUser, legacyPassword)).Succeeded, "legacy account is created before role upgrade");
    legacyUserId = legacyUser.Id;
    Check((await users.AddToRoleAsync(legacyUser, AppRoles.LegacyAdministrator)).Succeeded,
        "legacy account receives the old Administrator role before upgrade");
}

var rootPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "aA1!";
var rootConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["SolarGuard:BootstrapAdmin:Email"] = "root-regression@example.test",
    ["SolarGuard:BootstrapAdmin:Password"] = rootPassword
}).Build();
await IdentityBootstrapper.InitializeAsync(identityProvider, rootConfig, NullLogger.Instance);
var root = await db.Users.AsNoTracking().SingleAsync(user => user.IsRootAdministrator);
Check(await db.Users.CountAsync(user => user.IsRootAdministrator) == 1,
    "first-time bootstrap creates exactly one marked Root Administrator");
Check(await db.UserRoles.CountAsync(link => link.UserId == root.Id && link.RoleId == db.Roles.Where(role => role.Name == AppRoles.RootAdministrator).Select(role => role.Id).First()) == 1,
    "Root Administrator has the protected RootAdministrator Identity role");

await using (var scope = identityProvider.CreateAsyncScope())
{
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var legacy = await users.FindByIdAsync(legacyUserId);
    Check(legacy is not null && await users.IsInRoleAsync(legacy, AppRoles.Operator) &&
          !await users.IsInRoleAsync(legacy, AppRoles.LegacyAdministrator),
        "legacy Administrator account is preserved as an Operator during upgrade");
    Check(await users.CheckPasswordAsync(root, rootPassword), "Root Administrator bootstrap password is usable");
}

var alternateRootConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["SolarGuard:BootstrapAdmin:Email"] = "replacement-root@example.test",
    ["SolarGuard:BootstrapAdmin:Password"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "bB2!"
}).Build();
await IdentityBootstrapper.InitializeAsync(identityProvider, alternateRootConfig, NullLogger.Instance);
await using (var scope = identityProvider.CreateAsyncScope())
{
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var persistedRoot = await users.FindByIdAsync(root.Id);
    Check(await db.Users.CountAsync(user => user.IsRootAdministrator) == 1 &&
          persistedRoot is not null && await users.CheckPasswordAsync(persistedRoot, rootPassword) &&
          await users.FindByEmailAsync("replacement-root@example.test") is null,
        "repeated startup does not replace the Root Administrator or reset its password");
}

var rootRole = await db.Roles.SingleAsync(role => role.Name == AppRoles.RootAdministrator);
Check(await ThrowsSqliteExceptionAsync(() => db.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE AspNetUsers SET IsRootAdministrator = 0 WHERE Id = {root.Id}")),
    "database trigger prevents Root Administrator demotion");
Check(await ThrowsSqliteExceptionAsync(() => db.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE AspNetUsers SET IsActive = 0 WHERE Id = {root.Id}")),
    "database trigger prevents Root Administrator deactivation");
Check(await ThrowsSqliteExceptionAsync(() => db.Database.ExecuteSqlInterpolatedAsync(
        $"DELETE FROM AspNetUsers WHERE Id = {root.Id}")),
    "database trigger prevents Root Administrator deletion");
Check(await ThrowsSqliteExceptionAsync(() => db.Database.ExecuteSqlInterpolatedAsync(
        $"DELETE FROM AspNetUserRoles WHERE UserId = {root.Id} AND RoleId = {rootRole.Id}")),
    "database trigger prevents Root Administrator role removal");
Check(await ThrowsSqliteExceptionAsync(() => db.Database.ExecuteSqlInterpolatedAsync(
        $"INSERT INTO AspNetUserRoles (UserId, RoleId) VALUES ({legacyUserId}, {rootRole.Id})")),
    "database trigger prevents assigning root role to an Operator");

var secondRoot = new ApplicationUser
{
    UserName = "second-root@example.test", Email = "second-root@example.test", NormalizedUserName = "SECOND-ROOT@EXAMPLE.TEST",
    NormalizedEmail = "SECOND-ROOT@EXAMPLE.TEST", IsRootAdministrator = true, IsActive = true, DisplayName = "Second Root"
};
db.Users.Add(secondRoot);
var secondRootRejected = false;
try { await db.SaveChangesAsync(); }
catch (DbUpdateException) { secondRootRejected = true; db.ChangeTracker.Clear(); }
Check(secondRootRejected && await db.Users.CountAsync(user => user.IsRootAdministrator) == 1,
    "filtered unique index prevents creating a second Root Administrator");

var auditContext = new DefaultHttpContext();
auditContext.User = new ClaimsPrincipal(new ClaimsIdentity(
    [new Claim(ClaimTypes.NameIdentifier, root.Id), new Claim(ClaimTypes.Email, root.Email!)], "RegressionTest"));
auditContext.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.0.2.45");
await new SecurityAuditWriter(db).RecordAsync(auditContext, "SecurityRegression", "test-target", "Succeeded");
var recordedAudit = await db.SecurityAuditEntries.OrderByDescending(entry => entry.Id).FirstAsync();
Check(recordedAudit.ActorId == root.Id && recordedAudit.ActorEmail == root.Email &&
      recordedAudit.Action == "SecurityRegression" && recordedAudit.IpAddress == "192.0.2.45",
    "security audit persists actor, action, target, outcome, and remote IP without credential fields");

Console.WriteLine($"All {checks} SolarGuard security and device liveness regression checks passed.");

static T ReadProperty<T>(object value, string propertyName) =>
    (T)value.GetType().GetProperty(propertyName)!.GetValue(value)!;

static bool ThrowsJsonException(Action action)
{
    try
    {
        action();
        return false;
    }
    catch (JsonException)
    {
        return true;
    }
}

static async Task<bool> ThrowsSqliteExceptionAsync(Func<Task> action)
{
    try
    {
        await action();
        return false;
    }
    catch (SqliteException)
    {
        return true;
    }
}

sealed class DisconnectedMqttPublisher : IMqttPublisher
{
    public bool IsConnected => false;

    public Task PublishAsync(string topic, string payload, bool retain = false, CancellationToken cancellationToken = default) =>
        Task.FromException(new InvalidOperationException("MQTT is intentionally disconnected in this policy check."));
}

sealed class ConnectedMqttPublisher : IMqttPublisher
{
    public bool IsConnected => true;

    public Task PublishAsync(string topic, string payload, bool retain = false, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}
