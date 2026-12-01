namespace SolarGuard.Models;

public sealed class DeviceConfiguration
{
    public int Id { get; set; }
    public int DeviceId { get; set; }
    public Device Device { get; set; } = null!;
    public int StandbyBrightness { get; set; } = 30;
    public int MotionBrightness { get; set; } = 70;
    public int MotionHoldDuration { get; set; } = 30;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
