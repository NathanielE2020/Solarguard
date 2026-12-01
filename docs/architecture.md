# Architecture

## Data flow

```text
Arduino Nano ─UART─ ESP8266 ESP-01 ─MQTT─ Mosquitto on PC
     │                                      │
     └─ local lighting/safety               ├─ ASP.NET Core MQTT worker
                                            ├─ SQLite / EF Core
                                            └─ REST API + SignalR ─ Browser dashboard
```

The Arduino owns sensor sampling, day/night decisions, motion hold behavior, LED output, and hardware protection. The ESP8266 transports data and commands. The PC app persists valid physical-device data and broadcasts changes to browsers. The production dashboard displays only records accepted from the configured physical device. When no device report has arrived, it shows waiting and no-reading states.

The lighting controller must continue its local logic while Wi-Fi, MQTT, the web app, the database, or the host PC is unavailable. Lighting always uses the local LDR/PIR automatic algorithm. The master light command enables or disables that algorithm; enable does not force the lamp on during daylight, and disable forces the lamp output to zero. Commands and retained configuration are requests to the controller. They must never bypass its locally implemented protection. The Nano rejects expired commands and starts with automatic lighting enabled after reboot.

## ASP.NET Core services

- `MqttHostedService` maintains a reconnecting MQTT connection, validates incoming topic and JSON data, persists telemetry/events/availability/acknowledgements, flushes unexpired queued commands, and republishes retained configuration after a reconnect.
- MVC `DashboardController` serves the Razor pages.
- `DevicesApiController` serves device, telemetry, event, configuration, and command endpoints. EF Core parameterizes database operations.
- `ReportsApiController` exports telemetry and events as CSV (maximum 50,000 rows per export).
- `DeviceHub` broadcasts telemetry, availability, events, and acknowledgements over SignalR. The browser falls back to 10-second API polling if SignalR cannot connect.
- `SolarDbContext` stores data in SQLite. The application applies EF migrations at startup. It creates a device identity only after a valid message from the configured device ID is received; startup does not seed device rows.

## Device identity and timestamps

The default identifier is `device001`; it can be changed with `Mqtt__DeviceId`. IDs contain 1–64 ASCII letters, numbers, underscores, or hyphens. Incoming device uptime remains a duration. Server receive times are UTC computer timestamps; no calendar time is inferred from device uptime because the physical design has no RTC.

## Measurements and limits

Only battery voltage, panel voltage, LDR reading, day/night state, PIR motion, master-light-enable state, actual PWM output state, brightness, uptime, and availability are stored. The system has no current sensor; it does not measure charging/discharge current, power, or energy in Wh. It does not infer charging status without a charger status signal. Battery condition shown in the UI is a coarse voltage-only estimate and must not be treated as a calibrated state-of-charge value.

## Failure behavior

The site starts and serves its dashboard/API even when Mosquitto is down. MQTT retries every configured interval. Commands created while MQTT is unavailable stay pending only until their short expiry; the MQTT worker sends only commands whose expiry has not passed. A physical device must independently enforce the expiry and safety checks, since network delivery can be delayed. SQLite remains local to the host computer.

This is a local academic prototype. The MQTT broker can require credentials, but the dashboard/API has no user authentication or TLS by default. Do not expose either service directly to the public internet.
