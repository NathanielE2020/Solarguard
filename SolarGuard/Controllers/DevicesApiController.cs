
using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SolarGuard.Contracts;
using SolarGuard.Data;
using SolarGuard.Models;
using SolarGuard.Services;
using SolarGuard.Security;
using Microsoft.Extensions.Options;

namespace SolarGuard.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.DeviceOperator)]
[Route("api/devices")]
public sealed class DevicesApiController(
    SolarDbContext db,
    IMqttPublisher mqtt,
    IOptions<MqttSettings> settings,
    BatteryStateOfChargeEstimator batteryStateOfChargeEstimator,
    ILogger<DevicesApiController> logger,
    SecurityAuditWriter auditWriter) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private TimeSpan DeviceOnlineFreshness =>
        TimeSpan.FromSeconds(
            Math.Clamp(settings.Value.DeviceHeartbeatTimeoutSeconds, 5, 3600));

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var onlineSinceUtc = DateTime.UtcNow - DeviceOnlineFreshness;

        var devices = await db.Devices
            .AsNoTracking()
            .Where(x => x.DeviceIdentifier.ToLower() != "server")
            .OrderBy(x => x.Name)
            .Select(x => new
            {
                x.DeviceIdentifier,
                x.Name,
                x.Location,
                IsOnline = x.IsOnline && x.LastSeen >= onlineSinceUtc,
                x.LastSeen,
                x.LastTelemetryAt,
                x.LastAvailabilityAt,
                x.LastConnectedAt,
                x.EspWifiConnected,
                x.EspMqttConnected,
                x.WifiIpAddress,
                x.WifiRssiDbm,
                x.WifiConnectionAttempts,
                x.MqttConnectionAttempts,
                x.LastDisconnectReason,
                Configuration = x.Configuration == null
                    ? null
                    : new
                    {
                        x.Configuration.StandbyBrightness,
                        x.Configuration.MotionBrightness,
                        x.Configuration.MotionHoldDuration
                    }
            })
            .ToListAsync(cancellationToken);

        return Ok(devices);
    }

    [HttpGet("{deviceId}")]
    public async Task<IActionResult> GetDevice(
        string deviceId,
        CancellationToken cancellationToken)
    {
        var device = await FindDevice(deviceId, cancellationToken);

        if (device is null)
            return NotFound(new { error = "Device not found." });

        return Ok(new
        {
            device.DeviceIdentifier,
            device.Name,
            device.Location,
            IsOnline = IsRecentlyOnline(device),
            device.LastSeen,
            device.LastTelemetryAt,
            device.LastAvailabilityAt,
            device.LastConnectedAt,
            device.WifiIpAddress,
            device.WifiRssiDbm,
            device.EspWifiConnected,
            device.EspMqttConnected,
            device.WifiConnectionAttempts,
            device.MqttConnectionAttempts,
            device.LastDisconnectReason,
            device.CreatedAt
        });
    }

    [HttpGet("{deviceId}/connection-check")]
    public async Task<IActionResult> ConnectionCheck(
        string deviceId,
        CancellationToken cancellationToken)
    {
        if (!DeviceLivenessPolicy.IsPhysicalDeviceId(deviceId))
            return NotFound(new { error = "Device not found." });

        var device = await db.Devices
            .AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.DeviceIdentifier == deviceId,
                cancellationToken);

        if (device is null)
            return NotFound(new { error = "Device not found." });

        var now = DateTime.UtcNow;
        var cutoff = now - DeviceOnlineFreshness;

        var latest = await db.Telemetry
            .AsNoTracking()
            .Where(x => x.DeviceId == device.Id)
            .OrderByDescending(x => x.RecordedAt)
            .Select(x => x.RecordedAt)
            .FirstOrDefaultAsync(cancellationToken);

        var telemetryFresh = latest != default && latest >= cutoff;

        var availabilityFresh =
            device.LastAvailabilityAt is DateTime availableAt &&
            availableAt >= cutoff;

        var deviceAvailable =
            device.IsOnline && (availabilityFresh || telemetryFresh);

        bool? espWifiConnected = telemetryFresh
            ? true
            : availabilityFresh ? device.EspWifiConnected : null;

        bool? espMqttConnected = telemetryFresh
            ? true
            : availabilityFresh ? device.EspMqttConnected : null;

        var status = !mqtt.IsConnected
            ? "MQTT BROKER DISCONNECTED"
            : deviceAvailable
                ? "MQTT CONNECTED - DEVICE ONLINE"
                : espWifiConnected == false
                    ? "ESP DETECTED - WI-FI DISCONNECTED"
                    : espWifiConnected == true && espMqttConnected == false
                        ? "WI-FI CONNECTED - ESP MQTT DISCONNECTED"
                        : device.EspMqttConnected == false
                            ? "ESP MQTT DISCONNECTED - WI-FI STATE UNKNOWN"
                            : device.LastSeen is null
                                ? "ESP NOT DETECTED BY SOLARGUARD"
                                : "DEVICE OFFLINE - NO FRESH PHYSICAL HEARTBEAT";

        return Ok(new
        {
            device.DeviceIdentifier,
            mqttConnected = mqtt.IsConnected,
            dashboardToBrokerConnected = mqtt.IsConnected,
            espWifiConnected,
            espMqttConnected,
            availabilityPublished = availabilityFresh,
            telemetryFresh,
            deviceAvailable,
            status,
            wifiIpAddress = device.WifiIpAddress,
            wifiRssiDbm = device.WifiRssiDbm,
            lastTelemetryAt = latest == default
                ? device.LastTelemetryAt
                : latest,
            lastHeartbeatAt = device.LastAvailabilityAt,
            lastSeen = device.LastSeen,
            lastConnectionAttemptAt = device.LastConnectedAt,
            lastAvailabilityAt = device.LastAvailabilityAt,
            device.LastDisconnectReason,
            device.WifiConnectionAttempts,
            device.MqttConnectionAttempts,
            statusRequestSupported = false,
            checkedAtUtc = now,
            heartbeatTimeoutSeconds = DeviceOnlineFreshness.TotalSeconds
        });
    }

    [HttpGet("{deviceId}/telemetry/latest")]
    public async Task<IActionResult> Latest(
        string deviceId,
        CancellationToken cancellationToken)
    {
        var device = await FindDevice(deviceId, cancellationToken);

        if (device is null)
            return NotFound(new { error = "Device not found." });

        var latest = await db.Telemetry
            .AsNoTracking()
            .Where(x => x.DeviceId == device.Id)
            .OrderByDescending(x => x.RecordedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (latest is null)
            return NotFound(new { error = "No telemetry has been received yet." });

        var batterySoc = batteryStateOfChargeEstimator.Estimate(
            latest.BatteryVoltage,
            latest.BatteryVoltageValid,
            latest.RecordedAt,
            DeviceOnlineFreshness);

        return Ok(new
        {
            deviceId = device.DeviceIdentifier,
            latest.BatteryVoltage,
            latest.SolarVoltage,
            latest.VoltageValid,
            latest.BatteryVoltageValid,
            latest.SolarVoltageValid,
            latest.SolarAvailable,
            latest.MotionHoldRemainingSeconds,
            latest.LdrValue,
            latest.IsNight,
            latest.MotionDetected,
            latest.MasterLightEnabled,
            latest.LightEnabled,
            latest.Brightness,
            latest.UptimeSeconds,
            latest.RecordedAt,
            latest.ChargerState,
            latest.ChargerReady,
            latest.ChargingFeedbackAvailable,
            batteryCondition = BatteryCondition(latest.BatteryVoltage),
            batteryConditionIsEstimate = true,
            batteryStateOfChargePercent = batterySoc.Percent,
            batteryStateOfChargeStatus = batterySoc.Status,
            batteryStateOfChargeIsEstimate = batterySoc.IsEstimate
        });
    }

    [HttpGet("{deviceId}/telemetry/history")]
    public async Task<IActionResult> History(
        string deviceId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100,
        CancellationToken cancellationToken = default)
    {
        var device = await FindDevice(deviceId, cancellationToken);

        if (device is null)
            return NotFound(new { error = "Device not found." });

        if (from > to)
            return BadRequest(new { error = "'from' must be before 'to'." });

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 500);

        var query = db.Telemetry
            .AsNoTracking()
            .Where(x => x.DeviceId == device.Id);

        if (from.HasValue)
            query = query.Where(
                x => x.RecordedAt >= from.Value.ToUniversalTime());

        if (to.HasValue)
            query = query.Where(
                x => x.RecordedAt <= to.Value.ToUniversalTime());

        var total = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderByDescending(x => x.RecordedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return Ok(new { page, pageSize, total, items });
    }

    [HttpGet("{deviceId}/events")]
    public async Task<IActionResult> Events(
        string deviceId,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 100,
        CancellationToken cancellationToken = default)
    {
        var device = await FindDevice(deviceId, cancellationToken);

        if (device is null)
            return NotFound(new { error = "Device not found." });

        if (from > to)
            return BadRequest(new { error = "'from' must be before 'to'." });

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 500);

        var query = db.DeviceEvents
            .AsNoTracking()
            .Where(x => x.DeviceId == device.Id);

        if (from.HasValue)
            query = query.Where(
                x => x.RecordedAt >= from.Value.ToUniversalTime());

        if (to.HasValue)
            query = query.Where(
                x => x.RecordedAt <= to.Value.ToUniversalTime());

        var total = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderByDescending(x => x.RecordedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return Ok(new { page, pageSize, total, items });
    }

    [HttpGet("{deviceId}/configuration")]
    public async Task<IActionResult> GetConfiguration(
        string deviceId,
        CancellationToken cancellationToken)
    {
        if (!DeviceLivenessPolicy.IsPhysicalDeviceId(deviceId))
            return NotFound(new { error = "Device not found." });

        var device = await db.Devices
            .AsNoTracking()
            .Include(x => x.Configuration)
            .FirstOrDefaultAsync(
                x => x.DeviceIdentifier == deviceId,
                cancellationToken);

        if (device is null)
            return NotFound(new { error = "Device not found." });

        var configuration = device.Configuration is null
            ? null
            : new
            {
                device.Configuration.StandbyBrightness,
                device.Configuration.MotionBrightness,
                device.Configuration.MotionHoldDuration,
                device.Configuration.UpdatedAt
            };

        return Ok(new
        {
            device.DeviceIdentifier,
            device.Name,
            device.Location,
            configuration
        });
    }

    [HttpPut("{deviceId}/configuration")]
    [Authorize(Policy = AuthorizationPolicies.RootAdministratorOnly)]
    public async Task<IActionResult> UpdateConfiguration(
        string deviceId,
        ConfigurationRequest request,
        CancellationToken cancellationToken)
    {
        if (!DeviceLivenessPolicy.IsPhysicalDeviceId(deviceId))
            return NotFound(new { error = "Device not found." });

        var device = await db.Devices
            .Include(x => x.Configuration)
            .FirstOrDefaultAsync(
                x => x.DeviceIdentifier == deviceId,
                cancellationToken);

        if (device is null)
            return NotFound(new { error = "Device not found." });

        if (request.Name is not null)
            device.Name = request.Name.Trim();

        if (request.Location is not null)
            device.Location = request.Location.Trim();

        device.Configuration ??= new DeviceConfiguration
        {
            Device = device
        };

        device.Configuration.StandbyBrightness = request.StandbyBrightness;
        device.Configuration.MotionBrightness = request.MotionBrightness;
        device.Configuration.MotionHoldDuration = request.MotionHoldDuration;
        device.Configuration.UpdatedAt = DateTime.UtcNow;

        await db.SaveChangesAsync(cancellationToken);

        await auditWriter.RecordAsync(
            HttpContext,
            "DeviceConfigurationUpdated",
            device.DeviceIdentifier,
            "Succeeded",
            cancellationToken: cancellationToken);

        var config = new
        {
            deviceId = device.DeviceIdentifier,
            standbyBrightness = request.StandbyBrightness,
            motionBrightness = request.MotionBrightness,
            motionHoldDuration = request.MotionHoldDuration,
            updatedAtUtc = device.Configuration.UpdatedAt
        };

        if (mqtt.IsConnected)
        {
            try
            {
                await mqtt.PublishAsync(
                    MqttTopics.ForDevice(deviceId, "config"),
                    JsonSerializer.Serialize(config, JsonOptions),
                    retain: true,
                    cancellationToken);
            }
            catch (Exception ex) when (!mqtt.IsConnected)
            {
                logger.LogInformation(
                    ex,
                    "Saved config for {DeviceId}; MQTT publish will happen on reconnect",
                    deviceId);
            }
        }

        logger.LogInformation(
            "Root Administrator {User} updated lighting configuration for device {DeviceId} at {UpdatedAtUtc}",
            User.Identity?.Name ??
                User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ??
                "unknown",
            device.DeviceIdentifier,
            device.Configuration.UpdatedAt);

        return Accepted(new
        {
            message = mqtt.IsConnected
                ? "Configuration saved and published."
                : "Configuration saved; waiting for MQTT reconnect.",
            config
        });
    }

    [HttpGet("{deviceId}/commands/active")]
    public async Task<IActionResult> ActiveLightCommand(
        string deviceId,
        CancellationToken cancellationToken)
    {
        if (!DeviceLivenessPolicy.IsPhysicalDeviceId(deviceId))
            return NotFound(new { error = "Device not found." });

        var now = DateTime.UtcNow;

        var command = await db.DeviceCommands
            .AsNoTracking()
            .Where(x =>
                x.Device.DeviceIdentifier == deviceId &&
                (x.CommandType == "LIGHT_ON" ||
                 x.CommandType == "LIGHT_OFF") &&
                (x.Status == "Pending" ||
                 x.Status == "Sent") &&
                x.ExpiresAt > now)
            .OrderBy(x => x.CreatedAt)
            .Select(x => new
            {
                x.CommandId,
                x.CommandType,
                x.Status,
                x.CreatedAt,
                x.ExpiresAt,
                x.RequestedBy
            })
            .FirstOrDefaultAsync(cancellationToken);

        return Ok(command);
    }

    [HttpPost("{deviceId}/commands")]
    public async Task<IActionResult> SendCommand(
        string deviceId,
        DeviceCommandRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(
                deviceId,
                request.DeviceId,
                StringComparison.Ordinal))
        {
            return BadRequest(new
            {
                error = "Body deviceId must match the route."
            });
        }

        var device = await FindDevice(deviceId, cancellationToken);

        if (device is null)
            return NotFound(new { error = "Device not found." });

        var now = DateTime.UtcNow;

        var expiresAt = (
            request.ExpiresAtUtc ?? now.AddMinutes(2)
        ).ToUniversalTime();

        if (expiresAt <= now || expiresAt > now.AddMinutes(5))
        {
            return BadRequest(new
            {
                error = "Command expiry must be within the next five minutes."
            });
        }

        /*
         * SQLite serializes database write transactions.
         * Beginning this transaction before checking for an outstanding
         * command prevents two browser sessions from both passing the
         * check and inserting separate lighting commands.
         */
        await using var transaction =
            await db.Database.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);

        var outstandingLightCommand = await db.DeviceCommands
            .AsNoTracking()
            .Where(x =>
                x.DeviceId == device.Id &&
                (x.CommandType == "LIGHT_ON" ||
                 x.CommandType == "LIGHT_OFF") &&
                (x.Status == "Pending" ||
                 x.Status == "Sent") &&
                x.ExpiresAt > now)
            .OrderBy(x => x.CreatedAt)
            .Select(x => new
            {
                x.CommandId,
                x.CommandType,
                x.Status,
                x.ExpiresAt
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (outstandingLightCommand is not null)
        {
            return Conflict(new
            {
                error = "A master light command is already awaiting Nano acknowledgement.",
                outstandingCommandId = outstandingLightCommand.CommandId,
                outstandingCommand = outstandingLightCommand.CommandType,
                outstandingStatus = outstandingLightCommand.Status,
                outstandingExpiresAtUtc = outstandingLightCommand.ExpiresAt
            });
        }

        var commandId = Guid.NewGuid().ToString("N");

        var envelope = new CommandEnvelope(
            commandId,
            deviceId,
            request.Command,
            request.Value,
            expiresAt);

        var payload = JsonSerializer.Serialize(envelope, JsonOptions);

        var requestedBy =
            User.Identity?.Name ??
            User.FindFirst(
                System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ??
            "unknown";

        var row = new DeviceCommand
        {
            DeviceId = device.Id,
            CommandId = commandId,
            CommandType = request.Command,
            Payload = payload,
            Status = "Pending",
            RequestedBy = requestedBy,
            CreatedAt = now,
            ExpiresAt = expiresAt
        };

        db.DeviceCommands.Add(row);

        await db.SaveChangesAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        await auditWriter.RecordAsync(
            HttpContext,
            "DeviceCommandRequested",
            $"{deviceId}:{commandId}",
            row.Status,
            cancellationToken: cancellationToken);

        if (mqtt.IsConnected && IsRecentlyOnline(device))
        {
            try
            {
                await mqtt.PublishAsync(
                    MqttTopics.ForDevice(deviceId, "commands"),
                    payload,
                    cancellationToken: cancellationToken);

                logger.LogInformation(
                    "User {User} published command {CommandId} for device {DeviceId} to MQTT topic {Topic} at {CreatedAtUtc}; awaiting device acknowledgement",
                    requestedBy,
                    commandId,
                    deviceId,
                    MqttTopics.ForDevice(deviceId, "commands"),
                    now);

                await db.Entry(row).ReloadAsync(cancellationToken);

                if (row.Status == "Pending")
                {
                    row.Status = "Sent";
                    await db.SaveChangesAsync(cancellationToken);
                }
            }
            catch (Exception ex) when (!mqtt.IsConnected)
            {
                logger.LogInformation(
                    ex,
                    "Command {CommandId} remains queued",
                    commandId);
            }
        }

        return Accepted(new
        {
            commandId,
            status = row.Status,
            expiresAtUtc = expiresAt,
            message = row.Status == "Pending"
                ? "Queued until the device reconnects; command expires automatically."
                : "Sent; awaiting device acknowledgement."
        });
    }

    [HttpGet("{deviceId}/commands/{commandId}")]
    public async Task<IActionResult> CommandStatus(
        string deviceId,
        string commandId,
        CancellationToken cancellationToken)
    {
        if (!DeviceLivenessPolicy.IsPhysicalDeviceId(deviceId))
            return NotFound(new { error = "Device not found." });

        var command = await db.DeviceCommands
            .Where(x =>
                x.Device.DeviceIdentifier == deviceId &&
                x.CommandId == commandId)
            .FirstOrDefaultAsync(cancellationToken);

        if (command is null)
            return NotFound(new { error = "Command not found." });

        if ((command.Status is "Pending" or "Sent") &&
            command.ExpiresAt <= DateTime.UtcNow)
        {
            command.Status = "Expired";

            await db.SaveChangesAsync(cancellationToken);
        }

        return Ok(new
        {
            command.CommandId,
            command.CommandType,
            command.Status,
            command.CreatedAt,
            command.ExpiresAt,
            command.AcknowledgedAt,
            command.ResultMessage,
            command.RequestedBy
        });
    }

    private Task<Device?> FindDevice(
        string deviceId,
        CancellationToken cancellationToken) =>
        DeviceLivenessPolicy.IsPhysicalDeviceId(deviceId)
            ? db.Devices
                .Include(x => x.Configuration)
                .FirstOrDefaultAsync(
                    x => x.DeviceIdentifier == deviceId,
                    cancellationToken)
            : Task.FromResult<Device?>(null);

    private static string BatteryCondition(double? voltage) =>
        voltage is null
            ? "Unavailable"
            : voltage >= 12.0
                ? "High (approximate)"
                : voltage >= 11.1
                    ? "Moderate (approximate)"
                    : voltage >= 10.5
                        ? "Low (approximate)"
                        : "Very low (approximate)";

    private bool IsRecentlyOnline(Device device) =>
        device.IsOnline &&
        device.LastSeen is DateTime lastSeen &&
        lastSeen >= DateTime.UtcNow - DeviceOnlineFreshness;
}
