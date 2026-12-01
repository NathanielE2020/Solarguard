using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace SolarGuard.Contracts;

public sealed class TelemetryMessage
{
    public required string DeviceId { get; set; }
    public required double? BatteryVoltage { get; set; }
    public required double? SolarVoltage { get; set; }
    public required bool? VoltageValid { get; set; }
    public required bool? BatteryVoltageValid { get; set; }
    public required bool? SolarVoltageValid { get; set; }
    public required bool? SolarAvailable { get; set; }
    public int? MotionHoldRemainingSeconds { get; set; }
    public required int LdrValue { get; set; }
    public required bool IsNight { get; set; }
    public required bool MotionDetected { get; set; }
    public bool? MasterLightEnabled { get; set; }
    public required bool LightEnabled { get; set; }
    public required int Brightness { get; set; }
    // Accept this legacy wire key only to reject state reports from old firmware.
    [JsonPropertyName("operatingMode")]
    public string? LegacyOperatingMode { get; set; }
    public required long UptimeSeconds { get; set; }
    public required string ChargerState { get; set; }
    public required bool ChargerReady { get; set; }
    public required bool ChargingFeedbackAvailable { get; set; }
}

public sealed class DeviceStatusMessage
{
    public string DeviceId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? FirmwareVersion { get; set; }
    public string? IpAddress { get; set; }
    public bool? WifiConnected { get; set; }
    public int? WifiRssiDbm { get; set; }
    public bool? MqttConnected { get; set; }
    public long? UptimeSeconds { get; set; }
    public int? WifiConnectionAttempts { get; set; }
    public int? MqttConnectionAttempts { get; set; }
    public string? LastDisconnectReason { get; set; }
}

public sealed class DeviceEventMessage
{
    public string DeviceId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Severity { get; set; } = "INFO";
}

public sealed class CommandAcknowledgement
{
    public string DeviceId { get; set; } = string.Empty;
    public string CommandId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Message { get; set; }
}

public sealed class DeviceCommandRequest : IValidatableObject
{
    [Required, RegularExpression("^[A-Za-z0-9_-]{1,64}$")]
    public string DeviceId { get; set; } = string.Empty;

    [Required]
    public string Command { get; set; } = string.Empty;

    public int? Value { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var valid = Command switch
        {
            "LIGHT_ON" or "LIGHT_OFF" => Value is null,
            _ => false
        };
        if (!valid)
            yield return new ValidationResult("Supported commands are LIGHT_ON and LIGHT_OFF without a value.", [nameof(Command), nameof(Value)]);

        var expiry = ExpiresAtUtc ?? DateTime.UtcNow.AddMinutes(2);
        if (expiry <= DateTime.UtcNow || expiry > DateTime.UtcNow.AddMinutes(5))
            yield return new ValidationResult("Command expiry must be in the next five minutes.", [nameof(ExpiresAtUtc)]);
    }
}

public sealed class ConfigurationRequest
{
    [StringLength(120, MinimumLength = 1)]
    public string? Name { get; set; }

    [StringLength(160)]
    public string? Location { get; set; }

    [Range(0, 100)]
    public int StandbyBrightness { get; set; } = 30;

    [Range(0, 100)]
    public int MotionBrightness { get; set; } = 70;

    [Range(1, 3600)]
    public int MotionHoldDuration { get; set; } = 30;
}

public sealed record CommandEnvelope(
    string CommandId,
    string DeviceId,
    string Command,
    int? Value,
    DateTime ExpiresAtUtc);

public sealed record TelemetryView(
    string DeviceId,
    double? BatteryVoltage,
    double? SolarVoltage,
    bool VoltageValid,
    bool BatteryVoltageValid,
    bool SolarVoltageValid,
    bool SolarAvailable,
    int LdrValue,
    bool IsNight,
    bool MotionDetected,
    bool? MasterLightEnabled,
    bool LightEnabled,
    int Brightness,
    long UptimeSeconds,
    DateTime RecordedAt,
    string ChargerState,
    bool ChargerReady,
    bool ChargingFeedbackAvailable,
    int? MotionHoldRemainingSeconds,
    int? BatteryStateOfChargePercent,
    string BatteryStateOfChargeStatus,
    bool BatteryStateOfChargeIsEstimate);
