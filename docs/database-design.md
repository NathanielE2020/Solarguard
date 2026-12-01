# Database design

SQLite is accessed through Entity Framework Core 8. The initial schema is in `SolarGuard/Migrations`; the app runs `Database.Migrate()` during startup. UTC server receive times are used for database timestamps.

| Table | Purpose | Main constraints/indexes |
|---|---|---|
| `Devices` | Device identity, availability, last telemetry/availability/connection report, ESP IP/RSSI and latest reported disconnect reason | Unique `DeviceIdentifier` |
| `Telemetry` | One row per valid report, independent battery/solar validity, solar-availability state and optional motion countdown | FK to device; index `(DeviceId, RecordedAt)` |
| `DeviceEvents` | Sensor/controller events and availability transitions | FK to device; index `(DeviceId, RecordedAt)` |
| `DeviceConfigurations` | Current standby/motion brightness and hold duration | One-to-one FK and unique device index |
| `DeviceCommands` | Command payload, expiry, delivery/ack state | Unique `CommandId`; index `(DeviceId, CreatedAt)` |

Deleting a device cascades to its telemetry, events, configuration, and commands. The physical-data cleanup migration removes devices, telemetry, and events explicitly marked simulated, plus command results whose stored text confirms simulator execution. Other command records attached to a simulated device are copied to `ArchivedDeviceCommands` with their original device ID, payload, status, and timestamps before that device is removed. The archive is historical only and is not exposed as physical-device activity by the APIs. Unmarked records on other devices are preserved.

## Fields

Telemetry stores battery and panel voltage with combined and per-input validity, solar availability, optional motion-hold remaining seconds, LDR ADC reading, night/motion state, master-light-enabled state, actual PWM output state, brightness percentage, device uptime in seconds, charger enable state/readiness, and server `RecordedAt`. Historical rows have a null master-light-enabled state because the previous telemetry contract did not distinguish it. No current/power/energy or device calendar timestamp is stored. The device row keeps ESP-reported IP, Wi-Fi RSSI, connection-attempt counters, and last reported disconnection reason; connection timestamps are server receive times of live status messages.

Configuration stores standby and motion brightness (0–100%), motion hold duration (1–3600 seconds), and update time. Default settings are 30% standby and 70% motion brightness. The current migration removes the obsolete mode/timeout columns.

Commands store a unique command identifier, type, JSON envelope, pending/succeeded/failed/expired status, creation/expiry, optional acknowledgement time, and device result text. Expired commands are not replayed after an MQTT reconnect.

Apply or inspect migrations from the workspace root:

```powershell
dotnet tool restore
dotnet tool run dotnet-ef migrations list --project SolarGuard --startup-project SolarGuard
dotnet tool run dotnet-ef database update --project SolarGuard --startup-project SolarGuard
```


A fresh database stays empty until the configured ESP-01 publishes a valid MQTT message with `source` set to `physical`. Startup does not insert a default device. The cleanup migration preserves unmarked events and commands because their origin cannot be established from the database alone.
