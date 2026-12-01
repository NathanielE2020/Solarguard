using Microsoft.Extensions.Options;

namespace SolarGuard.Services;

public sealed class BatteryStateOfChargeOptions
{
    public List<BatteryVoltageSocPoint> VoltageCurve { get; set; } = [];
}

public sealed class BatteryVoltageSocPoint
{
    public double Voltage { get; set; }
    public int Percent { get; set; }
}

public sealed record BatterySocEstimate(int? Percent, string Status, bool IsEstimate);

/// <summary>Interpolates a configurable resting-voltage curve; it is an estimate, not a fuel gauge.</summary>
public sealed class BatteryStateOfChargeEstimator(IOptions<BatteryStateOfChargeOptions> options)
{
    public BatterySocEstimate Estimate(double? voltage, bool valid, DateTime recordedAtUtc, TimeSpan maximumAge)
    {
        if (!valid) return new(null, "Invalid", true);
        if (voltage is not double value || !double.IsFinite(value)) return new(null, "Unavailable", true);
        if (recordedAtUtc < DateTime.UtcNow - maximumAge) return new(null, "Stale", true);

        var curve = options.Value.VoltageCurve;
        if (curve.Count < 2 || curve.Any(point => !double.IsFinite(point.Voltage) || point.Percent is < 0 or > 100))
            return new(null, "Unavailable", true);

        for (var i = 1; i < curve.Count; i++)
        {
            if (curve[i].Voltage <= curve[i - 1].Voltage || curve[i].Percent < curve[i - 1].Percent)
                return new(null, "Unavailable", true);
        }

        if (value < curve[0].Voltage || value > curve[^1].Voltage) return new(null, "Invalid", true);
        if (value == curve[0].Voltage) return new(curve[0].Percent, "Fresh", true);
        if (value == curve[^1].Voltage) return new(curve[^1].Percent, "Fresh", true);

        for (var i = 1; i < curve.Count; i++)
        {
            var lower = curve[i - 1];
            var upper = curve[i];
            if (value > upper.Voltage) continue;

            var fraction = (value - lower.Voltage) / (upper.Voltage - lower.Voltage);
            var percent = lower.Percent + fraction * (upper.Percent - lower.Percent);
            return new((int)Math.Round(percent, MidpointRounding.AwayFromZero), "Fresh", true);
        }

        return new(null, "Unavailable", true);
    }
}
