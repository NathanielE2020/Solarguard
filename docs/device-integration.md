# Device integration notes

## Physical responsibility split

The Nano is intended to remain the autonomous controller: sample LDR and PIR, apply day/night and motion rules, and drive the LED output. The current starter firmware does not implement battery cutoff, thermal protection, current limiting, or LED-driver feedback; those must be provided and verified by the battery BMS, charger, and LED driver. The ESP8266 ESP-01 handles Wi-Fi/MQTT and transports JSON over UART. The PC is not part of the lighting control loop.

The panel’s approximate 12 V / 320 mA / 3.84 W label does not specify actual Vmp or Voc. Do not use those nameplate values as measured runtime panel voltage. Verify the proposed Nano pin map, reported divider ratios, charger driver and UART link against the actual schematic and harness before wiring or deployment. In particular, the ESP firmware's GPIO12/GPIO14 UART assignment is not available on a standard ESP-01 module; see [hardware integration](hardware-integration.md).

## UART application contract

The firmware defines one validated UTF-8 JSON object per newline at 9600 baud for status, configuration, telemetry, and Nano-confirmed command results. The Nano reports measured battery/panel voltages only after the divider/reference constants have been calibrated. Telemetry includes LDR ADC, day/night, PIR state, master-light-enabled state, actual LED output state, PWM percentage, and uptime. There is no operating-mode field because lighting is always automatic. It does not report charging current, power, Wh, or calendar time.

The ESP maps validated device telemetry to `smartsolar/device001/telemetry`, subscribes at QoS 1 to `smartsolar/device001/commands` and retained `smartsolar/device001/config`, then publishes online availability/status. On reconnect, it restores subscriptions before announcing online. It configures retained `offline` availability as its MQTT Last Will. Command IDs and values are bounded and validated. Because the device has no RTC, the ESP uses synchronized UTC from NTP to check `expiresAtUtc`; if time cannot be trusted, the command is forwarded to Nano for a negative result and not executed. The Nano uses `millis()` for uptime and motion hold and starts with automatic lighting enabled on boot. The Nano's hardware output still requires validation against the real LED driver and safety circuitry.

## Pending physical work

The Nano sketch and ESP8266 Generic 512 KB target were compiled locally, but neither was flashed or physically tested in this environment. The compile does not validate use on a standard ESP-01 because the configured UART pins GPIO12/GPIO14 are not exposed on that module. Hardware integration remains to be completed against the actual circuit: confirm the exact ESP8266 board and pins, calibrate sensors and dividers, verify UART logic, charger/BMS behavior, LED driver and safe cutoff values. Test autonomy by removing Wi-Fi and PC connectivity after electrical and firmware validation. See [hardware integration](hardware-integration.md) for pinned library versions and local compile commands.
