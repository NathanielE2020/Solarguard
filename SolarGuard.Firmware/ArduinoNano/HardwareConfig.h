#pragma once

// Configured pin plan. Confirm each connection against the assembled harness
// and driver before applying battery/panel power.
#define SG_DEVICE_ID "device001"

static const uint8_t PIN_PIR = 4;                 // PIR digital output
// Most PIR modules assert HIGH on motion. Change only to match the module's
// documented output polarity; an open-collector output may also need a pull-up.
static const uint8_t PIR_ACTIVE_LEVEL = HIGH;
static const uint8_t PIN_LED_MOSFET_GATE = 5;      // OC0B lighting PWM; do not reconfigure Timer0 (millis)
static const uint8_t PIN_LDR_ADC = A0;             // LDR divider; dark is assumed to read lower
static const uint8_t PIN_SOLAR_VOLTAGE_ADC = A1;   // divider required; ratio must be calibrated
static const uint8_t PIN_BATTERY_VOLTAGE_ADC = A2; // divider required; ratio must be calibrated
static const uint8_t PIN_ESP_UART_RX = 3;         // Nano D3 RX <- ESP D6 TX / GPIO12 (3.3 V direct)
static const uint8_t PIN_ESP_UART_TX = 2;         // Nano D2 TX -> ESP D5 RX / GPIO14 (5 V to 3.3 V shifter)
static const uint8_t PIN_BUCK_CHARGER_ENABLE = 9; // D9 -> TIP41/IRF4905 ON/OFF driver input
static const uint8_t PIN_CHARGING_LED = 13;       // D13 -> charging-enable indicator; SPI is unused
// The configured driver is active HIGH: HIGH enables the MOSFET path, LOW disables it.
static const uint8_t BUCK_CHARGER_ENABLE_ACTIVE_LEVEL = HIGH;
static const uint8_t BUCK_CHARGER_ENABLE_INACTIVE_LEVEL =
    BUCK_CHARGER_ENABLE_ACTIVE_LEVEL == HIGH ? LOW : HIGH;
static const uint32_t CHARGING_LED_BLINK_INTERVAL_MS = 500;

// Charger supervision samples both divider inputs once per second and averages
// a few ADC readings to reject small amounts of noise without blocking delays.
static const uint32_t CHARGER_SAMPLE_INTERVAL_MS = 1000;
static const uint8_t VOLTAGE_ADC_SAMPLES = 4;
static const uint16_t VOLTAGE_ADC_MIN_VALID_RAW = 4;
static const uint16_t VOLTAGE_ADC_MAX_VALID_RAW = 1019;

static const uint32_t ESP_UART_BAUD = 9600;
static const uint32_t TELEMETRY_INTERVAL_MS = 5000;
// Must match the ESP8266 UART frame limit. 448 bytes leaves room for the
// existing maximum telemetry and command/configuration JSON without changing
// the newline-delimited protocol.
static const uint16_t UART_MAX_LINE_BYTES = 448;
// A maximum 448-byte 8-N-1 frame at 9600 baud takes about 0.47 seconds.
static const uint32_t UART_PARTIAL_FRAME_TIMEOUT_MS = 1000;

// Commission these against the assembled LDR divider. This proposed divider
// orientation is +5 V -> LDR -> A0 -> fixed resistor -> GND (dark reads lower).
static const uint16_t LDR_NIGHT_ENTER_RAW = 300;
static const uint16_t LDR_DAY_EXIT_RAW = 360;
// Ignore PIR transitions during its configurable power-up settling period.
static const uint32_t PIR_STARTUP_STABILIZATION_MS = 30000UL;
static const uint8_t DEFAULT_STANDBY_BRIGHTNESS_PERCENT = 20;
static const uint8_t DEFAULT_MOTION_BRIGHTNESS_PERCENT = 70;
static const uint16_t DEFAULT_MOTION_HOLD_DURATION_SECONDS = 10;

// User-confirmed divider wiring is 10 kOhm from the input to the ADC node and
// 1 kOhm from the ADC node to GND on both A1 and A2 (ratio 11:1). The user
// reports a 5.0 V Nano reference. Re-check the actual rail and resistor wiring
// before relying on physical readings.
// Keep voltage telemetry and charger supervision interlocked until both
// divider channels have been compared to a multimeter and this is commissioned.
static const bool VOLTAGE_SENSING_CALIBRATED = true;
static const float ADC_REFERENCE_VOLTS = 5.0f;
static const float SOLAR_DIVIDER_RATIO = 11.0f;
static const float BATTERY_DIVIDER_RATIO = 11.0f;
// Neutral initial factors. Calibrate each independently with a multimeter:
// factor = measured voltage / Nano's uncalibrated divider-scaled voltage.
// These values do not themselves mark sensing as commissioned; the separate
// VOLTAGE_SENSING_CALIBRATED interlock remains the commissioning switch.
static const float SOLAR_VOLTAGE_CALIBRATION_FACTOR = 1.0722f;
static const float BATTERY_VOLTAGE_CALIBRATION_FACTOR = 1.0216f;

// Battery-voltage hysteresis for the 3S pack. These thresholds supervise the
// switch only; they do not regulate charge current or provide CC/CV charging.
static const bool CHARGER_STAGE_VERIFIED = true;
static const float BATTERY_CHARGE_STOP_VOLTS = 12.60f;
static const float BATTERY_CHARGE_RESUME_VOLTS = 12.30f;
static const float BATTERY_VOLTAGE_MIN_VALID_VOLTS = 5.00f;
static const float BATTERY_VOLTAGE_MAX_VALID_VOLTS = 12.65f;
// Require at least this much measured solar input before allowing the switch.
// Confirm this threshold against the panel's loaded voltage before use.
static const float SOLAR_CHARGE_MIN_VOLTS = 5.00f;
static const float SOLAR_VOLTAGE_MAX_VALID_VOLTS = 24.4f;

