namespace SolarGuard.Models;

public sealed class Telemetry
{
    public long Id { get; set; }
    public int DeviceId { get; set; }
    public Device Device { get; set; } = null!;
    public double? BatteryVoltage { get; set; }
    public double? SolarVoltage { get; set; }
    public bool VoltageValid { get; set; }
    public bool BatteryVoltageValid { get; set; }
    public bool SolarVoltageValid { get; set; }
    public bool SolarAvailable { get; set; }
    public int? MotionHoldRemainingSeconds { get; set; }
    public int LdrValue { get; set; }
    public bool IsNight { get; set; }
    public bool MotionDetected { get; set; }
    public bool? MasterLightEnabled { get; set; }
    public bool LightEnabled { get; set; }
    public int Brightness { get; set; }
    public long UptimeSeconds { get; set; }
    public string ChargerState { get; set; } = "unavailable";
    public bool ChargerReady { get; set; }
    public bool ChargingFeedbackAvailable { get; set; }
    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;
}
