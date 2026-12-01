namespace SolarGuard.Services;

public static class MqttTopics
{
    public const string TelemetryFilter = "smartsolar/+/telemetry";
    public const string StatusFilter = "smartsolar/+/status";
    public const string EventsFilter = "smartsolar/+/events";
    public const string AcknowledgementFilter = "smartsolar/+/ack";
    public const string AvailabilityFilter = "smartsolar/+/availability";
    public const string ServerAvailability = "smartsolar/server/availability";

    public static string ForDevice(string deviceId, string channel) => $"smartsolar/{deviceId}/{channel}";
}
