# MQTT protocol

Broker default: `127.0.0.1:1883`. Configure username and password; do not enable anonymous access. The default device ID is `device001`; SolarGuard accepts only the configured device ID. JSON is UTF-8. Commands/configuration use UTC ISO 8601 timestamps. The server timestamps received telemetry with its own UTC clock.

All device-originated MQTT JSON must include `"source":"physical"`. Messages without this marker or with another value are rejected before they can create a device row or update presence. This is a protocol assertion, not cryptographic device authentication; use Mosquitto credentials and topic ACLs to restrict publishers.

## Topics

| Topic | Publisher ? subscriber | QoS / retain | Purpose |
|---|---|---|---|
| `smartsolar/{deviceId}/telemetry` | ESP-01 ? app | 1 / no | Nano measurements and controller state forwarded by the ESP |
| `smartsolar/{deviceId}/status` | ESP-01 ? app | 1 / retained | ESP Wi-Fi/MQTT status snapshot |
| `smartsolar/{deviceId}/availability` | ESP-01 ? app | 1 / mixed | Retained initial state and live non-retained heartbeat; retained offline Last Will |
| `smartsolar/{deviceId}/events` | Device ? app | 1 / no | Device-reported events |
| `smartsolar/{deviceId}/commands` | App ? ESP-01 | 1 / no | Validated command forwarded to the Nano |
| `smartsolar/{deviceId}/ack` | ESP-01 ? app | 1 / no | Nano-confirmed command result |
| `smartsolar/{deviceId}/config` | App ? ESP-01 | 1 / retained | Latest lighting configuration |
| `smartsolar/server/availability` | App ? broker | 1 / retained | Application process Last Will and online state; not device presence |

## Telemetry

Production telemetry is produced by the Nano, framed over UART, then translated and published by the ESP-01. It contains `deviceId`, `source`, `voltageValid`, `batteryVoltageValid`, `solarVoltageValid`, `solarAvailable`, `batteryVoltage`, `solarVoltage`, `ldrValue`, `isNight`, `motionDetected`, `masterLightEnabled`, `lightEnabled`, `brightness`, `uptimeSeconds`, `motionHoldRemainingSeconds`, `chargerState`, `chargerReady`, and `chargingFeedbackAvailable`. There is no operating-mode field because lighting always runs the automatic algorithm when the master switch is enabled.

`masterLightEnabled` reports whether the automatic lighting controller is enabled. `lightEnabled` reports whether the lamp PWM output is currently active, and `brightness` reports the actual PWM percentage. When master lighting is disabled, the Nano forces output off; when enabled during daylight, the lamp remains off. Battery voltage is accepted only from 0?60 V and panel voltage from 0?100 V; LDR ADC is 0?1023, brightness is 0?100, and uptime is nonnegative. These are syntactic limits, not electrical certification. An invalid voltage input is represented as `null` with its validity field false. Solar availability is a voltage-threshold state, not a current measurement. The ESP adds `"source":"physical"` after receiving Nano telemetry; no application fallback fills absent measurements. Legacy telemetry that still reports a non-AUTO operating mode is rejected.

## Status and availability

Status JSON includes `deviceId`, `source`, `status`, `firmwareVersion`, `ipAddress`, `wifiConnected`, `mqttConnected`, `wifiRssiDbm`, connection-attempt counters, and an optional `lastDisconnectReason`. Availability JSON contains `deviceId`, `source`, and `status` (`online` or `offline`). The ESP Last Will is a retained `offline` JSON status. A retained old `online` snapshot does not establish fresh presence; a non-retained heartbeat or valid telemetry must confirm the device. The default heartbeat timeout is 30 seconds, configurable through `Mqtt:DeviceHeartbeatTimeoutSeconds`. `LastSeen` and connection timestamps are server receive times, not device wall-clock times.

## Events

Device-reported event JSON contains `deviceId`, `source`, `eventType`, `description`, and `severity`. Event type is at most 64 characters, description at most 500, and severity is `INFO`, `WARNING`, or `ERROR`. The backend derives day/night, motion-detected, light-state, and availability transition records from successive valid physical telemetry/status messages.

## Commands and acknowledgements

The server publishes commands only after validating device ID, type, value, and expiry, and stores each command first. The device must be recently available before SolarGuard publishes, and the API rejects a second `LIGHT_ON`/`LIGHT_OFF` while one is pending or sent. Pending commands may queue while MQTT is disconnected but expire after two minutes by default; the API allows at most five minutes. Devices must check expiry before executing.

Supported commands are `LIGHT_ON` and `LIGHT_OFF`; both require `value: null`. `LIGHT_ON` enables automatic LDR/PIR operation and never forces the lamp on during daylight. `LIGHT_OFF` immediately disables lamp output while battery and charger logic continue. The envelope uses `commandId`, `deviceId`, `command`, nullable `value`, and `expiresAtUtc`. An obsolete `SET_MODE_MANUAL` sent directly to MQTT reaches the Nano's safe rejection path and receives a command-ID-bound `Failed` result.

An acknowledgement includes `deviceId`, `source`, `commandId`, `status`, and `message`. The ESP publishes it only after receiving the Nano's command result. Status is `Succeeded`, `Failed`, or `Expired`; the database/API also uses `Pending` and `Sent`. Acknowledgements with unknown command IDs are ignored. Devices should deduplicate by `commandId` because QoS 1 can redeliver.

## Configuration

Retained configuration includes `deviceId`, `standbyBrightness`, `motionBrightness`, `motionHoldDuration`, and `updatedAtUtc`. The master-light-enabled flag is held in Nano RAM, defaults to enabled on boot, and is reported in telemetry; it is not part of retained configuration.

## Authentication

Mosquitto anonymous access is disabled in the supplied configuration. Keep web-app credentials in environment variables such as `Mqtt__Username` and `Mqtt__Password`; keep ESP Wi-Fi and MQTT credentials in its ignored local configuration header. Never commit credentials. Configure per-device topic ACLs, TLS, dashboard authentication, and network controls before production deployment.
