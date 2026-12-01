namespace SolarGuard.Models;

public sealed class DeviceEvent
{
    public long Id { get; set; }
    public int DeviceId { get; set; }
    public Device Device { get; set; } = null!;
    public string EventType { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string Severity { get; set; } = "INFO";
    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;
}
