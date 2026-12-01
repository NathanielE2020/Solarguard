using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using SolarGuard.Contracts;
using SolarGuard.Data;
using SolarGuard.Models;

namespace SolarGuard.Services;

public sealed class MqttSettings
{
    public string Host { get; set; } = "u0f186f6.ala.eu-central-1.emqxsl.com";
    public int Port { get; set; } = 8883;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public int ReconnectSeconds { get; set; } = 5;
    public string DeviceId { get; set; } = "device001";
    public int DeviceHeartbeatTimeoutSeconds { get; set; } = 30;
}

public interface IMqttPublisher
{
    bool IsConnected { get; }
    Task PublishAsync(string topic, string payload, bool retain = false, CancellationToken cancellationToken = default);
}

public sealed class MqttHostedService : BackgroundService, IMqttPublisher
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
    private readonly IMqttClient _client;
    private readonly MqttSettings _settings;
    private readonly MqttBrokerStartupService _brokerStartup;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<DeviceHub> _hub;
    private readonly ILogger<MqttHostedService> _logger;
    private readonly BatteryStateOfChargeEstimator _batteryStateOfChargeEstimator;
    private readonly SemaphoreSlim _databaseLock = new(1, 1);
    private readonly string _clientId = $"solar-guard-server-{Guid.NewGuid():N}"[..32];

    public bool IsConnected => _client.IsConnected;

    public MqttHostedService(
        IOptions<MqttSettings> settings,
        MqttBrokerStartupService brokerStartup,
        IServiceScopeFactory scopeFactory,
        IHubContext<DeviceHub> hub,
        BatteryStateOfChargeEstimator batteryStateOfChargeEstimator,
        ILogger<MqttHostedService> logger)
    {
        _settings = settings.Value;
        _brokerStartup = brokerStartup;
        _scopeFactory = scopeFactory;
        _hub = hub;
        _batteryStateOfChargeEstimator = batteryStateOfChargeEstimator;
        _logger = logger;
        _client = new MqttFactory().CreateMqttClient();
        _client.ApplicationMessageReceivedAsync += HandleMessageAsync;
        _client.DisconnectedAsync += HandleDisconnectedAsync;

        var hasUsername = !string.IsNullOrWhiteSpace(_settings.Username);
        var hasPassword = !string.IsNullOrEmpty(_settings.Password);
        if (hasUsername != hasPassword)
            _logger.LogWarning("MQTT credentials are only partially configured; set both Mqtt:Username and Mqtt:Password when broker authentication is required");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _brokerStartup.StartupCheckCompleted.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        var failureCount = 0;
        var lastHeartbeatSweepAt = DateTime.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            if (DateTime.UtcNow - lastHeartbeatSweepAt >= HeartbeatSweepInterval())
            {
                await ExpireStaleDevicesAsync(stoppingToken);
                lastHeartbeatSweepAt = DateTime.UtcNow;
            }

            var retryLogged = false;

            try
            {
                var credentialsConfigured =
                    !string.IsNullOrWhiteSpace(_settings.Username) &&
                    !string.IsNullOrWhiteSpace(_settings.Password);

                _logger.LogInformation(
                    "Connecting to MQTT broker {Host}:{Port} as client {ClientId}; credentials configured: {CredentialsConfigured}; attempt {Attempt}",
                    _settings.Host, _settings.Port, _clientId,
                    credentialsConfigured, failureCount + 1);

                if (!credentialsConfigured)
                {
                    throw new InvalidOperationException(
                        "MQTT username and password must be configured.");
                }

                var options = new MqttClientOptionsBuilder()
                    .WithClientId(_clientId)
                    .WithTcpServer(_settings.Host, _settings.Port)
                    .WithCredentials(_settings.Username!, _settings.Password!)
                    .WithTlsOptions(tls => tls.UseTls())
                    .WithCleanSession()
                    .WithWillTopic(MqttTopics.ServerAvailability)
                    .WithWillPayload("offline")
                    .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                    .WithWillRetain(true);

                await _client.ConnectAsync(options.Build(), stoppingToken);

                _logger.LogInformation(
                    "Connected to MQTT broker {Host}:{Port} as client {ClientId}",
                    _settings.Host, _settings.Port, _clientId);

                await SubscribeAsync(stoppingToken);

                await PublishAsync(
                    MqttTopics.ServerAvailability,
                    "online",
                    retain: true,
                    stoppingToken);

                await FlushPendingAsync(stoppingToken);

                failureCount = 0;

                while (_client.IsConnected && !stoppingToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);

                    if (DateTime.UtcNow - lastHeartbeatSweepAt >= HeartbeatSweepInterval())
                    {
                        await ExpireStaleDevicesAsync(stoppingToken);
                        lastHeartbeatSweepAt = DateTime.UtcNow;
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failureCount++;

                var reconnectDelay = Math.Clamp(_settings.ReconnectSeconds, 1, 60);

                _logger.LogWarning(
                    ex,
                    "MQTT connection or session setup failed; reconnecting to {Host}:{Port} in {ReconnectDelaySeconds} seconds after attempt {Attempt}",
                    _settings.Host, _settings.Port, reconnectDelay, failureCount);

                retryLogged = true;

                if (_client.IsConnected)
                {
                    try
                    {
                        await _client.DisconnectAsync();
                    }
                    catch (Exception disconnectError)
                    {
                        _logger.LogWarning(
                            disconnectError,
                            "MQTT disconnect during reconnect cleanup failed");
                    }
                }
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                if (!_client.IsConnected && !retryLogged)
                {
                    failureCount++;

                    var reconnectDelay = Math.Clamp(_settings.ReconnectSeconds, 1, 60);

                    _logger.LogWarning(
                        "MQTT connection ended; reconnecting to {Host}:{Port} in {ReconnectDelaySeconds} seconds after attempt {Attempt}",
                        _settings.Host, _settings.Port, reconnectDelay, failureCount);
                }

                try
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(Math.Clamp(_settings.ReconnectSeconds, 1, 60)),
                        stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }


    public async Task PublishAsync(string topic, string payload, bool retain = false, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
            throw new InvalidOperationException("MQTT broker is not connected.");

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(retain)
            .Build();
        await _client.PublishAsync(message, cancellationToken);
    }

    private async Task SubscribeAsync(CancellationToken cancellationToken)
    {
        var filters = new[]
        {
            MqttTopics.TelemetryFilter,
            MqttTopics.StatusFilter,
            MqttTopics.EventsFilter,
            MqttTopics.AcknowledgementFilter,
            MqttTopics.AvailabilityFilter
        };
        var builder = new MqttClientSubscribeOptionsBuilder();
        foreach (var filter in filters)
            builder.WithTopicFilter(f => f.WithTopic(filter).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
        var result = await _client.SubscribeAsync(builder.Build(), cancellationToken);
        var subscribedCount = 0;
        foreach (var item in result.Items)
        {
            var resultCode = item.ResultCode.ToString();
            if (resultCode.StartsWith("GrantedQoS", StringComparison.Ordinal) || resultCode == "Success")
            {
                subscribedCount++;
                _logger.LogInformation("Subscribed to MQTT topic filter {TopicFilter} with result {ResultCode}", item.TopicFilter.Topic, resultCode);
            }
            else
            {
                _logger.LogWarning("MQTT broker rejected subscription to topic filter {TopicFilter} with result {ResultCode}", item.TopicFilter.Topic, resultCode);
            }
        }

        if (subscribedCount != filters.Length)
            throw new InvalidOperationException($"MQTT broker accepted {subscribedCount} of {filters.Length} topic subscriptions.");
    }

    private Task HandleDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        if (args.Exception is not null)
            _logger.LogWarning("Disconnected from MQTT broker {Host}:{Port}; reason {Reason}; error {ErrorMessage}",
                _settings.Host, _settings.Port, args.Reason, args.Exception.Message);
        else
            _logger.LogInformation("Disconnected from MQTT broker {Host}:{Port}; reason {Reason}", _settings.Host, _settings.Port, args.Reason);
        return Task.CompletedTask;
    }

    private TimeSpan DeviceHeartbeatTimeout() => TimeSpan.FromSeconds(Math.Clamp(_settings.DeviceHeartbeatTimeoutSeconds, 5, 3600));

    private TimeSpan HeartbeatSweepInterval() => TimeSpan.FromSeconds(Math.Clamp(_settings.DeviceHeartbeatTimeoutSeconds / 6, 1, 5));

    private async Task ExpireStaleDevicesAsync(CancellationToken cancellationToken)
    {
        await _databaseLock.WaitAsync(cancellationToken);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<SolarDbContext>();
            var now = DateTime.UtcNow;
            var timeout = DeviceHeartbeatTimeout();
            var onlineDevices = await db.Devices.Where(device => device.DeviceIdentifier.ToLower() != "server" && device.IsOnline)
                .ToListAsync(cancellationToken);
            var staleDevices = onlineDevices.Where(device => DeviceLivenessPolicy.ShouldExpire(device, now, timeout)).ToList();
            if (staleDevices.Count == 0) return;

            foreach (var device in staleDevices)
            {
                device.IsOnline = false;
                device.EspMqttConnected = false;
                device.EspWifiConnected = null;
                device.LastDisconnectReason = $"Heartbeat expired after {timeout.TotalSeconds:0} seconds without valid telemetry or availability.";
                db.DeviceEvents.Add(new DeviceEvent
                {
                    Device = device,
                    EventType = "HEARTBEAT_TIMEOUT",
                    Description = device.LastDisconnectReason,
                    Severity = "WARNING",
                    RecordedAt = now
                });
            }

            await db.SaveChangesAsync(cancellationToken);
            foreach (var device in staleDevices)
            {
                var update = new
                {
                    device.DeviceIdentifier,
                    device.IsOnline,
                    device.LastSeen,
                    device.LastAvailabilityAt,
                    device.LastConnectedAt,
                    device.LastTelemetryAt,
                    device.EspWifiConnected,
                    device.EspMqttConnected,
                    device.WifiIpAddress,
                    device.WifiRssiDbm,
                    device.LastDisconnectReason
                };
                await _hub.Clients.Group("devices").SendAsync("AvailabilityChanged", update, cancellationToken);
                await _hub.Clients.Group("devices").SendAsync("EventReceived", new
                {
                    device.DeviceIdentifier,
                    EventType = "HEARTBEAT_TIMEOUT",
                    Description = device.LastDisconnectReason,
                    Severity = "WARNING",
                    RecordedAt = now
                }, cancellationToken);
                _logger.LogWarning("Device {DeviceId} marked offline after heartbeat timeout of {TimeoutSeconds} seconds",
                    device.DeviceIdentifier, timeout.TotalSeconds);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check device heartbeat expiry; the MQTT connection loop will continue");
        }
        finally
        {
            _databaseLock.Release();
        }
    }

    private async Task FlushPendingAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SolarDbContext>();
        var now = DateTime.UtcNow;
        var expired = await db.DeviceCommands.Where(x => (x.Status == "Pending" || x.Status == "Sent") && x.ExpiresAt <= now).ToListAsync(cancellationToken);
        foreach (var item in expired) item.Status = "Expired";
        var configurations = await db.Devices.Include(x => x.Configuration)
            .Where(x => x.DeviceIdentifier.ToLower() != "server" && x.Configuration != null).ToListAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var device in configurations)
        {
            var config = device.Configuration!;
            var payload = JsonSerializer.Serialize(new
            {
                deviceId = device.DeviceIdentifier, standbyBrightness = config.StandbyBrightness,
                motionBrightness = config.MotionBrightness, motionHoldDuration = config.MotionHoldDuration,
                updatedAtUtc = config.UpdatedAt
            }, JsonOptions);
            await PublishAsync(MqttTopics.ForDevice(device.DeviceIdentifier, "config"), payload, retain: true, cancellationToken);
        }
        var onlineSinceUtc = now - DeviceHeartbeatTimeout();
        foreach (var device in configurations.Where(x => x.IsOnline && x.LastSeen >= onlineSinceUtc))
            await PublishPendingCommandsAsync(db, device.DeviceIdentifier, cancellationToken);
    }

    private async Task PublishPendingCommandsAsync(SolarDbContext db, string deviceId, CancellationToken cancellationToken)
    {
        if (!IsConnected) return;
        var now = DateTime.UtcNow;
        var onlineSinceUtc = now - DeviceHeartbeatTimeout();
        var commands = await db.DeviceCommands.Include(x => x.Device)
            .Where(x => x.Status == "Pending" && x.Device.DeviceIdentifier == deviceId && x.ExpiresAt > now &&
                        x.Device.IsOnline && x.Device.LastSeen >= onlineSinceUtc)
            .OrderBy(x => x.CreatedAt).Take(100).ToListAsync(cancellationToken);
        foreach (var command in commands)
        {
            var topic = MqttTopics.ForDevice(deviceId, "commands");
            await PublishAsync(topic, command.Payload, cancellationToken: cancellationToken);
            _logger.LogInformation("Published queued command {CommandId} for device {DeviceId} to MQTT topic {Topic}; awaiting device acknowledgement",
                command.CommandId, deviceId, topic);
            await db.Entry(command).ReloadAsync(cancellationToken);
            if (command.Status == "Pending")
            {
                command.Status = "Sent";
                await db.SaveChangesAsync(cancellationToken);
            }
        }
    }

    private async Task HandleMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var topic = args.ApplicationMessage.Topic;
        if (args.ApplicationMessage.PayloadSegment.Count > 16_384)
        {
            _logger.LogWarning("Ignored oversized MQTT payload on {Topic}", topic);
            return;
        }
        var payload = Encoding.UTF8.GetString(args.ApplicationMessage.PayloadSegment);
        try
        {
            var parts = topic.Split('/');
            if (parts.Length != 3 || parts[0] != "smartsolar" || !ValidDeviceId(parts[1]))
            {
                _logger.LogWarning("Ignored MQTT message on invalid topic {Topic}", topic);
                return;
            }
            if (parts[2] is not ("telemetry" or "status" or "availability" or "events" or "ack"))
            {
                _logger.LogWarning("Ignored MQTT message on unsupported topic {Topic}", topic);
                return;
            }
            if (!DeviceLivenessPolicy.IsPhysicalDeviceId(parts[1]))
            {
                _logger.LogDebug("Ignored reserved server-identity MQTT message before device lookup on {Topic}", topic);
                return;
            }
            if (!string.Equals(parts[1], _settings.DeviceId, StringComparison.Ordinal))
            {
                _logger.LogWarning("Ignored MQTT message for unconfigured device {DeviceId}; SolarGuard is configured for {ConfiguredDeviceId}", parts[1], _settings.DeviceId);
                return;
            }
            if (parts[2] == "telemetry" && args.ApplicationMessage.Retain)
            {
                _logger.LogDebug("Ignored retained telemetry for device {DeviceId}; retained data cannot refresh device liveness", parts[1]);
                return;
            }
            if (!DeviceMessageSourcePolicy.DeclaresPhysicalSource(payload))
            {
                _logger.LogWarning("Ignored MQTT {MessageType} message for device {DeviceId}; payload source must be physical", parts[2], parts[1]);
                return;
            }

            var telemetryMessage = parts[2] == "telemetry"
                ? DeserializeAndValidateTelemetry(payload, parts[1])
                : null;

            await _databaseLock.WaitAsync();
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<SolarDbContext>();
                var device = await GetOrCreateDeviceAsync(db, parts[1]);
                switch (parts[2])
                {
                    case "telemetry": await ProcessTelemetryAsync(db, device, telemetryMessage!); break;
                    case "status":
                    case "availability": await ProcessAvailabilityAsync(db, device, payload, topic, args.ApplicationMessage.Retain); break;
                    case "events": await ProcessEventAsync(db, device, payload); break;
                    case "ack": await ProcessAcknowledgementAsync(db, device, payload); break;
                    default: _logger.LogWarning("Ignored MQTT message on unsupported topic {Topic}", topic); break;
                }
            }
            finally { _databaseLock.Release(); }
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Ignored malformed MQTT JSON on {Topic}", topic);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Ignored invalid MQTT message on {Topic}", topic);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not process MQTT message on {Topic}", topic);
        }
    }

    private static TelemetryMessage DeserializeAndValidateTelemetry(string payload, string expectedDeviceId)
    {
        var message = JsonSerializer.Deserialize<TelemetryMessage>(payload, JsonOptions) ?? throw new JsonException("Empty telemetry payload.");
        var hasBatteryVoltage = message.BatteryVoltage.HasValue;
        var hasSolarVoltage = message.SolarVoltage.HasValue;
        if (!message.VoltageValid.HasValue || !message.BatteryVoltageValid.HasValue ||
            !message.SolarVoltageValid.HasValue || !message.SolarAvailable.HasValue)
            throw new ArgumentException("Telemetry must explicitly include all voltage validity fields.");
        if (!message.MasterLightEnabled.HasValue)
            throw new ArgumentException("Telemetry must explicitly include masterLightEnabled.");

        var batteryVoltageValid = message.BatteryVoltageValid.Value;
        var solarVoltageValid = message.SolarVoltageValid.Value;
        var voltageValid = batteryVoltageValid && solarVoltageValid;
        if (!string.Equals(message.DeviceId, expectedDeviceId, StringComparison.Ordinal) ||
            batteryVoltageValid != hasBatteryVoltage || solarVoltageValid != hasSolarVoltage ||
            message.VoltageValid.Value != voltageValid ||
            (message.SolarAvailable == true && !solarVoltageValid) ||
            message.MotionHoldRemainingSeconds is < 0 or > 3600 ||
            message.LegacyOperatingMode is not null and not "AUTO" ||
            (message.MasterLightEnabled == false && (message.LightEnabled || message.Brightness != 0)) ||
            (message.BatteryVoltage.HasValue && (!double.IsFinite(message.BatteryVoltage.Value) || message.BatteryVoltage is < 0 or > 60)) ||
            (message.SolarVoltage.HasValue && (!double.IsFinite(message.SolarVoltage.Value) || message.SolarVoltage is < 0 or > 100)) ||
            message.LdrValue is < 0 or > 1023 || message.Brightness is < 0 or > 100 ||
            message.UptimeSeconds < 0 ||
            message.ChargerState is not ("enabled" or "disabled" or "unavailable") ||
            (message.ChargerState == "unavailable" && message.ChargerReady) ||
            (message.ChargerState != "unavailable" && !message.ChargerReady))
            throw new ArgumentException("Telemetry values are outside the accepted ranges.");

        return message;
    }

    private async Task ProcessTelemetryAsync(SolarDbContext db, Device device, TelemetryMessage message)
    {
        var batteryVoltageValid = message.BatteryVoltageValid!.Value;
        var solarVoltageValid = message.SolarVoltageValid!.Value;
        var voltageValid = message.VoltageValid!.Value;
        var solarAvailable = message.SolarAvailable!.Value;

        var now = DateTime.UtcNow;
        var previous = await db.Telemetry.AsNoTracking().Where(x => x.DeviceId == device.Id).OrderByDescending(x => x.RecordedAt)
            .Select(x => new { x.IsNight, x.MotionDetected, x.MasterLightEnabled, x.LightEnabled }).FirstOrDefaultAsync();
        var telemetry = new Telemetry
        {
            Device = device,
            BatteryVoltage = message.BatteryVoltage,
            SolarVoltage = message.SolarVoltage,
            VoltageValid = voltageValid,
            BatteryVoltageValid = batteryVoltageValid,
            SolarVoltageValid = solarVoltageValid,
            SolarAvailable = solarAvailable,
            MotionHoldRemainingSeconds = message.MotionHoldRemainingSeconds,
            LdrValue = message.LdrValue,
            IsNight = message.IsNight,
            MotionDetected = message.MotionDetected,
            MasterLightEnabled = message.MasterLightEnabled!.Value,
            LightEnabled = message.LightEnabled,
            Brightness = message.Brightness,
            UptimeSeconds = message.UptimeSeconds,
            ChargerState = message.ChargerState,
            ChargerReady = message.ChargerReady,
            ChargingFeedbackAvailable = message.ChargingFeedbackAvailable,
            RecordedAt = now
        };
        db.Telemetry.Add(telemetry);
        var derivedEvents = new List<DeviceEvent>();
        void AddDerivedEvent(string eventType, string description)
        {
            var item = new DeviceEvent { Device = device, EventType = eventType, Description = description, Severity = "INFO", RecordedAt = now };
            derivedEvents.Add(item);
            db.DeviceEvents.Add(item);
        }
        if (previous is not null)
        {
            if (previous.IsNight != message.IsNight)
                AddDerivedEvent("DAY_NIGHT_TRANSITION", message.IsNight ? "Ambient light changed to night." : "Ambient light changed to day.");
            if (previous.MotionDetected != message.MotionDetected && message.MotionDetected)
                AddDerivedEvent("MOTION_DETECTED", "PIR sensor detected motion.");
            if (previous.MasterLightEnabled != message.MasterLightEnabled)
                AddDerivedEvent("LIGHT_ENABLE_CHANGED", message.MasterLightEnabled == true
                    ? "Automatic lighting enabled; the Nano follows ambient-light and motion sensors."
                    : "Automatic lighting disabled; the lamp output is forced off.");
            if (previous.LightEnabled != message.LightEnabled)
                AddDerivedEvent("LIGHT_STATE_CHANGED", message.LightEnabled ? "Lamp output is active." : "Lamp output is off.");
        }
        DeviceLivenessPolicy.MarkTelemetryReceived(device, now);
        await db.SaveChangesAsync();
        var batterySoc = _batteryStateOfChargeEstimator.Estimate(telemetry.BatteryVoltage, telemetry.BatteryVoltageValid,
            telemetry.RecordedAt, TimeSpan.FromSeconds(Math.Clamp(_settings.DeviceHeartbeatTimeoutSeconds, 5, 3600)));
        var view = new TelemetryView(device.DeviceIdentifier, telemetry.BatteryVoltage, telemetry.SolarVoltage, telemetry.VoltageValid,
            telemetry.BatteryVoltageValid, telemetry.SolarVoltageValid, telemetry.SolarAvailable, telemetry.LdrValue,
            telemetry.IsNight, telemetry.MotionDetected, telemetry.MasterLightEnabled, telemetry.LightEnabled, telemetry.Brightness,
            telemetry.UptimeSeconds, telemetry.RecordedAt, telemetry.ChargerState, telemetry.ChargerReady,
            telemetry.ChargingFeedbackAvailable, telemetry.MotionHoldRemainingSeconds, batterySoc.Percent, batterySoc.Status, batterySoc.IsEstimate);
        await _hub.Clients.Group("devices").SendAsync("TelemetryUpdated", view);
        _logger.LogInformation("Persisted telemetry for device {DeviceId}; SignalR dispatch completed for event {EventName} to group {Group}; batteryValid={BatteryValid}, solarValid={SolarValid}, solarAvailable={SolarAvailable}",
            device.DeviceIdentifier, "TelemetryUpdated", "devices", telemetry.BatteryVoltageValid, telemetry.SolarVoltageValid, telemetry.SolarAvailable);
        foreach (var item in derivedEvents)
            await _hub.Clients.Group("devices").SendAsync("EventReceived", new { device.DeviceIdentifier, item.EventType, item.Description, item.Severity, item.RecordedAt });
        await PublishPendingCommandsAsync(db, device.DeviceIdentifier, CancellationToken.None);
    }

    private async Task ProcessAvailabilityAsync(SolarDbContext db, Device device, string payload, string topic, bool retained)
    {
        var status = payload;
        string? reportedDisconnectReason = null;
        bool? reportedWifiConnected = null;
        bool? reportedMqttConnected = null;
        if (payload.StartsWith('{'))
        {
            var message = JsonSerializer.Deserialize<DeviceStatusMessage>(payload, JsonOptions) ?? throw new JsonException("Empty availability payload.");
            if (!string.Equals(message.DeviceId, device.DeviceIdentifier, StringComparison.Ordinal))
                throw new ArgumentException("Device identifier does not match topic.");
            if (message.IpAddress is not null && (!System.Net.IPAddress.TryParse(message.IpAddress, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork))
                throw new ArgumentException("Device IP address is invalid.");
            if (message.WifiRssiDbm is < -127 or > 0 || message.UptimeSeconds is < 0 ||
                (message.Status == "online" && (message.MqttConnected == false || message.WifiConnected == false)) ||
                message.WifiConnectionAttempts is < 0 or > 1_000_000 || message.MqttConnectionAttempts is < 0 or > 1_000_000 ||
                message.LastDisconnectReason is { Length: > 160 } || message.FirmwareVersion is { Length: > 64 })
                throw new ArgumentException("Device connection metadata is outside accepted limits.");
            status = message.Status;
            reportedWifiConnected = message.WifiConnected;
            reportedMqttConnected = message.MqttConnected;
            if (message.IpAddress is not null) device.WifiIpAddress = message.IpAddress;
            if (message.WifiConnected.HasValue) device.EspWifiConnected = message.WifiConnected;
            if (message.MqttConnected.HasValue) device.EspMqttConnected = message.MqttConnected;
            if (message.WifiRssiDbm.HasValue) device.WifiRssiDbm = message.WifiRssiDbm;
            if (message.WifiConnectionAttempts.HasValue) device.WifiConnectionAttempts = message.WifiConnectionAttempts;
            if (message.MqttConnectionAttempts.HasValue) device.MqttConnectionAttempts = message.MqttConnectionAttempts;
            reportedDisconnectReason = message.LastDisconnectReason;
            if (reportedDisconnectReason is not null) device.LastDisconnectReason = reportedDisconnectReason;
        }

        if (topic.EndsWith("/availability", StringComparison.Ordinal) && status is not ("online" or "offline"))
            throw new ArgumentException("Availability must be online or offline.");
        if (topic.EndsWith("/status", StringComparison.Ordinal) && status is not ("online" or "offline"))
            throw new ArgumentException("Status must be online or offline.");

        var now = DateTime.UtcNow;
        var reportedOnline = status == "online";
        // A received MQTT Last Will proves that the ESP MQTT session ended.
        // Wi-Fi cannot be inferred from that event, so keep it unknown unless
        // the status payload explicitly reports its state.
        if (!reportedOnline && !reportedMqttConnected.HasValue)
            device.EspMqttConnected = false;
        if (!reportedOnline && !reportedWifiConnected.HasValue)
            device.EspWifiConnected = null;
        var changed = DeviceLivenessPolicy.ApplyAvailability(device, reportedOnline, retained, now);
        if (!retained && reportedOnline)
            device.LastDisconnectReason = null;
        if (!device.IsOnline && !reportedOnline && reportedDisconnectReason is null)
            device.LastDisconnectReason = "Device reported offline; exact cause was not provided.";
        if (reportedOnline && retained)
            _logger.LogDebug("Ignored retained online state for device {DeviceId} as a fresh connection; waiting for live availability or telemetry", device.DeviceIdentifier);
        await db.SaveChangesAsync();
        if (changed)
        {
            var eventItem = new DeviceEvent { Device = device, EventType = device.IsOnline ? "CONNECTED" : "DISCONNECTED", Description = device.IsOnline ? "Device reported online." : device.LastDisconnectReason ?? "Device reported offline; exact cause unavailable.", Severity = device.IsOnline ? "INFO" : "WARNING", RecordedAt = DateTime.UtcNow };
            db.DeviceEvents.Add(eventItem);
            await db.SaveChangesAsync();
            await _hub.Clients.Group("devices").SendAsync("EventReceived", new { device.DeviceIdentifier, eventItem.EventType, eventItem.Description, eventItem.Severity, eventItem.RecordedAt });
        }
        // Refresh connected dashboards for each live heartbeat so last-seen is
        // visible immediately, even when the device was already online.
        if (changed || !retained)
        {
            var update = new { device.DeviceIdentifier, device.IsOnline, device.LastSeen, device.LastAvailabilityAt, device.LastConnectedAt, device.LastTelemetryAt, device.EspWifiConnected, device.EspMqttConnected, device.WifiIpAddress, device.WifiRssiDbm, device.LastDisconnectReason };
            await _hub.Clients.Group("devices").SendAsync("AvailabilityChanged", update);
        }
        if (!retained && reportedOnline)
            _logger.LogInformation("Received valid live device heartbeat for physical device {DeviceId}; online={IsOnline}",
                device.DeviceIdentifier, device.IsOnline);
        else
            _logger.LogInformation("Physical device {DeviceId} availability processed: online={IsOnline}; retained={IsRetained}",
                device.DeviceIdentifier, device.IsOnline, retained);
        if (device.IsOnline)
            await PublishPendingCommandsAsync(db, device.DeviceIdentifier, CancellationToken.None);
    }

    private async Task ProcessEventAsync(SolarDbContext db, Device device, string payload)
    {
        var message = JsonSerializer.Deserialize<DeviceEventMessage>(payload, JsonOptions) ?? throw new JsonException("Empty event payload.");
        if (!string.Equals(message.DeviceId, device.DeviceIdentifier, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(message.EventType) || message.EventType.Length > 64 ||
            string.IsNullOrWhiteSpace(message.Description) || message.Description.Length > 500 ||
            message.Severity is not ("INFO" or "WARNING" or "ERROR"))
            throw new ArgumentException("Device event is invalid.");

        var item = new DeviceEvent { Device = device, EventType = message.EventType, Description = message.Description, Severity = message.Severity, RecordedAt = DateTime.UtcNow };
        db.DeviceEvents.Add(item);
        await db.SaveChangesAsync();
        await _hub.Clients.Group("devices").SendAsync("EventReceived", new { device.DeviceIdentifier, item.EventType, item.Description, item.Severity, item.RecordedAt });
    }

    private async Task ProcessAcknowledgementAsync(SolarDbContext db, Device device, string payload)
    {
        var ack = JsonSerializer.Deserialize<CommandAcknowledgement>(payload, JsonOptions) ?? throw new JsonException("Empty command acknowledgement.");
        if (!string.Equals(ack.DeviceId, device.DeviceIdentifier, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(ack.CommandId) || ack.CommandId.Length > 64 ||
            ack.Status is not ("Succeeded" or "Failed" or "Expired"))
            throw new ArgumentException("Command acknowledgement is invalid.");

        _logger.LogInformation("Received MQTT device acknowledgement for {DeviceId}, command {CommandId}: {Status}",
            device.DeviceIdentifier, ack.CommandId, ack.Status);

        var command = await db.DeviceCommands.FirstOrDefaultAsync(x => x.CommandId == ack.CommandId && x.DeviceId == device.Id);
        if (command is null)
        {
            _logger.LogWarning("Received acknowledgement for unknown command {CommandId} from device {DeviceId}",
                ack.CommandId, device.DeviceIdentifier);
            return;
        }
        command.Status = ack.Status;
        command.AcknowledgedAt = DateTime.UtcNow;
        command.ResultMessage = (ack.Message ?? string.Empty)[..Math.Min((ack.Message ?? string.Empty).Length, 500)];
        await db.SaveChangesAsync();
        _logger.LogInformation("Persisted MQTT command acknowledgement for physical device {DeviceId}, command {CommandId}: {Status}",
            device.DeviceIdentifier, ack.CommandId, ack.Status);
        await _hub.Clients.Group("devices").SendAsync("CommandAcknowledged", new { ack.CommandId, ack.Status, ack.Message, command.AcknowledgedAt });
    }

    private static async Task<Device> GetOrCreateDeviceAsync(SolarDbContext db, string deviceId)
    {
        if (!DeviceLivenessPolicy.IsPhysicalDeviceId(deviceId))
            throw new ArgumentException("The reserved server identity cannot be stored as a physical device.", nameof(deviceId));
        var device = await db.Devices.Include(x => x.Configuration).FirstOrDefaultAsync(x => x.DeviceIdentifier == deviceId);
        if (device is not null) return device;
        device = new Device { DeviceIdentifier = deviceId, Name = deviceId, CreatedAt = DateTime.UtcNow };
        device.Configuration = new DeviceConfiguration { Device = device, StandbyBrightness = 30, MotionBrightness = 70, MotionHoldDuration = 30, UpdatedAt = DateTime.UtcNow };
        db.Devices.Add(device);
        await db.SaveChangesAsync();
        return device;
    }

    private static bool ValidDeviceId(string value) => value.Length is > 0 and <= 64 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_client.IsConnected)
        {
            try { await PublishAsync(MqttTopics.ServerAvailability, "offline", retain: true, cancellationToken); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not publish MQTT server shutdown status"); }
            try { await _client.DisconnectAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not disconnect from MQTT broker cleanly"); }
        }
        await base.StopAsync(cancellationToken);
    }
}
