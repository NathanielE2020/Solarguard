using System.Text.Json;

namespace SolarGuard.Services;

/// <summary>Accepts only messages that explicitly identify themselves as device data.</summary>
public static class DeviceMessageSourcePolicy
{
    public static bool DeclaresPhysicalSource(string payload)
    {
        using var document = JsonDocument.Parse(payload);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
               document.RootElement.TryGetProperty("source", out var source) &&
               source.ValueKind == JsonValueKind.String &&
               source.GetString() == "physical";
    }
}
