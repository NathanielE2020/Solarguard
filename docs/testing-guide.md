# Testing guide

## Automated build and regression checks

From the workspace root:

```powershell
dotnet tool restore
dotnet restore SolarGuard.sln
dotnet build SolarGuard.sln
dotnet run --project SolarGuard.LivenessChecks
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\smoke-test.ps1 -BaseUrl http://127.0.0.1:5080
```

The liveness checks cover reserved device identities, real-source message validation, retained availability handling, heartbeat expiry, device API state, and SQLite migrations. The smoke script checks dashboard routes, APIs, command validation, CSV, and SignalR assets. It supports an empty database and verifies that no device is seeded automatically.

## Real MQTT/device check

1. Start the configured Mosquitto broker and SolarGuard. Confirm application logs show broker connection separately from physical device presence.
2. Flash the current Nano and ESP-01 firmware. The ESP must be configured with the configured device ID (default `device001`) and MQTT broker address/credentials.
3. Confirm the ESP reports Wi-Fi and MQTT state, publishes a fresh availability heartbeat, and forwards Nano telemetry over UART to `smartsolar/device001/telemetry`.
4. Check `/api/devices`, then `/api/devices/device001/telemetry/latest` and `/api/devices/device001/telemetry/history`. The first valid physical report creates the device row. Invalid, retained telemetry and messages without `source: "physical"` are ignored.
5. Open the dashboard and confirm fresh values/heartbeat appear. Disconnect the ESP and confirm it becomes OFFLINE after the configured heartbeat timeout. Do not use hand-authored MQTT telemetry on the production broker.

Database cleanup removes simulated devices and telemetry/events explicitly marked simulated. Simulator-confirmed command results are removed; other command rows associated with a simulated device are preserved in the `ArchivedDeviceCommands` history table because their execution origin is unknown. Unmarked data on other devices remains. No physical board or circuit is proven by these software checks; voltage calibration, sensor behavior, and electrical charging safety still require actual bench verification.
