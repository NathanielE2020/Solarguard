namespace SolarGuard.Models;

public sealed class Device
{
    public int Id { get; set; }
    public string DeviceIdentifier { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public bool IsOnline { get; set; }
    public DateTime? LastSeen { get; set; }
    public DateTime? LastTelemetryAt { get; set; }
    public DateTime? LastAvailabilityAt { get; set; }
    public DateTime? LastConnectedAt { get; set; }
    public string? WifiIpAddress { get; set; }
    public int? WifiRssiDbm { get; set; }
    public int? WifiConnectionAttempts { get; set; }
    public int? MqttConnectionAttempts { get; set; }
    public bool? EspWifiConnected { get; set; }
    public bool? EspMqttConnected { get; set; }
    public string? LastDisconnectReason { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public ICollection<Telemetry> Telemetry { get; set; } = new List<Telemetry>();
    public ICollection<DeviceEvent> Events { get; set; } = new List<DeviceEvent>();
    public DeviceConfiguration? Configuration { get; set; }
    public ICollection<DeviceCommand> Commands { get; set; } = new List<DeviceCommand>();
}
