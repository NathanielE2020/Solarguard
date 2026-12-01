using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SolarGuard.Data;
using SolarGuard.Security;

namespace SolarGuard.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.DeviceOperator)]
[Route("api/reports/{deviceId}")]
public sealed class ReportsApiController(SolarDbContext db) : ControllerBase
{
    [HttpGet("telemetry.csv")]
    public async Task<IActionResult> TelemetryCsv(string deviceId, [FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken cancellationToken)
    {
        var device = await db.Devices.AsNoTracking().FirstOrDefaultAsync(x => x.DeviceIdentifier == deviceId, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        var query = db.Telemetry.AsNoTracking().Where(x => x.DeviceId == device.Id);
        if (from.HasValue) query = query.Where(x => x.RecordedAt >= from.Value.ToUniversalTime());
        if (to.HasValue) query = query.Where(x => x.RecordedAt <= to.Value.ToUniversalTime());
        var rows = await query.OrderBy(x => x.RecordedAt).Take(50000).ToListAsync(cancellationToken);
        var csv = new StringBuilder("recordedAtUtc,batteryVoltageV,solarVoltageV,voltageValid,ldrValue,isNight,motionDetected,masterLightEnabled,lightEnabled,brightnessPercent,uptimeSeconds,chargerState,chargerReady,chargingFeedbackAvailable\r\n");
        foreach (var x in rows)
            csv.AppendLine(string.Join(',', x.RecordedAt.ToString("O"), x.BatteryVoltage?.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                x.SolarVoltage?.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty, x.VoltageValid, x.LdrValue,
                x.IsNight, x.MotionDetected, x.MasterLightEnabled, x.LightEnabled, x.Brightness, x.UptimeSeconds, Quote(x.ChargerState),
                x.ChargerReady, x.ChargingFeedbackAvailable));
        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", $"{deviceId}-telemetry.csv");
    }

    [HttpGet("events.csv")]
    public async Task<IActionResult> EventsCsv(string deviceId, [FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken cancellationToken)
    {
        var device = await db.Devices.AsNoTracking().FirstOrDefaultAsync(x => x.DeviceIdentifier == deviceId, cancellationToken);
        if (device is null) return NotFound(new { error = "Device not found." });
        var query = db.DeviceEvents.AsNoTracking().Where(x => x.DeviceId == device.Id);
        if (from.HasValue) query = query.Where(x => x.RecordedAt >= from.Value.ToUniversalTime());
        if (to.HasValue) query = query.Where(x => x.RecordedAt <= to.Value.ToUniversalTime());
        var rows = await query.OrderBy(x => x.RecordedAt).Take(50000).ToListAsync(cancellationToken);
        var csv = new StringBuilder("recordedAtUtc,eventType,description,severity\r\n");
        foreach (var x in rows)
            csv.AppendLine(string.Join(',', Quote(x.RecordedAt.ToString("O")), Quote(x.EventType), Quote(x.Description), Quote(x.Severity)));
        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", $"{deviceId}-events.csv");
    }

    private static string Quote(string value)
    {
        if (value.Length > 0 && "=+-@".Contains(value[0])) value = "'" + value;
        return $"\"{value.Replace("\"", "\"\"")}\"";
    }
}
