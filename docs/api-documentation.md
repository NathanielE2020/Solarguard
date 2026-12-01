# REST API

Base URL: `http://localhost:5080`. Device IDs in routes are MQTT identifiers, for example `device001`. JSON names are camel case; database timestamps are UTC. The browser receives live SignalR events at `/hubs/devices` and can poll these endpoints when SignalR is unavailable.

| Method and route | Description |
|---|---|
| `GET /api/devices` | List devices and current configuration |
| `GET /api/devices/{deviceId}` | Device profile and availability |
| `GET /api/devices/{deviceId}/telemetry/latest` | Most recent telemetry and coarse voltage-only battery condition |
| `GET /api/devices/{deviceId}/telemetry/history?from=&to=&page=1&pageSize=100` | Filtered history; page size is capped at 500 |
| `GET /api/devices/{deviceId}/events?from=&to=&page=1&pageSize=100` | Filtered events; page size is capped at 500 |
| `GET /api/devices/{deviceId}/configuration` | Current device and lighting configuration |
| `PUT /api/devices/{deviceId}/configuration` | Save profile and lighting configuration; publish retained config when connected |
| `POST /api/devices/{deviceId}/commands` | Validate, persist, and publish or queue a short-lived device command |
| `GET /api/devices/{deviceId}/commands/{commandId}` | Read queued (`Pending`), sent (`Sent`), or acknowledged/expired command state |
| `GET /api/reports/{deviceId}/telemetry.csv?from=&to=` | Export at most 50,000 telemetry records |
| `GET /api/reports/{deviceId}/events.csv?from=&to=` | Export at most 50,000 event records |
| `GET /api/system/status` | MQTT connection state |

Example configuration request:

```json
{
  "name": "North Walkway",
  "location": "Campus north path",
  "standbyBrightness": 30,
  "motionBrightness": 70,
  "motionHoldDuration": 30
}
```

Example command request (body `deviceId` must match the route):

```json
{
  "deviceId": "device001",
  "command": "LIGHT_OFF",
  "value": null,
  "expiresAtUtc": "2026-11-10T13:00:00Z"
}
```

`LIGHT_ON` and `LIGHT_OFF` are master automatic-light enable commands. `LIGHT_ON` restores LDR/PIR operation and does not force the lamp on during daylight; `LIGHT_OFF` forces the lamp output to zero. Both commands require `value: null` and are accepted only while no prior light command is awaiting acknowledgement.

Validation errors return HTTP 400 with model details; an unknown device returns 404. A second master-light request is rejected while an earlier `LIGHT_ON`/`LIGHT_OFF` command is pending or sent. Commands/configuration accepted while MQTT is down return HTTP 202 and remain pending or saved for reconnect. A queued command is not published after its expiry. Write APIs require an authenticated SolarGuard operator/administrator and antiforgery validation.
