using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SolarGuard.Security;
using SolarGuard.Services;

namespace SolarGuard.Controllers;

[ApiController]
[Authorize(Policy = AuthorizationPolicies.DeviceOperator)]
[Route("api/system")]
public sealed class SystemApiController(IMqttPublisher mqtt) : ControllerBase
{
    [HttpGet("status")]
    public IActionResult Status() => Ok(new { mqttConnected = mqtt.IsConnected, checkedAtUtc = DateTime.UtcNow });
}
