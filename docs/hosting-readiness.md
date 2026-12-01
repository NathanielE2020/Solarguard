# SolarGuard hosting readiness

**Reviewed:** 15 November 2026  
**Decision:** Ready for a controlled local-network demo after account provisioning; **not deployment-ready for a public Internet or remote-device deployment**. No deployment was performed as part of this review.

## What is in the project now

- ASP.NET Core 8 MVC/API, SQLite, an MQTT hosted client, and SignalR all run in one process. A deployment must keep that process alive for continuous MQTT reception and dashboard updates.
- Startup applies EF migrations. It creates Identity roles and can create the first Administrator from secret configuration. No default account or password is included.
- The browser requires sign-in. Administrator and Operator roles protect the API and dashboard; system configuration and user management are Administrator-only. Login has a five-attempt, fifteen-minute per-IP limiter, Identity lockout, antiforgery tokens, and protected auth cookies. Commands store the signed-in requester. Master-light commands require a recently available device, have bounded expiry, and duplicate light commands are rejected while another awaits acknowledgement.
- MQTT authentication is currently username/password over plain TCP. The ESP sketch uses `WiFiClient` and the ASP.NET MQTT client uses TCP; neither currently configures TLS/certificate validation. The existing `source: physical` payload marker is an assertion, not cryptographic identity.
- The dashboard's battery percentage is an estimate from the configurable lookup curve. It is not a calibrated state-of-charge sensor. Voltage under load, temperature, cell imbalance, ageing, and pack chemistry can make the estimate inaccurate. Invalid or stale samples do not show a percentage.

## Hosting choices

### Best fit while preserving the current architecture: one small Linux VM

Oracle Cloud Infrastructure currently lists Always Free compute in the tenancy home region: up to 2 Ampere OCPUs and 12 GB total memory under its monthly free-hour allowances, plus 200 GB Always Free block-volume storage. This may be sufficient for one small SolarGuard deployment with the app, SQLite, and Mosquitto on the same VM. Free capacity is not guaranteed; Oracle documents out-of-host-capacity cases. Confirm the current account eligibility, region, quotas, and terms before relying on it. [OCI Always Free resources](https://docs.oracle.com/en-us/iaas/Content/FreeTier/freetier_topic-Always_Free_Resources.htm)

The least disruptive architecture is a Linux VM with a persistent boot/data volume, SolarGuard as a systemd service, Mosquitto on the same host, and an HTTPS reverse proxy such as Caddy or Nginx. Keep the SQLite file on the persistent local volume. Open only HTTPS (443) to dashboard users; allow MQTT TLS (normally 8883) to the broker only after TLS is implemented and configured. Do not expose plain 1883. Keep SSH limited to administrator source addresses. This is a practical small demo design, not a high-availability design or a promise of free capacity or uptime.

### Managed broker option: EMQX Serverless

EMQX Cloud Serverless currently lists monthly free quotas of 1,000,000 session minutes, 1 GB of traffic, and 1,000,000 rule actions; its plan table lists TLS, username/password authentication, ACL, QoS 0/1/2, retained messages, and will messages. If a deployment exceeds quota with the default zero-spend limit, EMQX says it stops until the next quota period; configure spend controls and monitor use. [EMQX Serverless offer](https://www.emqx.com/en/cloud/serverless-mqtt), [plan features and quotas](https://docs.emqx.com/en/cloud/latest/price/plans.html), [quota behavior](https://docs.emqx.com/en/cloud/latest/faq/deploy.html)

This is **not plug-and-play with the current firmware**. Before using it, implement TLS with certificate/hostname validation in both ASP.NET and ESP firmware, set a broker hostname and TLS port, add the required root CA/trust configuration, and test the ESP-01's flash/RAM constraints. Do not disable certificate validation to make a demo connect. A cloud broker also does not host the ASP.NET app or preserve its SQLite database.

### Free web tiers: demo UI only, not the complete live system

- **Render Free** spins down a web service after 15 minutes without inbound HTTP traffic or inbound WebSocket messages. It takes about a minute to wake, and its filesystem is ephemeral: a local SQLite database is lost on restart, redeploy, and spin-down. Free services cannot attach persistent disks. Its free Postgres currently expires after 30 days. This makes the tier unsuitable for this always-running MQTT + SQLite arrangement. [Render free service limits](https://render.com/docs/free)
- **Azure App Service F1** is shared compute with no scale-out, 3 CPU minutes per five minutes, 60 CPU minutes/day, 1 GB storage, 1 GB memory per plan, and 165 MB bandwidth in the current limits table. Free-tier app certificates/custom domains have restrictions. These quotas and shared compute make it a demonstration target, not a dependable always-on MQTT worker. Do not place durable SQLite data on the app filesystem. [Microsoft App Service limits](https://learn.microsoft.com/en-us/azure/azure-resource-manager/management/azure-subscription-service-limits), [plan behavior](https://learn.microsoft.com/en-us/azure/app-service/overview-hosting-plans)
- **HiveMQ Cloud Serverless** is a poor new choice: HiveMQ states it retires the Serverless Free and Pay As You Go plans on **31 December 2026**, when clients can no longer connect and the clusters/data are deleted. [HiveMQ end-of-life notice](https://docs.hivemq.com/hivemq-cloud/serverless-end-of-life.html)

## Deployment configuration and secrets

Use environment variables or the hosting platform's secret store. The existing ASP.NET binding names are:

| Setting | Environment variable | Notes |
| --- | --- | --- |
| MQTT host | `Mqtt__Host` | Use `127.0.0.1` only when Mosquitto is on the same host. |
| MQTT port | `Mqtt__Port` | Current local broker uses `1883`; a TLS listener needs a code/config change first. |
| MQTT username | `Mqtt__Username` | Use a unique strong credential. |
| MQTT password | `Mqtt__Password` | Never put it in appsettings, source, documentation, or logs. |
| MQTT device ID | `Mqtt__DeviceId` | Keep `device001` for this physical device. |
| SQLite connection | `ConnectionStrings__SolarGuard` | Point to a persistent, writable local volume, e.g. `Data Source=/var/lib/solarguard/solarguard.db`. |
| First admin email | `SolarGuard__BootstrapAdmin__Email` | Set when provisioning the initial administrator. |
| First admin password | `SolarGuard__BootstrapAdmin__Password` | Secret-store value; satisfy the configured password policy. Remove it after the account is created. Leaving it configured causes that account to be granted Administrator on every startup. |
| Listener URL | `ASPNETCORE_URLS` | Set to the host's assigned address/port (for example `http://0.0.0.0:<assigned-port>` behind a TLS proxy); the current appsettings default is port 5080. |
| Data Protection key directory | `DataProtection__KeysPath` | Optional persistent, private directory on a mounted volume; use the same key ring across app replicas. The app persists keys there when configured. |

The `AllowedHosts` setting is currently `*`; set it to the actual public hostname before deployment. Put the web app behind HTTPS. This app does not currently enable forwarded-header middleware; before proxy hosting, add it before rate limiting and authentication, and trust only the proxy's actual addresses. Otherwise the per-IP login limiter sees the proxy address for every visitor; do not trust arbitrary `X-Forwarded-For` values. For containers/ephemeral hosts, configure `DataProtection__KeysPath` to a persistent, access-restricted volume and use the same key ring on every replica. The configured directory must be writable by the app identity and protected at rest by host/volume controls. If keys are lost, protected sign-in cookies and anti-forgery tokens stop validating and users must sign in again. [ASP.NET Core Data Protection configuration](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/overview?view=aspnetcore-8.0)

## MQTT and network protections required before remote use

1. Implement TLS with hostname and certificate-chain validation in both MQTT clients. ESP-01 firmware must use a TLS-capable client and a real trust strategy; pinning an IP address or using an insecure TLS mode is not acceptable.
2. Use separate MQTT identities for the app and device if the broker supports it. Apply least-privilege topic ACLs. For `device001`, allow the device to publish only its telemetry, status, events, availability, and acknowledgement channels and subscribe only to its command and configuration channels. Allow the app to subscribe to device reports and publish device commands/configuration and the server availability topic. Derive filters from `SolarGuard/Services/MqttTopics.cs`; preserve the existing topic names.
3. On the local prototype, keep 1883 and 5080 restricted to a trusted LAN with Windows Firewall. Never forward them from a home router to the public Internet. Disable anonymous broker access. Rotate a credential if the firmware header or device is exposed.
4. The payload's `source: physical` check does not authenticate the ESP. Broker credentials/ACLs and network TLS are needed to stop arbitrary publishers from impersonating a device.
5. Use HTTPS for browser login/session cookies. Set the real hostname in `AllowedHosts`, configure proxy trust narrowly, apply firewall rules, and do not leave admin/bootstrap secrets in shell history or deployment logs.

## Persistence, backups, and recovery

- SQLite is appropriate for a single app instance on a persistent local disk. Do not share one SQLite file across app replicas or use a general network share as the database location. Keep the database outside the deploy artifact and restrict filesystem permissions to the app identity.
- Before migrations or releases, create a consistent SQLite backup using SQLite's online backup API or stop the app and copy the closed database. A raw copy while SQLite is writing can be incomplete, particularly when WAL mode is active. Keep encrypted daily backups in a separate failure domain and test restoring one.
- Back up Mosquitto configuration, ACL/password files, and persistence data separately. Protect them with restrictive permissions; never include secrets in source control.
- Persist and back up the ASP.NET Data Protection key ring separately from the SQLite database. Restrict it to the app identity; do not lose it during container replacement.
- Monitor free broker traffic/session usage, host storage, database growth, backup success, certificate expiry, and the last physical heartbeat. A dashboard request only proves the web app is reachable; it does not prove the device or MQTT route is healthy.

## Before any public deployment

1. Choose the host and region; verify current free eligibility/quotas and set billing/spend alerts.
2. Add and test TLS for web and MQTT, a broker hostname, broker ACLs, and independently rotatable app/device secrets.
3. Configure persistent SQLite and `DataProtection__KeysPath` storage, backup-and-restore, and the production host URL/`AllowedHosts`/proxy settings.
4. Set bootstrap administrator secrets through a secret store, sign in once, remove the bootstrap secret, and create named Operator accounts.
5. Run the authorization, antiforgery, login throttling, master-light acknowledgement/expiry, MQTT reconnect, backup restore, and remote ESP certificate-validation checks against the actual hosting setup.
6. Keep physical electrical/charging validation separate. This report does not certify battery charging or hardware safety.

**No hosting provider was provisioned and no deployment or physical-hardware test was performed.**
