# Dashboard guide

Open `http://localhost:5080` on the host computer. The device selector lists identities created by valid MQTT reports from the configured physical device. If the device has not reported, the selector and all telemetry views show a waiting state.

- **Overview** shows MQTT broker and physical-device connection state separately, plus reported battery and panel voltage, lighting brightness, uptime, controller mode, day/night, motion, LDR value, and recent events. Missing sensor readings display `No reading`; charger state displays `Unknown` until reported.
- **Analytics** plots stored telemetry and recorded device events only. A chart with no valid records shows an empty state instead of a generated series.
- **Lighting control** saves configuration and sends temporary commands. It does not claim the physical device executed a command until an acknowledgement arrives.
- **Device monitoring** shows the latest accepted telemetry, heartbeat status, host-to-broker connectivity, and reported warning/fault events.
- **Events & reports** filters stored event history and downloads CSV files.
- **Settings** stores display metadata and lighting configuration for a device that has reported.

The app has no production simulator, generated readings, automatic demo device, or telemetry fallback. Charging information reports the charger-enable output only. No current sensor is installed, so current, power, and Wh values are unavailable.
