using SolarGuard.Models;

namespace SolarGuard.Services;

/// <summary>Centralizes freshness and reserved-identity rules for physical devices.</summary>
public static class DeviceLivenessPolicy
{
    public static bool IsPhysicalDeviceId(string? deviceId) =>
        !string.Equals(deviceId, "server", StringComparison.OrdinalIgnoreCase);

    public static bool IsFresh(DateTime? timestamp, DateTime now, TimeSpan timeout) =>
        timestamp is DateTime value && value >= now - timeout;

    public static void MarkTelemetryReceived(Device device, DateTime receivedAt)
    {
        device.IsOnline = true;
        // A valid telemetry MQTT packet could only arrive while the ESP had
        // both Wi-Fi and its MQTT session active.
        device.EspWifiConnected = true;
        device.EspMqttConnected = true;
        device.LastSeen = receivedAt;
        device.LastTelemetryAt = receivedAt;
    }

    /// <summary>
    /// Retained online status is only a broker snapshot; it cannot establish a live
    /// connection. Non-retained availability is the device heartbeat.
    /// </summary>
    public static bool ApplyAvailability(Device device, bool reportedOnline, bool retained, DateTime receivedAt)
    {
        var wasOnline = device.IsOnline;
        // A retained "online" packet is only the broker's last snapshot. It cannot
        // establish a connection, and it must not undo a fresh live observation.
        if (!retained || !reportedOnline)
            device.IsOnline = reportedOnline;

        if (!retained && reportedOnline)
        {
            device.LastAvailabilityAt = receivedAt;
            device.LastSeen = receivedAt;
            if (!wasOnline)
                device.LastConnectedAt = receivedAt;
        }

        return wasOnline != device.IsOnline;
    }

    public static bool ShouldExpire(Device device, DateTime now, TimeSpan timeout) =>
        device.IsOnline && !IsFresh(device.LastSeen, now, timeout);
}
