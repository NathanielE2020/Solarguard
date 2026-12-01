# SOLAR GUARD

cd "C:\Users\hp\Downloads\SMART_SOLAR-POWERRD_SYSTEM"
.\scripts\Start-SolarGuard.ps1



**Smart Solar-Powered Lighting System for Nigerian Campuses and Residential Estates**

SOLAR GUARD is a single ASP.NET Core MVC application for a local academic prototype. It stores telemetry and events in SQLite, receives MQTT messages from Mosquitto, serves a Razor/Bootstrap dashboard, exposes REST APIs, and broadcasts updates through SignalR. Production telemetry is accepted only from the configured physical device; when the device has not reported, the dashboard shows an explicit waiting or no-reading state.

## Current implementation

- .NET 8 MVC and Web API, EF Core 8 + SQLite migrations, MQTTnet, SignalR, Razor, Bootstrap 5, Chart.js.
- Overview, analytics, lighting control, monitoring, event/CSV reports, and settings pages.
- MQTT telemetry/status/events/availability/acknowledgements, retained configuration, QoS 1, LWT, reconnect loop, input validation, and short command expiry.
- Locally served SignalR and Chart.js browser builds, so real-time updates and charts do not depend on browser internet access.
- Computer-generated UTC database receive times. Device uptime remains a duration.
- Login-protected dashboard with a permanent Root Administrator and Operator roles, request-forgery protection, throttled login, and attributed device-command audits.
- Battery state-of-charge percentage is labeled as an estimate and interpolated from the configurable `BatteryStateOfCharge:VoltageCurve`; it is hidden for invalid or stale voltage.

**Physical hardware has not been tested by this run.** The Nano/ESP sketches use the stated pin plan: D4 PIR, D5 lighting PWM, D9 charger enable, A0 LDR, A1/A2 voltage inputs, and D3/D2 UART. The firmware uses the reported 10 kOhm/1 kOhm dividers and a configured 5.0 V ADC reference; verify the resistors, reference rail, readings, and driver protection with a meter and schematic before relying on them. The system has no current sensor or RTC and does not claim current, charging current, power, energy, or device calendar-time measurements. Voltage-based battery condition is an approximate estimate.

## Prerequisites on Windows

1. Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). Verify with `dotnet --list-sdks`.
2. Install [Eclipse Mosquitto for Windows](https://mosquitto.org/download/). The `mosquitto.exe`, `mosquitto_passwd.exe`, `mosquitto_pub.exe`, and `mosquitto_sub.exe` commands are used below. Add the install directory to PATH or invoke the executables by full path.
3. Allow NuGet access for the first `dotnet restore`.

## Configure Mosquitto authentication

Create a password file in an administrator PowerShell window (the command prompts for the password):

```powershell
New-Item -ItemType Directory -Force 'C:\ProgramData\mosquitto' | Out-Null
mosquitto_passwd -c 'C:\ProgramData\mosquitto\passwd' solarguard_device
```

Copy `deploy\mosquitto\mosquitto.conf` to `C:\ProgramData\mosquitto\mosquitto.conf`. Confirm its `password_file` path matches the file above. Run the broker in a terminal for a prototype:

```powershell
mosquitto -c 'C:\ProgramData\mosquitto\mosquitto.conf' -v
```

For a background service, configure the Mosquitto Windows service to use that config and grant its service identity read access to the password file and write access to the persistence/log directory. Keep anonymous access disabled. The supplied prototype config listens on all interfaces because a physical ESP8266 may connect over LAN; use a private network and firewall rule.

## Configure and start the web application

From the project root, open PowerShell and set credentials for this shell only (replace the placeholder values):

```powershell
$env:Mqtt__Host = '127.0.0.1'
$env:Mqtt__Port = '1883'
$env:Mqtt__Username = 'solarguard_device'
$env:Mqtt__Password = 'your-mosquitto-password'
$env:Mqtt__DeviceId = 'device001'
dotnet tool restore
dotnet restore SolarGuard.sln
dotnet tool run dotnet-ef database update --project SolarGuard --startup-project SolarGuard
dotnet build SolarGuard.sln
dotnet run --project SolarGuard
```

The app applies database migrations on startup and does not seed a device. A device row is created only after a valid physical-device MQTT message for the configured ID is received. SQLite is stored at `SolarGuard\solarguard.db`. Credentials are not stored in source. For persistent environment settings, use Windows Environment Variables or a deployment secret store; do not commit them.

On the first Development run, if no Root Administrator and no bootstrap credentials exist, open SolarGuard on the host computer. The login route redirects to a one-time **Create Root Administrator** screen, which accepts requests only from loopback (localhost). Once created, setup closes and subsequent runs show only the login page. If both `SolarGuard__BootstrapAdmin__Email` and `SolarGuard__BootstrapAdmin__Password` are supplied, SolarGuard provisions that root during startup instead. In non-Development deployments, both environment variables are required when no root exists; startup fails clearly if either is missing. There is no default account. On later starts, the existing Root Administrator is preserved and its password is never reset from environment variables. Clear the bootstrap password from the process/deployment configuration after initial setup. The Root Administrator manages Operators from **Users**; Operators can monitor the device and issue authorized commands but cannot manage accounts or access root-only settings and audit logs. New Operators receive a one-time temporary password and must change it at first sign-in. Lighting commands enable or disable the automatic LDR/PIR lighting controller; enabling automatic lighting does not force the lamp on during daylight. All command records include the signed-in requester.

The login page provides **Forgot password?** and **Forgot email?** links. Password reset uses a short-lived Identity reset token sent by SMTP; configure `Email__PublicBaseUrl`, `Email__Smtp__Host`, `Email__Smtp__FromAddress`, and optionally `Email__Smtp__Port` (default `587`), `Email__Smtp__FromName`, and `Email__Smtp__EnableSsl` (default `true`). If SMTP authentication is required, set both `Email__Smtp__Username` and `Email__Smtp__Password` as environment variables; do not put the password in source control. Reset requests use the same generic confirmation response whether an account exists, and delivery requires a working SMTP configuration. SolarGuard does not reveal account emails on the public login screen; Operators should ask the Root Administrator, and the Root Administrator should use the address entered during first-time setup.

On Windows, start SolarGuard from the repository root with `.\scripts\Start-SolarGuard.ps1`. The script prompts for the Mosquitto `solarguard_device` password without echoing it, supplies it to the app as `Mqtt__Password` for that run, and does not save it to a file.

To reset an existing Root Administrator password from an interactive PowerShell terminal, run from the `SolarGuard` project folder so the configured SQLite path resolves to the same database as the web app:

```powershell
cd "C:\path\to\SMART_SOLAR-POWERRD_SYSTEM\SolarGuard"
dotnet run --project .\SolarGuard.csproj -- --reset-root-password root@example.com
```

SolarGuard prompts for the new password twice without displaying it, enforces the configured Identity password policy, and records the reset in the security audit log. The command targets only the existing Root Administrator and exits without starting the web server or MQTT clients. This differs from `SolarGuard__BootstrapAdmin__Password`, which is only used when initially creating a root account.

Open `http://localhost:5080`. The app binds to `0.0.0.0:5080` for same-LAN access. If Mosquitto is temporarily unavailable, the website/API still starts and retries the broker connection.

On Windows, application startup checks for the `Mosquitto` service when the configured broker host is local. If the service is installed but stopped, SolarGuard requests that Windows start it, waits asynchronously for the service and broker port, and logs the result. Starting the service may require Windows permissions. If the service is missing, the log points to the [Eclipse Mosquitto Windows installer](https://mosquitto.org/download/); install and configure the service, then rerun the app. SolarGuard does not start a second broker process. A TCP check does not verify credentials: successful MQTT connection logs confirm the broker accepted the configured app credentials, and secrets are never logged. If the broker remains unavailable, the site and SignalR hub still start while the MQTT hosted client retries.

The dashboard starts the SignalR live view and retries dashboard API/hub updates automatically. Device presence is reported as **Online**, **Reconnecting**, or **Offline** based on broker state and fresh device availability/telemetry; broker connectivity alone never marks the device online. There are no dashboard connect/disconnect controls. The MQTT contract has no read-status request, so the dashboard shows the latest stored report. A retained old `online` status does not count as fresh after an application restart. The ESP retries Wi-Fi/MQTT autonomously.

Set `Mqtt:DeviceHeartbeatTimeoutSeconds` (or `Mqtt__DeviceHeartbeatTimeoutSeconds`) to configure the device heartbeat timeout; the default is 30 seconds and accepted values are clamped to 5–3600 seconds. When the timeout expires, SolarGuard marks the device offline and broadcasts a SignalR availability change. The last ESP connection timestamp is the server receive time of a live online report; failed attempts while the ESP is disconnected are visible only in the ESP/Nano serial diagnostics.

For ESP-01 Wi-Fi/MQTT configuration, copy `SolarGuard.Device/ESP8266/ESP8266LocalConfig.example.h` to `ESP8266LocalConfig.h` in that folder, enter the local Wi-Fi and MQTT credentials, and set `SOLARGUARD_MQTT_BROKER_IP` to the PC's current LAN IPv4 address. Do not set this to `127.0.0.1`. The local header is gitignored. The ESP uses DHCP and reconnects without blocking Nano lighting. Configure Mosquitto to listen on the PC LAN interface and allow TCP 1883 through the private Windows Firewall profile. The ASP.NET application should continue to use `127.0.0.1` when broker and app run on the PC.

## Physical-device data

There is no production simulator, demo publisher, automatic sample-data fallback, or startup device seeder. Before the ESP-01 sends its first valid message, `/api/devices` remains empty and dashboard readings show “No reading” or “Waiting for real device telemetry.” The first accepted message for the configured device ID creates its database identity and configuration.

The ESP-01 firmware marks its MQTT JSON with `"source":"physical"`; the backend accepts only that source marker, the configured device ID (default `device001`), and validated payloads. The marker is a protocol assertion, not cryptographic device authentication. Protect Mosquitto credentials and configure broker ACLs so only the ESP can publish device topics. MQTT, ESP Wi-Fi/MQTT, and physical-device presence are shown independently. A broker connection alone never marks the device online.

To check the real data path, start Mosquitto and SolarGuard, power the flashed Nano/ESP hardware, then inspect `/api/devices/device001/telemetry/latest` and `/api/devices/device001/telemetry/history`. The dashboard's empty states clear when accepted device telemetry arrives. Do not publish hand-written telemetry to the production broker.

## Access from a phone on the same Wi-Fi

1. Find the PC’s private IPv4 address with `ipconfig` (for example `192.168.1.20`).
2. On the PC, allow the app port on the private profile from an administrator PowerShell window:

   ```powershell
   New-NetFirewallRule -DisplayName 'SOLAR GUARD web (5080)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5080 -Profile Private
   ```

3. Open `http://192.168.1.20:5080` on the phone. `localhost` on the phone refers to the phone itself. Keep the PC and phone on the same trusted Wi-Fi; guest Wi-Fi/client isolation can block access.
4. If the physical ESP8266 connects to Mosquitto, allow TCP 1883 on the private profile as well and set its broker host to the PC’s LAN address. The app itself should continue using `127.0.0.1` when broker and app run on the same PC.

## Database and docs

See [architecture](docs/architecture.md), [database design](docs/database-design.md), [MQTT protocol](docs/mqtt-protocol.md), [API](docs/api-documentation.md), [dashboard guide](docs/dashboard-guide.md), [device integration](docs/device-integration.md), [hardware integration](docs/hardware-integration.md), and [testing guide](docs/testing-guide.md).

## Hosting and security

The current app uses authenticated web accounts, role-protected API actions, antiforgery protection for write requests, and a login rate limit. Its MQTT connection currently uses the configured host/port and username/password over plain MQTT TCP; the ESP sketch currently uses a plain `WiFiClient`. Keep port 1883 on a trusted private network and do not expose it to the public internet. A public/cloud MQTT broker requires TLS with certificate validation added and tested in both the ASP.NET client and ESP firmware. See the [hosting-readiness report](docs/hosting-readiness.md) for current free-tier limits, broker options, backup requirements, and deployment gaps. This project has not been deployed or tested against physical hardware.
