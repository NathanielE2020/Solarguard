# Physical hardware integration

## Status and assumptions

The repository contains separate Arduino Nano and ESP-01 sketches using the project pin assignments. The configured map is not an independently verified as-built wiring record, and this development run did not exercise physical hardware. Compare it with the assembled harness before applying battery or panel power.

The firmware keeps the Nano responsible for local sensing and the MOSFET output. The ESP-01 only carries configuration, telemetry and command results. Loss of Wi-Fi, MQTT, the broker or PC does not stop Nano AUTO operation. The Nano starts in AUTO after reset. No RTC/current sensor is assumed.

## Current firmware pin map (verify against the actual wiring)

| Function | Arduino Nano pin | Configured connection |
|---|---:|---|
| PIR signal | D4 | Active-high PIR output; confirm the module output voltage and warm-up behavior. |
| LED dimming | D5 PWM | Through a gate resistor to a logic-level N-channel MOSFET gate; 10 kΩ gate-to-source pull-down. |
| LDR divider | A0 | Proposed divider: +5 V → LDR → A0 → fixed resistor → GND; dark reads lower. |
| Solar voltage | A1 | User-reported 10 kOhm source-to-node and 1 kOhm node-to-ground divider (11:1); verify actual resistors and ADC voltage. |
| Battery voltage | A2 | User-reported 10 kOhm source-to-node and 1 kOhm node-to-ground divider (11:1); verify actual resistors and ADC voltage. |
| ESP UART receive | D3 | Nano RX ← ESP-01 TX (3.3 V logic direct). |
| ESP UART transmit | D2 | Nano TX → ESP-01 RX through a 5 V-to-3.3 V level shifter. |
| Charger enable | D9 | Digital ON/OFF control to the existing TIP41/IRF4905 driver; HIGH is configured as enabled. |
| Charge indicator | D13 | Indicator LED output; it reports charger-enable state, not measured charging current. |
| Common reference | GND | Nano, ESP regulator, sensor returns, divider bottoms and driver/battery negative must share the designed signal ground. |

These assignments match `SolarGuard.Firmware/ArduinoNano/HardwareConfig.h`; they describe the firmware, not a verified physical harness. D5 is the lighting PWM output and uses Timer0, which must remain configured for `millis()`. D9 is charger enable only, not PWM. D3/D2 carry `SoftwareSerial` at 9600 baud. `SoftwareSerial` is timing-sensitive and can delay Nano loop work while receiving/transmitting.

## ESP8266 module wiring and power

The current firmware uses SoftwareSerial on ESP8266 GPIO12 (TX to Nano D3) and GPIO14 (RX from Nano D2 through level shifting). These are the established project assignments and have not been changed. A standard ESP-01 exposes GPIO0/GPIO2 and UART0 GPIO1/GPIO3; it does **not** expose GPIO12/GPIO14. Therefore, compiling this sketch for the Generic ESP8266 target does not establish that it can run on a standard ESP-01 with the stated harness. Confirm the exact ESP8266 board/module exposes GPIO12/GPIO14 before attempting physical integration. Changing this pin map requires a separate wiring and firmware decision.

| ESP-01 pin | Connection |
|---|---|
| VCC | Regulated 3.3 V rail. Do not power from the Nano 3.3 V pin. |
| GND | Regulator ground and common signal ground. |
| GPIO12 (ESP firmware TX) | Nano D3 (Nano RX), 3.3 V signal. This pin is not exposed on a standard ESP-01. |
| GPIO14 (ESP firmware RX) | Nano D2 (Nano TX) through a proper 5 V-to-3.3 V level shifter. This pin is not exposed on a standard ESP-01. |
| EN / CH_PD | 3.3 V through a 10 kΩ pull-up. |
| RST | 3.3 V through a 10 kΩ pull-up; pull low only for reset. |
| GPIO0, GPIO2 | Keep pulled high for normal boot. Do not connect either to a signal that can pull it low during reset. |

Use a separate 3.3 V regulator rated for at least 500 mA transient output, with local decoupling near the module (for example, 100 µF bulk plus 0.1 µF ceramic). The ESP8266 operating supply is 2.5–3.6 V; its GPIO is not 5 V tolerant. Espressif documents approximately 80 mA average current and RF current peaks that require a supply with substantial transient headroom. Do not use a weak USB-to-serial adapter's 3.3 V output for normal operation. [Espressif ESP8266EX datasheet](https://documentation.espressif.com/0a-esp8266ex_datasheet_en.html), [hardware design guidelines](https://documentation.espressif.com/esp8266_hardware_design_guidelines_en.html).

For the Nano-TX-to-ESP-RX line, a divider such as 1 kΩ in series and 2 kΩ from ESP RX to GND produces about 3.3 V from 5 V. A proper 5 V-to-3.3 V logic shifter is preferred. ESP TX at 3.3 V can connect directly to Nano RX. Do not connect the two boards' power rails together unless the supply design explicitly supports it; do connect their grounds.

## Sensors, voltage dividers and LED power stage

- **LDR:** The code assumes the divider shown above, where darkness lowers A0. `LDR_NIGHT_ENTER_RAW=300` and `LDR_DAY_EXIT_RAW=360` are provisional starting values only. Read A0 in the installed enclosure in representative daylight and darkness, then set separated enter/exit thresholds to avoid chatter.
- **Solar and battery voltage:** The configured A1/A2 dividers are each reported as 10 kOhm from the source to the ADC node and 1 kOhm from the node to ground (11:1). `HardwareConfig.h` currently uses ratio 11.0 and a 5.0 V ADC reference, based on that supplied wiring information; verify the actual resistor values and compare calculated readings with a multimeter before relying on them. A1/A2 are independently validity-checked against configured ADC and voltage limits. Invalid inputs are published as JSON `null` with a false per-sensor validity field, never as a fabricated zero. Solar availability is a voltage-threshold state, not a current measurement.
- **LED output:** D5 is the lighting PWM output. Use a MOSFET/LED driver whose gate drive and current rating suit the actual load. The load must not be driven directly by the Nano pin.
- **Solar charger enable:** D9 is a digital HIGH/LOW signal to the existing TIP41/IRF4905 gate-driver circuit. Firmware uses battery hysteresis (resume at 12.30 V, stop at 12.60 V) and a configured solar-voltage minimum; it does not generate charger PWM, regulate current, or measure charging current. A battery BMS is not a substitute for a verified current-limited CC/CV charger stage. The actual driver polarity and charge-stage behavior still need bench verification.
- **PIR:** Check the PIR module's supply, output polarity, output voltage and startup settling time. The firmware uses active-high PIR input on D4 and ignores PIR input during the configurable 30-second startup stabilization interval. The LDR/PIR/PWM lighting loop remains nonblocking and local.
- **Protection:** D9 supervision uses the configured 12.30/12.60 V battery thresholds and disables on invalid voltage readings or unavailable solar input. No current, charger-feedback, thermal, or LED-driver feedback sensor is installed. Verify that the BMS, charger stage, LED driver, and independent fuses/protection are suitable before connecting the load.
- **Fuses and input protection:** Fit a fuse close to the battery positive terminal. Select its rating from the actual maximum load/fault current, conductor ampacity, battery/BMS limits, and the fuse holder's DC rating; add panel-side protection if required by the panel/controller manufacturers. The ratings and exact protection topology cannot be set from the information in this checkout. Add reverse-polarity and transient protection appropriate to the selected charger, driver, wiring length, and battery system.

## UART framing and messages

The link is 9600 baud, 8 data bits, no parity, 1 stop bit. Each frame is one UTF-8 JSON object followed by LF (`\n`); CR is ignored. Maximum frame body is 448 bytes. Both parsers discard an overlong frame up to its next newline. Unknown frame types, malformed JSON, device-ID mismatches, and invalid values are ignored or explicitly rejected.

ESP → Nano retained configuration:

```json
{"type":"configuration","deviceId":"device001","messageId":"cfg-5a69f158","standbyBrightness":30,"motionBrightness":70,"motionHoldDuration":30}
```

ESP → Nano command:

```json
{"type":"command","deviceId":"device001","commandId":"e3c9ccda4b224695aa75828b","command":"LIGHT_OFF","value":null,"remainingMs":118000}
```

The dashboard sends `LIGHT_ON` with `value:null` to enable automatic LDR/PIR operation and `LIGHT_OFF` with `value:null` to force the lamp output off. `LIGHT_ON` does not force illumination during daylight. `SET_MODE_MANUAL` is rejected by the Nano with a command-ID-bound failure result; brightness override commands are no longer supported.

`remainingMs` is computed by the ESP after checking the server's `expiresAtUtc` using network-synchronized UTC. A preflight rejection is also sent to the Nano with `rejectStatus` (`Failed` or `Expired`) and `rejectReason`; the Nano returns the result over UART. The ESP does not publish an MQTT command acknowledgement merely because it received the command.

Nano → ESP command result:

```json
{"type":"commandResult","deviceId":"device001","commandId":"e3c9ccda4b224695aa75828b","status":"Succeeded","message":"Command executed by Nano."}
```

The ESP publishes that result on `smartsolar/device001/ack` with `source:"physical"`. `Succeeded` is emitted only after the Nano applies the output/state and returns `commandResult`. The ATmega328P has 1 KB of EEPROM; a compile-time assertion checks that the configuration and 12-entry round-robin journal fit. The old timeout byte is read only while migrating existing standby/motion settings; the journal keeps its previous EEPROM offset. Each command result rotates to the next journal slot, spreading writes across the cache. A repeated ID still in the journal returns its cached result without repeating the operation. This protects UART retries and recent MQTT redelivery/reconnection cases, but it is bounded: an ID can be executed again if replayed after twelve newer results have displaced it. Light commands are absolute master-enable assignments, which limits the effect of such a replay. A hello exchange lets the Nano replay its latest cached result after ESP restart. If the Nano does not respond after three UART transmissions, the ESP publishes no success acknowledgement; the server command eventually expires as unacknowledged. The ATmega328P data sheet rates EEPROM endurance at at least 100,000 write/erase cycles per cell; this journal is not a permanent command ledger.

Nano → ESP telemetry is LF-framed JSON with `type`, `voltageValid`, compact UART flags `batteryValid`, `solarValid`, `solarAvailable`, and `motionRemaining`, plus `masterLightEnabled`, actual `lightEnabled` output state, brightness, and charger fields. The ESP maps these private-link fields to MQTT names including `batteryVoltageValid`, `solarVoltageValid`, `solarAvailable`, and `motionHoldRemainingSeconds`; `chargingFeedbackAvailable` remains false because no feedback sensor is installed. The worst-case expanded UART frame remains below the shared 448-byte frame limit. The ESP maps it to:

The ESP adds `source:"physical"` to the Nano-derived report and publishes the translated MQTT fields, including `voltageValid`, `batteryVoltageValid`, `solarVoltageValid`, `solarAvailable`, `motionHoldRemainingSeconds`, `chargerState`, `chargerReady`, and `chargingFeedbackAvailable:false`, on `smartsolar/device001/telemetry` at QoS 1, not retained. Voltage values remain null when their hardware inputs are invalid; no example sensor values are substituted. It subscribes at QoS 1 to `smartsolar/device001/commands` and retained `smartsolar/device001/config`. It publishes retained online availability/status only after both subscriptions succeed, and configures retained `offline` as the availability Last Will. The status topic carries the ESP IP, RSSI, attempt counters and last known disconnect reason. No current, charging current, power, energy, or calendar timestamp is published.

The backend's retained configuration contains only standby brightness, motion brightness, and motion hold. The Nano always runs the existing LDR/PIR automatic algorithm when `masterLightEnabled` is true. `LIGHT_OFF` immediately gates PWM to zero; `LIGHT_ON` restores automatic operation and does not illuminate the lamp during daylight. The telemetry fields `masterLightEnabled` and `lightEnabled` are distinct: the first reports the master switch, and the second reports whether the PWM output is currently active.

## Clock and disconnected behavior

The ESP requests UTC from `pool.ntp.org` and `time.nist.gov` after Wi-Fi connects; no RTC is added. If NTP has not synchronized, incoming commands are forwarded to the Nano as rejected `Failed` results and are not executed. Configure a reachable local NTP source if the physical LAN has no Internet access. The Nano uses `millis()` for uptime and motion hold and boots with master lighting enabled. Telemetry/config/command transport failures do not block its local loop.

The ESP-01 `Serial` UART is connected to the Nano and cannot also serve as a normal serial-monitor console. View the Nano USB serial output at 115200 baud. The startup report identifies the Nano, then reports ESP detection, Wi-Fi/IP/RSSI, MQTT connection, subscriptions and first telemetry publish. `[SYSTEM] Device communication: READY` is printed only after MQTT is connected, both QoS 1 subscriptions receive SUBACK, the Nano answers its hello frame, and a telemetry publish receives PUBACK. This confirms broker transport and the Nano link; it does not confirm that ASP.NET accepted or stored the telemetry. `Wi-Fi connected, waiting for DHCP IPv4 address` means the access point association succeeded but no address has been assigned yet. MQTT `127.0.0.1` would refer to the ESP itself; set the firmware broker host to the PC's current private LAN IP and allow that port only on the trusted LAN. The ASP.NET app on the same PC may continue using `127.0.0.1`.

## Arduino IDE setup and upload order

1. Install Arduino IDE and the Arduino AVR Boards package. Install ArduinoJson 6 from Library Manager.
2. Open `SolarGuard.Firmware/ArduinoNano/ArduinoNano.ino`, select **Arduino Nano** and **ATmega328P** (try **ATmega328P (Old Bootloader)** only if upload fails), then upload over USB. Initially leave the MOSFET/load disconnected. Use the Nano USB serial monitor at 115200 baud to inspect sensor raw values and diagnostics.
3. Install the ESP8266 boards package and the 256dpi `arduino-mqtt` library (Library Manager search term `lwmqtt`). Install ArduinoJson 6 if not already present.
4. Put the Wi-Fi SSID/password and MQTT password in local-only `SolarGuard.Device/ESP8266/ESP8266LocalConfig.h`. Set `SOLARGUARD_MQTT_BROKER_IP` there to the Windows PC current LAN IPv4 address (default `192.168.218.239`), and confirm port `1883` and username `solarguard_device`. Do not put real secrets in the example header or commit them. Keep port 1883 only on a trusted lab LAN.
5. Open `SolarGuard.Device/ESP8266/ESP8266.ino`, select **Generic ESP8266 Module** with flash size matching the actual ESP-01, flash mode DIO, and a conservative upload speed. Use a 3.3 V USB-to-serial adapter with 3.3 V logic, GPIO0 low during reset/upload, GPIO2 high, EN high, and RST high. Disconnect the Nano UART harness while flashing; reconnect it only after upload and power-off.
6. Power the Nano and ESP from their designed supplies with common ground. Verify Nano local LDR/PIR/PWM behavior with the load still isolated. Check the LDR thresholds and measure both divider ratios and ADC reference with a multimeter; adjust `HardwareConfig.h` if measurements differ. Compare the displayed raw/calculated readings before connecting the charger/LED power stages.
7. Start Mosquitto with a LAN listener, password authentication and a per-device ACL. Verify the broker is reachable from the ESP's Wi-Fi subnet; set a private-network firewall rule only. Start the ASP.NET app and confirm its existing MQTT worker is connected.
8. Power-cycle the device. Confirm `smartsolar/device001/availability` and `/status` become online, retained config is applied, and calibrated physical telemetry appears. Inspect `smartsolar/device001/telemetry` with `mosquitto_sub -q 1 -v`.
9. Use the master-light toggle. Confirm `LIGHT_OFF` is acknowledged and telemetry reports `masterLightEnabled:false`, `lightEnabled:false`, and `brightness:0`. Then send `LIGHT_ON`; confirm telemetry reports `masterLightEnabled:true`. In daylight, verify brightness remains zero; in darkness, verify the normal standby/PIR behavior resumes. Correlate command IDs across the app log, Nano USB diagnostic log, `smartsolar/device001/ack`, and the API/database. Check that an ack is absent if the Nano is disconnected and the command expires.
10. Disconnect Wi-Fi or stop Mosquitto and verify AUTO lighting, motion hold, and local output continue. Restore the network and confirm reconnection/resubscription. Do not leave the battery-powered LED load unattended during bench tests.

## Build and hardware validation boundary

## Reproducible local compile

Required third-party libraries (install these exact Library Manager names/versions):

- `ArduinoJson` 6.21.6, used by both sketches.
- `MQTT` 2.5.3 by Joel Gaehwiler/256dpi, used by the ESP sketch. The repository is named `arduino-mqtt`, but the Library Manager package name is `MQTT`.
- `SoftwareSerial` and `EEPROM` are included with the AVR core. `ESP8266WiFi`, `time.h`, `math.h`, and `string.h` come from the ESP8266 core/toolchain.

The installed `MQTT` API has QoS parameters on both `publish()` and `subscribe()`. The sketch passes QoS 1 for telemetry, acknowledgements, availability/status, the Last Will, and both subscriptions. This is broker-level QoS 1; application command success still depends on a Nano `commandResult`. Telemetry is not stored in a durable outbox: a failed QoS 1 telemetry publish is logged over the Nano USB diagnostic path and the next five-second report is the next attempt.

The following PowerShell commands install the pinned board cores and libraries, then compile the Nano and ESP-01 targets. Install `arduino-cli` first if it is not on PATH:

```powershell
arduino-cli core update-index --additional-urls https://arduino.esp8266.com/stable/package_esp8266com_index.json
arduino-cli core install arduino:avr@1.8.8
arduino-cli core install esp8266:esp8266@3.1.2 --additional-urls https://arduino.esp8266.com/stable/package_esp8266com_index.json
arduino-cli lib install ArduinoJson@6.21.6
arduino-cli lib install MQTT@2.5.3
arduino-cli compile --warnings all --fqbn arduino:avr:nano:cpu=atmega328 .\SolarGuard.Firmware\ArduinoNano
```

ESP-01 modules exist with different flash capacities. First identify the flash capacity printed on the module or read it with an ESP flash-ID tool, then compile with the matching layout. For a 512 KB module:

```powershell
arduino-cli compile --warnings all --fqbn esp8266:esp8266:generic:eesz=512K,FlashMode=dio .\SolarGuard.Device\ESP8266
```

For a 1 MB module, use `eesz=1M` instead of `eesz=512K`. The 512 KB layout without a filesystem has about 246 KB available for the sketch; confirm the compiler's size report fits the actual flash layout. The ESP8266EX datasheet specifies 512 KB minimum external flash with OTA disabled and 1 MB minimum with OTA enabled; this starter sketch does not implement OTA. `Generic ESP8266 Module` is the ESP-01 target in the ESP8266 core; do not choose a NodeMCU or ESP-12 board. On the Nano, `cpu=atmega328old` is only for uploading to boards with an old bootloader; the CPU target remains ATmega328P.

Final local compile on 18 November 2026 with Arduino CLI 1.5.1: Nano target `arduino:avr:nano:cpu=atmega328` used 27,766 bytes flash (90%) and 1,012 bytes SRAM (49%), leaving 1,036 bytes for stack/locals. ESP8266 Generic target with `eesz=512K` used 309,664 bytes flash (61% of the 499,696-byte layout) and 37,040 bytes global RAM (45%), leaving 44,880 bytes. Both sketches compiled with no reported warnings or errors. These are compiler results only; the ESP result is not evidence of compatibility with a standard ESP-01 because GPIO12/GPIO14 are not exposed there. No physical board, sensor, divider, regulator, MOSFET, battery, solar panel or LED load was exercised, so pin wiring, voltage accuracy, UART behavior under load, Wi-Fi/MQTT reconnection, command execution, charger behavior and electrical safety remain unverified.

