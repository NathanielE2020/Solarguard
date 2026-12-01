#include <Arduino.h>
#include <ArduinoJson.h>
#include <EEPROM.h>
#include <SoftwareSerial.h>
#include <avr/pgmspace.h>
#include <string.h>

#include "HardwareConfig.h"

namespace {

constexpr uint16_t CONFIG_MAGIC_V1 = 0x5347;
constexpr uint16_t CONFIG_MAGIC_V2 = 0x5348;
constexpr uint16_t COMMAND_MAGIC = 0x5343;
constexpr uint8_t COMMAND_CACHE_SLOTS = 12;
// Preserve the established EEPROM command-journal start across this config
// layout change so recently acknowledged command IDs remain deduplicated.
constexpr uint16_t EEPROM_COMMAND_JOURNAL_OFFSET = 8;
constexpr uint8_t RESULT_SUCCEEDED = 1;
constexpr uint8_t RESULT_FAILED = 2;
constexpr uint8_t RESULT_EXPIRED = 3;
constexpr uint16_t UART_PARSE_DOC_CAPACITY = 256;
constexpr uint16_t UART_RESPONSE_DOC_CAPACITY = 192;
// ArduinoJson stores object slots and flash-key copies in addition to JSON
// text. This needs more capacity than the serialized UART frame itself.
constexpr uint16_t TELEMETRY_DOC_CAPACITY = 512;
constexpr uint16_t UART_POST_ACK_SNAPSHOT_DELAY_MS = 1500;
constexpr uint16_t UART_TX_AFTER_RX_QUIET_MS = 100;

#define EQUAL_FLASH(value, literal) (strcmp_P((value), PSTR(literal)) == 0)

struct RuntimeFlags {
    uint8_t uartOverflow : 1;
    uint8_t isNight : 1;
    uint8_t motionSeen : 1;
    uint8_t daylightInitialized : 1;
    uint8_t espDetected : 1;
    uint8_t uartFrameStarted : 1;
};

static_assert(sizeof(RuntimeFlags) == 1, "Nano runtime flags must remain packed into one byte.");

struct LightingSnapshot {
    uint16_t ldrRaw;
    uint8_t brightness;
    bool pirPinHigh;
    bool pirReady;
    bool motionActive;
    uint16_t motionHoldRemainingSeconds;
};

struct ChargerReadings {
    uint16_t solarRaw;
    uint16_t batteryRaw;
    float solarUncalibratedVolts;
    float batteryUncalibratedVolts;
    float solarVolts;
    float batteryVolts;
    bool solarMeasurementValid;
    bool batteryMeasurementValid;
    bool valid;
};

enum ChargerState : uint8_t {
    CHARGER_DISABLED,
    CHARGER_ENABLED
};

enum RejectReasonCode : uint8_t {
    REJECT_NONE = 0,
    REJECT_UNSUPPORTED_COMMAND = 1,
    REJECT_INVALID_EXPIRY = 2,
    REJECT_CLOCK_UNSYNCHRONIZED = 3,
    REJECT_EXPIRED_BEFORE_NANO = 4,
    REJECT_EXPIRY_OVER_LIMIT = 5,
    REJECT_EXPIRED_WAITING_FOR_NANO = 6
};

SoftwareSerial espSerial(PIN_ESP_UART_RX, PIN_ESP_UART_TX);

struct LightingConfig {
    uint8_t standbyBrightness;
    uint8_t motionBrightness;
    uint16_t motionHoldSeconds;
};

// EEPROM compatibility reader for the prior configuration layout. Its old
// timeout byte is read only to validate the checksum, then discarded.
struct LegacyLightingConfig {
    uint8_t standbyBrightness;
    uint8_t motionBrightness;
    uint16_t motionHoldSeconds;
    uint8_t legacyTimeoutMinutes;
};

struct LegacyPersistedConfig {
    uint16_t magic;
    LegacyLightingConfig values;
    uint8_t checksum;
};

struct PersistedConfig {
    uint16_t magic;
    LightingConfig values;
    uint8_t checksum;
};

struct CommandRecord {
    uint16_t magic;
    uint32_t sequence;
    uint8_t outcome;
    char commandId[65];
    uint8_t checksum;
};

static_assert(EEPROM_COMMAND_JOURNAL_OFFSET + sizeof(CommandRecord) * COMMAND_CACHE_SLOTS <= 1024,
    "Nano EEPROM command-result journal exceeds the ATmega328P EEPROM capacity.");
static_assert(sizeof(LegacyPersistedConfig) == EEPROM_COMMAND_JOURNAL_OFFSET,
    "Legacy EEPROM configuration size changed; command journal offset must stay compatible.");

LightingConfig config = {
    DEFAULT_STANDBY_BRIGHTNESS_PERCENT,
    DEFAULT_MOTION_BRIGHTNESS_PERCENT,
    DEFAULT_MOTION_HOLD_DURATION_SECONDS
};

char uartLine[UART_MAX_LINE_BYTES + 1];
uint16_t uartLineLength = 0;
uint32_t lastUartByteAt = 0;
RuntimeFlags flags = {};

uint32_t lastMotionAt = 0;
bool masterLightEnabled = true;
uint32_t lastTelemetryAt = 0;
bool stateSnapshotPending = false;
uint32_t stateSnapshotDueAt = 0;
uint32_t pirStabilizationStartedAt = 0;
uint32_t lastChargingLedToggleAt = 0;
uint32_t lastChargerSampleAt = 0;
uint32_t lastChargerDiagnosticAt = 0;

constexpr uint32_t CHARGER_DIAGNOSTIC_INTERVAL_MS = 5000;
ChargerReadings chargerReadings = {};
ChargerState chargerState = CHARGER_DISABLED;
bool solarVoltageAvailable = false;
bool chargingLedOn = false;

LightingSnapshot updateLighting();
bool sendTelemetry(uint32_t now, const LightingSnapshot &snapshot);
void updateCharging(uint32_t now);
void scheduleStateSnapshot(uint32_t now);

const __FlashStringHelper *rejectReasonText(uint8_t code) {
    switch (code) {
        case REJECT_UNSUPPORTED_COMMAND: return F("Unsupported command or invalid value; Nano will not execute it.");
        case REJECT_INVALID_EXPIRY: return F("Invalid expiresAtUtc; Nano will not execute it.");
        case REJECT_CLOCK_UNSYNCHRONIZED: return F("UTC clock is not synchronized; Nano will not execute it.");
        case REJECT_EXPIRED_BEFORE_NANO: return F("Command expired before Nano execution.");
        case REJECT_EXPIRY_OVER_LIMIT: return F("Command expiry exceeds the five-minute server limit.");
        case REJECT_EXPIRED_WAITING_FOR_NANO: return F("Command expired while waiting for Nano.");
        default: return F("Command rejected before Nano execution.");
    }
}

uint8_t configChecksum(const LightingConfig &value) {
    return static_cast<uint8_t>(value.standbyBrightness ^ value.motionBrightness ^
        (value.motionHoldSeconds & 0xFF) ^ (value.motionHoldSeconds >> 8) ^ 0xA7);
}

uint8_t legacyConfigChecksum(const LegacyLightingConfig &value) {
    return static_cast<uint8_t>(value.standbyBrightness ^ value.motionBrightness ^
        (value.motionHoldSeconds & 0xFF) ^ (value.motionHoldSeconds >> 8) ^
        value.legacyTimeoutMinutes ^ 0xA7);
}

bool validConfig(const LightingConfig &value) {
    return value.standbyBrightness <= 100 && value.motionBrightness <= 100 &&
        value.motionHoldSeconds >= 1 && value.motionHoldSeconds <= 3600;
}

bool validLegacyConfig(const LegacyLightingConfig &value) {
    return value.standbyBrightness <= 100 && value.motionBrightness <= 100 &&
        value.motionHoldSeconds >= 1 && value.motionHoldSeconds <= 3600 &&
        value.legacyTimeoutMinutes >= 1 && value.legacyTimeoutMinutes <= 120;
}

void saveConfig();

void loadConfig() {
    PersistedConfig saved = {};
    EEPROM.get(0, saved);
    if (saved.magic == CONFIG_MAGIC_V2 && saved.checksum == configChecksum(saved.values) && validConfig(saved.values)) {
        config = saved.values;
        return;
    }

    LegacyPersistedConfig legacy = {};
    EEPROM.get(0, legacy);
    if (legacy.magic == CONFIG_MAGIC_V1 && legacy.checksum == legacyConfigChecksum(legacy.values) &&
        validLegacyConfig(legacy.values)) {
        config.standbyBrightness = legacy.values.standbyBrightness;
        config.motionBrightness = legacy.values.motionBrightness;
        config.motionHoldSeconds = legacy.values.motionHoldSeconds;
        saveConfig();
        Serial.println(F("[CONFIG] Removed timeout setting; migrated saved AUTO lighting values."));
    }
}

void saveConfig() {
    PersistedConfig saved = {};
    saved.magic = CONFIG_MAGIC_V2;
    saved.values = config;
    saved.checksum = configChecksum(config);
    EEPROM.put(0, saved);
}

uint8_t recordChecksum(const CommandRecord &record) {
    uint8_t value = static_cast<uint8_t>(record.sequence ^ (record.sequence >> 8) ^
        (record.sequence >> 16) ^ (record.sequence >> 24) ^ record.outcome ^ 0x5D);
    for (uint8_t i = 0; i < sizeof(record.commandId) && record.commandId[i] != '\0'; ++i)
        value = static_cast<uint8_t>((value << 1) | (value >> 7)) ^ static_cast<uint8_t>(record.commandId[i]);
    return value;
}

int commandRecordAddress(uint8_t slot) {
    return EEPROM_COMMAND_JOURNAL_OFFSET + static_cast<int>(slot) * static_cast<int>(sizeof(CommandRecord));
}

bool validRecord(const CommandRecord &record) {
    return record.magic == COMMAND_MAGIC && record.commandId[sizeof(record.commandId) - 1] == '\0' &&
        record.commandId[0] != '\0' && record.outcome >= RESULT_SUCCEEDED &&
        record.outcome <= RESULT_EXPIRED && record.checksum == recordChecksum(record);
}

bool findCommandRecord(const char *commandId, CommandRecord &match) {
    for (uint8_t slot = 0; slot < COMMAND_CACHE_SLOTS; ++slot) {
        CommandRecord candidate;
        EEPROM.get(commandRecordAddress(slot), candidate);
        if (validRecord(candidate) && strcmp(candidate.commandId, commandId) == 0) {
            match = candidate;
            return true;
        }
    }
    return false;
}

bool findNewestCommandRecord(CommandRecord &newest, uint8_t &newestSlot) {
    bool found = false;
    for (uint8_t slot = 0; slot < COMMAND_CACHE_SLOTS; ++slot) {
        CommandRecord candidate;
        EEPROM.get(commandRecordAddress(slot), candidate);
        if (validRecord(candidate) && (!found || candidate.sequence > newest.sequence)) {
            newest = candidate;
            newestSlot = slot;
            found = true;
        }
    }
    return found;
}

void saveCommandRecord(const char *commandId, uint8_t outcome) {
    CommandRecord record = {};
    CommandRecord newest = {};
    uint8_t newestSlot = 0;
    const bool hasPrevious = findNewestCommandRecord(newest, newestSlot);
    record.magic = COMMAND_MAGIC;
    record.sequence = hasPrevious ? newest.sequence + 1 : 1;
    record.outcome = outcome;
    strncpy(record.commandId, commandId, sizeof(record.commandId) - 1);
    record.commandId[sizeof(record.commandId) - 1] = '\0';
    record.checksum = recordChecksum(record);
    const uint8_t targetSlot = hasPrevious ? static_cast<uint8_t>((newestSlot + 1) % COMMAND_CACHE_SLOTS) : 0;
    EEPROM.put(commandRecordAddress(targetSlot), record);
}

const __FlashStringHelper *statusName(uint8_t outcome) {
    if (outcome == RESULT_SUCCEEDED) return F("Succeeded");
    if (outcome == RESULT_EXPIRED) return F("Expired");
    return F("Failed");
}

bool sendDocument(JsonDocument &document) {
    if (document.overflowed()) {
        Serial.println(F("Dropped UART JSON: document capacity exhausted."));
        return false;
    }
    const size_t expectedLength = measureJson(document);
    if (expectedLength == 0 || expectedLength > UART_MAX_LINE_BYTES) {
        Serial.println(F("Dropped UART JSON: frame exceeds the configured limit."));
        return false;
    }
    // Stage a complete, size-checked JSON line in the existing RX buffer before
    // writing any bytes to SoftwareSerial. Response IDs are copied by their
    // callers before this buffer is reused.
    const size_t length = serializeJson(document, uartLine, sizeof(uartLine));
    if (length != expectedLength) {
        Serial.println(F("Dropped UART JSON: serialization was truncated."));
        return false;
    }
    const size_t written = espSerial.write(reinterpret_cast<const uint8_t *>(uartLine), length);
    if (written != length) {
        Serial.println(F("Dropped UART JSON: SoftwareSerial write was incomplete."));
        espSerial.write('\n');
        return false;
    }
    espSerial.write('\n');
    return true;
}

void sendCommandResult(const char *commandId, uint8_t outcome, const __FlashStringHelper *message) {
    StaticJsonDocument<UART_RESPONSE_DOC_CAPACITY> response;
    response[F("type")] = F("commandResult");
    response[F("deviceId")] = F(SG_DEVICE_ID);
    response[F("commandId")] = commandId;
    response[F("status")] = statusName(outcome);
    response[F("message")] = message;
    const bool frameWritten = sendDocument(response);
    Serial.print(frameWritten
        ? F("[COMMAND] UART TX -> ESP type=commandResult result=written id=")
        : F("[COMMAND] UART TX -> ESP type=commandResult result=failed id="));
    Serial.print(commandId);
    Serial.print(F(" "));
    Serial.println(statusName(outcome));
}

void sendLatestCommandResult() {
    CommandRecord latest = {};
    uint8_t latestSlot = 0;
    const bool found = findNewestCommandRecord(latest, latestSlot);
    (void)latestSlot;

    StaticJsonDocument<UART_RESPONSE_DOC_CAPACITY> response;
    response[F("type")] = F("lastCommandResult");
    response[F("deviceId")] = F(SG_DEVICE_ID);
    if (found) {
        response[F("commandId")] = latest.commandId;
        response[F("status")] = statusName(latest.outcome);
        response[F("message")] = F("Nano command result recovered from EEPROM.");
    }
    sendDocument(response);

    // HELLO is the on-demand state reconciliation after an ESP/MQTT reconnect.
    // HELLO requests a one-time state snapshot after reconnect.
    scheduleStateSnapshot(millis());
}

void sendHelloAck()
{
    StaticJsonDocument<UART_RESPONSE_DOC_CAPACITY> response;
    response[F("type")] = F("hello_ack");
    response[F("deviceId")] = F(SG_DEVICE_ID);
    response[F("status")] = F("connected");

    if (sendDocument(response))
    {
        Serial.println(F("[UART] HELLO_ACK sent to ESP32."));
    }
    else
    {
        Serial.println(F("[UART] HELLO_ACK transmission failed."));
    }
}

void sendConfigurationResult(const char *messageId, const __FlashStringHelper *status, const __FlashStringHelper *message) {
    StaticJsonDocument<UART_RESPONSE_DOC_CAPACITY> response;
    response[F("type")] = F("configResult");
    response[F("deviceId")] = F(SG_DEVICE_ID);
    response[F("messageId")] = messageId;
    response[F("status")] = status;
    response[F("message")] = message;
    sendDocument(response);
}

void applyConfiguration(JsonDocument &document) {
    const char *deviceId = document[F("deviceId")] | "";
    const char *messageId = document[F("messageId")] | "";
    char responseMessageId[13];
    const size_t messageIdLength = strlen(messageId);
    bool validMessageId = messageIdLength == sizeof(responseMessageId) - 1 && strncmp(messageId, "cfg-", 4) == 0;
    for (size_t i = 4; validMessageId && i < messageIdLength; ++i) {
        const char value = messageId[i];
        validMessageId = (value >= '0' && value <= '9') || (value >= 'a' && value <= 'f');
    }
    if (!validMessageId) {
        Serial.println(F("[UART] Rejected ESP frame reason=invalid configuration message ID."));
        return;
    }
    memcpy(responseMessageId, messageId, messageIdLength + 1);
    const int standby = document[F("standbyBrightness")] | -1;
    const int motion = document[F("motionBrightness")] | -1;
    const int hold = document[F("motionHoldDuration")] | -1;

    if (!EQUAL_FLASH(deviceId, SG_DEVICE_ID) || standby < 0 || standby > 100 ||
        motion < 0 || motion > 100 || hold < 1 || hold > 3600) {
        sendConfigurationResult(responseMessageId, F("Failed"), F("Configuration failed Nano validation."));
        return;
    }

    config.standbyBrightness = static_cast<uint8_t>(standby);
    config.motionBrightness = static_cast<uint8_t>(motion);
    config.motionHoldSeconds = static_cast<uint16_t>(hold);
    saveConfig();

    sendConfigurationResult(responseMessageId, F("Succeeded"), F("Configuration applied by Nano."));
    scheduleStateSnapshot(millis());
    Serial.println(F("Retained configuration applied."));
}

bool commandHasNoValue(JsonDocument &document) {
    return document[F("value")].isNull();
}

bool validCommandId(const char *value, size_t length) {
    if (length == 0 || length > 64) return false;
    for (size_t i = 0; i < length; ++i) {
        const char c = value[i];
        if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
              (c >= '0' && c <= '9') || c == '_' || c == '-')) return false;
    }
    return true;
}

void executeCommand(JsonDocument &document) {
    const char *deviceId = document[F("deviceId")] | "";
    const char *commandId = document[F("commandId")] | "";
    const char *command = document[F("command")] | "";
    const size_t idLength = strlen(commandId);
    const long remainingValue = document[F("remainingMs")] | 0L;

    if (!EQUAL_FLASH(deviceId, SG_DEVICE_ID) || !validCommandId(commandId, idLength)) {
        Serial.println(F("[COMMAND] Rejected UART command: device ID or command ID invalid."));
        return;
    }
    Serial.print(F("[COMMAND] UART RX <- ESP type=command id="));
    Serial.print(commandId);
    Serial.print(F(" name="));
    Serial.println(command);

    CommandRecord cached;
    if (findCommandRecord(commandId, cached)) {
        Serial.print(F("[COMMAND] Duplicate id="));
        Serial.println(commandId);
        sendCommandResult(cached.commandId, cached.outcome, F("Duplicate command; returning cached Nano result."));
        scheduleStateSnapshot(millis());
        return;
    }
    strncpy(cached.commandId, commandId, sizeof(cached.commandId) - 1);
    cached.commandId[sizeof(cached.commandId) - 1] = '\0';
    commandId = cached.commandId;

    const char *rejectStatus = document[F("rejectStatus")] | "";
    const uint8_t rejectCode = document[F("rejectCode")] | static_cast<uint8_t>(REJECT_NONE);
    if (EQUAL_FLASH(rejectStatus, "Expired") || EQUAL_FLASH(rejectStatus, "Failed")) {
        const uint8_t rejectedOutcome = EQUAL_FLASH(rejectStatus, "Expired") ? RESULT_EXPIRED : RESULT_FAILED;
        Serial.print(F("[COMMAND] ESP preflight rejection id="));
        Serial.print(commandId);
        Serial.print(F(" status="));
        Serial.println(statusName(rejectedOutcome));
        saveCommandRecord(commandId, rejectedOutcome);
        sendCommandResult(commandId, rejectedOutcome, rejectReasonText(rejectCode));
        scheduleStateSnapshot(millis());
        return;
    }

    if (remainingValue <= 0 || remainingValue > 300000L) {
        Serial.print(F("[COMMAND] Expired before execution id="));
        Serial.println(commandId);
        saveCommandRecord(commandId, RESULT_EXPIRED);
        sendCommandResult(commandId, RESULT_EXPIRED, rejectReasonText(REJECT_EXPIRED_BEFORE_NANO));
        scheduleStateSnapshot(millis());
        return;
    }

    const uint32_t now = millis();
    uint8_t outcome = RESULT_SUCCEEDED;
    const bool noValue = commandHasNoValue(document);
    const bool obsoleteManualCommand = EQUAL_FLASH(command, "SET_MODE_MANUAL");

    if (EQUAL_FLASH(command, "LIGHT_ON") && noValue) {
        masterLightEnabled = true;
    } else if (EQUAL_FLASH(command, "LIGHT_OFF") && noValue) {
        masterLightEnabled = false;
    } else if (obsoleteManualCommand) {
        outcome = RESULT_FAILED;
    } else {
        outcome = RESULT_FAILED;
    }

    if (outcome == RESULT_SUCCEEDED) {
        // Output is applied by the local control loop before this result is sent.
        const LightingSnapshot applied = updateLighting();
        Serial.print(F("[COMMAND] Applied id="));
        Serial.print(commandId);
        Serial.print(F(" masterLightEnabled="));
        Serial.print(masterLightEnabled ? F("true") : F("false"));
        Serial.print(F(" brightness="));
        Serial.print(applied.brightness);
        Serial.print(F("% requested PWM="));
        Serial.println(static_cast<uint8_t>((static_cast<uint16_t>(applied.brightness) * 255U) / 100U));
        saveCommandRecord(commandId, outcome);
        sendCommandResult(commandId, outcome, F("Command executed by Nano."));
        // Give ESP time to forward the command ACK over MQTT before the
        // one-shot state snapshot arrives. The local automatic controller,
        // charger, periodic telemetry, and UART receiver continue running.
        scheduleStateSnapshot(millis());
    } else {
        saveCommandRecord(commandId, outcome);
        const __FlashStringHelper *reason = obsoleteManualCommand
            ? F("Manual mode is no longer supported; use LIGHT_ON or LIGHT_OFF to enable or disable automatic lighting.")
            : F("Unsupported command or invalid command value.");
        Serial.print(F("[COMMAND] Rejected id="));
        Serial.print(commandId);
        Serial.print(F(" reason="));
        Serial.println(reason);
        sendCommandResult(commandId, outcome, reason);
        scheduleStateSnapshot(millis());
    }
}

void printEspDiagnostic(const char *message, unsigned long espUptimeMs,
                        bool wifiConnected, bool mqttConnected, const char *ipAddress) {
    Serial.print(F("[ESP uptime="));
    Serial.print(espUptimeMs);
    Serial.print(F("ms] "));
    Serial.println(message);

    Serial.print(F("[ESP] Wi-Fi state="));
    Serial.print(wifiConnected ? F("connected") : F("disconnected"));
    Serial.print(F(" MQTT state="));
    Serial.println(mqttConnected ? F("connected") : F("disconnected"));
    if (ipAddress != nullptr && ipAddress[0] != '\0') {
        Serial.print(F("[ESP] IP address: "));
        Serial.println(ipAddress);
    }

    if (strcmp(message, "[SYSTEM] Device communication: READY") == 0)
        Serial.println(F("=============================================="));
}

void printFrameType(const char *line) {
    const char *key = strstr(line, "\"type\"");
    if (key != nullptr) {
        const char *colon = strchr(key, ':');
        if (colon != nullptr) {
            const char *value = colon + 1;
            while (*value == ' ' || *value == '\t') ++value;
            if (*value == '\"') {
                ++value;
                while (*value != '\0' && *value != '\"') Serial.write(*value++);
                return;
            }
        }
    }
    Serial.print(F("unknown"));
}

void reportUartFrameError(const char *line, const __FlashStringHelper *reason) {
    Serial.print(F("[UART] Rejected ESP frame type="));
    printFrameType(line);
    Serial.print(F(" reason="));
    Serial.println(reason);
}

void processUartLine(char *line)
{
    StaticJsonDocument<UART_PARSE_DOC_CAPACITY> document;

    const DeserializationError error = deserializeJson(document, line);

    if (error)
    {
        Serial.print(F("[UART] Rejected ESP frame type="));
        printFrameType(line);
        Serial.print(F(" reason="));
        Serial.println(error.c_str());
        return;
    }

    if (!document.is<JsonObject>())
    {
        reportUartFrameError(line, F("root is not a JSON object"));
        return;
    }

    const char *type = document[F("type")] | "";
    const char *deviceId = document[F("deviceId")] | "";

    const bool expectedDevice = EQUAL_FLASH(deviceId, SG_DEVICE_ID);

    const bool knownType =
        EQUAL_FLASH(type, "hello") ||
        EQUAL_FLASH(type, "diagnostic") ||
        EQUAL_FLASH(type, "configuration") ||
        EQUAL_FLASH(type, "command");

    if (!knownType || !expectedDevice)
    {
        reportUartFrameError(
            line,
            knownType ? F("device ID mismatch")
                      : F("unsupported message type"));
        return;
    }

    Serial.print(F("[UART] RX <- ESP type="));
    Serial.println(type);

    // Mark the ESP communication interface as detected.
    if (!flags.espDetected)
    {
        flags.espDetected = true;
        Serial.println(F("[ESP] ESP detected."));
    }

    // Handle ESP32 handshake.
    if (EQUAL_FLASH(type, "hello"))
    {
        Serial.println(F("[ESP] Valid HELLO received."));

        // Confirm that the Nano has received the ESP32 HELLO.
        sendHelloAck();

        // Send the most recent command result once.
        sendLatestCommandResult();

        return;
    }

    // Handle ESP32 diagnostic information.
    if (EQUAL_FLASH(type, "diagnostic"))
    {
        const char *message = document[F("message")] | "";

        const unsigned long espUptimeMs =
            document[F("uptimeMs")] | 0UL;

        const bool wifiConnected =
            document[F("wifiConnected")].as<bool>();

        const bool mqttConnected =
            document[F("mqttConnected")].as<bool>();

        const char *ipAddress =
            document[F("ipAddress")] | "";

        if (message[0] == '\0')
        {
            printEspDiagnostic(
                "diagnostic",
                espUptimeMs,
                wifiConnected,
                mqttConnected,
                ipAddress);
        }
        else
        {
            printEspDiagnostic(
                message,
                espUptimeMs,
                wifiConnected,
                mqttConnected,
                ipAddress);
        }

        return;
    }

    // Apply configuration received from the ESP32.
    if (EQUAL_FLASH(type, "configuration"))
    {
        Serial.println(F("[ESP] Configuration frame received."));
        applyConfiguration(document);
        return;
    }

    // Execute a command received from the ESP32.
    if (EQUAL_FLASH(type, "command"))
    {
        Serial.println(F("[ESP] Command frame received."));
        executeCommand(document);
        return;
    }
}

void readUart()
{
    static uint32_t totalRxBytes = 0;
    static uint32_t totalRxFrames = 0;
    static uint32_t lastReportAt = 0;

    const uint32_t now = millis();
    static bool rxPinInitialized = false;
    static uint8_t previousRxLevel = HIGH;
    static uint32_t rxTransitions = 0;

    const uint8_t currentRxLevel = digitalRead(PIN_ESP_UART_RX);

    if (!rxPinInitialized)
    {
        previousRxLevel = currentRxLevel;
        rxPinInitialized = true;
    }
    else if (currentRxLevel != previousRxLevel)
    {
        rxTransitions++;
        previousRxLevel = currentRxLevel;
    }

    if (flags.uartFrameStarted &&
        static_cast<uint32_t>(now - lastUartByteAt) >= UART_PARTIAL_FRAME_TIMEOUT_MS)
    {

        uartLine[uartLineLength] = '\0';
        reportUartFrameError(uartLine, F("partial frame timed out"));

        uartLineLength = 0;
        flags.uartOverflow = false;
        flags.uartFrameStarted = false;
    }

    while (espSerial.available() > 0)
    {
        const char value = static_cast<char>(espSerial.read());
        totalRxBytes++;

        if (value == '\r')
            continue;

        if (value == '\n')
        {
            if (flags.uartFrameStarted && !flags.uartOverflow && uartLineLength > 0)
            {
                uartLine[uartLineLength] = '\0';
                totalRxFrames++;

                Serial.print(F("[UART RX] Complete frame received: "));
                Serial.println(uartLine);

                processUartLine(uartLine);
            }
            else if (flags.uartFrameStarted && flags.uartOverflow)
            {
                uartLine[UART_MAX_LINE_BYTES] = '\0';
                reportUartFrameError(uartLine, F("frame exceeds 448-byte limit"));
            }

            uartLineLength = 0;
            flags.uartOverflow = false;
            flags.uartFrameStarted = false;
        }
        else if (!flags.uartFrameStarted)
        {
            if (value == '{')
            {
                flags.uartFrameStarted = true;
                uartLineLength = 0;
                flags.uartOverflow = false;
                uartLine[uartLineLength++] = value;
                lastUartByteAt = millis();
            }
        }
        else
        {
            lastUartByteAt = millis();

            if (!flags.uartOverflow)
            {
                if (uartLineLength >= UART_MAX_LINE_BYTES)
                {
                    flags.uartOverflow = true;
                }
                else
                {
                    uartLine[uartLineLength++] = value;
                }
            }
        }
    }

    if (static_cast<uint32_t>(now - lastReportAt) >= 5000UL)
    {
        lastReportAt = now;

        Serial.print(F("[UART RX DIAGNOSTIC] Total bytes="));
        Serial.print(totalRxBytes);
        Serial.print(F(" | Complete frames="));
        Serial.print(F(" | RX pin level="));
        Serial.print(digitalRead(PIN_ESP_UART_RX));
        Serial.print(F(" | RX transitions="));
        Serial.print(rxTransitions);
        rxTransitions = 0;
        Serial.println(totalRxFrames);
    }
}

bool voltageFactorsConfigured() {
    return ADC_REFERENCE_VOLTS >= 0.1f &&
        ADC_REFERENCE_VOLTS <= 5.5f && SOLAR_DIVIDER_RATIO > 1.0f &&
        BATTERY_DIVIDER_RATIO > 1.0f &&
        SOLAR_VOLTAGE_CALIBRATION_FACTOR > 0.0f && SOLAR_VOLTAGE_CALIBRATION_FACTOR <= 2.0f &&
        BATTERY_VOLTAGE_CALIBRATION_FACTOR > 0.0f && BATTERY_VOLTAGE_CALIBRATION_FACTOR <= 2.0f;
}

bool voltageCalibrationConfigured() {
    return VOLTAGE_SENSING_CALIBRATED && voltageFactorsConfigured();
}

float uncalibratedVoltageFromRaw(uint16_t raw, float dividerRatio) {
    return (static_cast<float>(raw) * ADC_REFERENCE_VOLTS / 1023.0f) * dividerRatio;
}

float voltageFromRaw(uint16_t raw, float dividerRatio, float calibrationFactor) {
    return uncalibratedVoltageFromRaw(raw, dividerRatio) * calibrationFactor;
}

bool chargerThresholdsConfigured() {
    return voltageCalibrationConfigured() &&
        BATTERY_CHARGE_STOP_VOLTS > BATTERY_CHARGE_RESUME_VOLTS &&
        BATTERY_CHARGE_RESUME_VOLTS > BATTERY_VOLTAGE_MIN_VALID_VOLTS &&
        BATTERY_VOLTAGE_MIN_VALID_VOLTS > 0.0f &&
        BATTERY_VOLTAGE_MAX_VALID_VOLTS > BATTERY_CHARGE_STOP_VOLTS &&
        SOLAR_CHARGE_MIN_VOLTS > 0.0f &&
        SOLAR_VOLTAGE_MAX_VALID_VOLTS > SOLAR_CHARGE_MIN_VOLTS;
}

void diagnoseChargerConfiguration() {
    Serial.println(F("=== CHARGER CONFIG CHECK ==="));

    Serial.print(F("Voltage factors: "));
    Serial.println(voltageFactorsConfigured() ? F("OK") : F("FAIL"));

    Serial.print(F("Voltage calibrated: "));
    Serial.println(voltageCalibrationConfigured() ? F("OK") : F("FAIL"));

    Serial.print(F("Stop > Resume: "));
    Serial.println(BATTERY_CHARGE_STOP_VOLTS > BATTERY_CHARGE_RESUME_VOLTS ? F("OK") : F("FAIL"));

    Serial.print(F("Resume > Minimum: "));
    Serial.println(BATTERY_CHARGE_RESUME_VOLTS > BATTERY_VOLTAGE_MIN_VALID_VOLTS ? F("OK") : F("FAIL"));

    Serial.print(F("Maximum battery > Stop: "));
    Serial.println(BATTERY_VOLTAGE_MAX_VALID_VOLTS > BATTERY_CHARGE_STOP_VOLTS ? F("OK") : F("FAIL"));

    Serial.print(F("Solar minimum > 0: "));
    Serial.println(SOLAR_CHARGE_MIN_VOLTS > 0.0f ? F("OK") : F("FAIL"));

    Serial.print(F("Solar maximum > Minimum: "));
    Serial.println(SOLAR_VOLTAGE_MAX_VALID_VOLTS > SOLAR_CHARGE_MIN_VOLTS ? F("OK") : F("FAIL"));

    Serial.print(F("Charger stage verified: "));
    Serial.println(CHARGER_STAGE_VERIFIED ? F("YES") : F("NO"));

    Serial.println(F("============================"));
}

bool chargerHardwareReady() {
    // A TIP41/IRF4905 switch is not a lithium CC/CV charger or current limiter.
    return CHARGER_STAGE_VERIFIED && chargerThresholdsConfigured();
}

const __FlashStringHelper *chargerStateName() {
    if (!chargerThresholdsConfigured()) return F("unavailable");
    return chargerState == CHARGER_ENABLED ? F("enabled") : F("disabled");
}

bool readVoltage(uint8_t pin, float dividerRatio, float calibrationFactor,
                 uint16_t &raw, float &uncalibratedVolts, float &voltage) {
    uint32_t rawTotal = 0;
    for (uint8_t sample = 0; sample < VOLTAGE_ADC_SAMPLES; ++sample)
        rawTotal += static_cast<uint16_t>(analogRead(pin));

    raw = static_cast<uint16_t>(rawTotal / VOLTAGE_ADC_SAMPLES);
    uncalibratedVolts = uncalibratedVoltageFromRaw(raw, dividerRatio);
    voltage = uncalibratedVolts * calibrationFactor;
    if (raw <= VOLTAGE_ADC_MIN_VALID_RAW || raw >= VOLTAGE_ADC_MAX_VALID_RAW) return false;
    return voltage > 0.0f;
}


void sampleChargerVoltages() {
    chargerReadings.solarMeasurementValid = false;
    chargerReadings.batteryMeasurementValid = false;
    chargerReadings.valid = false;
    solarVoltageAvailable = false;

    if (!voltageFactorsConfigured()) {
        return;
    }

    const bool solarRawValid = readVoltage(
        PIN_SOLAR_VOLTAGE_ADC,
        SOLAR_DIVIDER_RATIO,
        SOLAR_VOLTAGE_CALIBRATION_FACTOR,
        chargerReadings.solarRaw,
        chargerReadings.solarUncalibratedVolts,
        chargerReadings.solarVolts
    );

    const bool batteryRawValid = readVoltage(
        PIN_BATTERY_VOLTAGE_ADC,
        BATTERY_DIVIDER_RATIO,
        BATTERY_VOLTAGE_CALIBRATION_FACTOR,
        chargerReadings.batteryRaw,
        chargerReadings.batteryUncalibratedVolts,
        chargerReadings.batteryVolts
    );

    // Measurement validity: show readings even outside normal operating ranges.
    chargerReadings.solarMeasurementValid = solarRawValid;
    chargerReadings.batteryMeasurementValid = batteryRawValid;

    // Operating-range validity: used only for charger supervision.
    const bool batteryInRange =
        batteryRawValid &&
        chargerReadings.batteryVolts >= BATTERY_VOLTAGE_MIN_VALID_VOLTS &&
        chargerReadings.batteryVolts <= BATTERY_VOLTAGE_MAX_VALID_VOLTS;

    const bool solarInRange =
        solarRawValid &&
        chargerReadings.solarVolts <= SOLAR_VOLTAGE_MAX_VALID_VOLTS;

    // Preserve the charger safety interlock.
    chargerReadings.valid = batteryInRange && solarInRange;
    
    // Panel availability is independent of the battery's normal operating range.
    // A measurable panel voltage higher than battery voltage indicates available
    // voltage headroom; it does not, by itself, prove safe charging capability.
    solarVoltageAvailable =
        solarRawValid &&
        batteryRawValid &&
        chargerReadings.solarVolts > chargerReadings.batteryVolts;
}

LightingSnapshot readLightingSensors()
{
    LightingSnapshot snapshot = {};

    const uint32_t now = millis();

    // Read the LDR sensor.
    snapshot.ldrRaw = analogRead(PIN_LDR_ADC);

    // Initialize day/night state on the first reading.
    if (!flags.daylightInitialized)
    {
        flags.isNight = snapshot.ldrRaw < LDR_DAY_EXIT_RAW;
        flags.daylightInitialized = true;
    }
    else if (!flags.isNight &&
             snapshot.ldrRaw <= LDR_NIGHT_ENTER_RAW)
    {
        flags.isNight = true;
    }
    else if (flags.isNight &&
             snapshot.ldrRaw >= LDR_DAY_EXIT_RAW)
    {
        flags.isNight = false;
    }

    // Read the PIR sensor.
    snapshot.pirPinHigh = digitalRead(PIN_PIR) == HIGH;

    // Wait for the PIR sensor's startup stabilization period.
    snapshot.pirReady =
        static_cast<uint32_t>(now - pirStabilizationStartedAt) >= PIR_STARTUP_STABILIZATION_MS;

    // Record motion only after the PIR sensor is ready.
    if (snapshot.pirReady && snapshot.pirPinHigh)
    {
        lastMotionAt = now;
        flags.motionSeen = true;
    }

    // Maintain the configured motion hold period.
    const uint32_t holdDurationMs =
        static_cast<uint32_t>(config.motionHoldSeconds) * 1000UL;

    const uint32_t elapsedSinceMotion =
        static_cast<uint32_t>(now - lastMotionAt);

    snapshot.motionActive =
        snapshot.pirReady &&
        flags.motionSeen &&
        elapsedSinceMotion < holdDurationMs;

    if (!snapshot.motionActive)
    {
        flags.motionSeen = false;
        snapshot.motionHoldRemainingSeconds = 0;
    }
    else
    {
        const uint32_t remainingMs =
            holdDurationMs - elapsedSinceMotion;

        snapshot.motionHoldRemainingSeconds =
            static_cast<uint16_t>((remainingMs + 999UL) / 1000UL);
    }

    return snapshot;
}

LightingSnapshot updateLighting()
{
    // Read the LDR and PIR sensors and update their states.
    LightingSnapshot snapshot = readLightingSensors();

    // Automatic lighting is enabled only when the master is ON
    // AND the LDR has detected nighttime.
    uint8_t brightness = 0;

    if (masterLightEnabled && flags.isNight)
    {
        if (snapshot.motionActive)
        {
            brightness = config.motionBrightness;
        }
        else
        {
            brightness = config.standbyBrightness;
        }
    }

    // Apply brightness to the lamp.
    analogWrite(
        PIN_LED_MOSFET_GATE,
        static_cast<uint8_t>(
            (static_cast<uint16_t>(brightness) * 255U) / 100U));

    snapshot.brightness = brightness;

    return snapshot;
}

void setChargerState(ChargerState nextState, uint32_t now) {
    if (chargerState == nextState) return;

    chargerState = nextState;
    digitalWrite(PIN_BUCK_CHARGER_ENABLE, chargerState == CHARGER_ENABLED
        ? BUCK_CHARGER_ENABLE_ACTIVE_LEVEL
        : BUCK_CHARGER_ENABLE_INACTIVE_LEVEL);
    chargingLedOn = false;
    digitalWrite(PIN_CHARGING_LED, LOW);
    lastChargingLedToggleAt = now;
    Serial.println(chargerState == CHARGER_ENABLED
        ? F("Charger D9=ON.")
        : F("Charger D9=OFF."));
}

void updateCharging(uint32_t now) {
    if (static_cast<uint32_t>(now - lastChargerSampleAt) >= CHARGER_SAMPLE_INTERVAL_MS) {
        lastChargerSampleAt = now;
        sampleChargerVoltages();
    }

    ChargerState requestedState = CHARGER_DISABLED;
    if (chargerHardwareReady() && chargerReadings.valid && solarVoltageAvailable) {
        if (chargerReadings.batteryVolts >= BATTERY_CHARGE_STOP_VOLTS) {
            requestedState = CHARGER_DISABLED;
        } else if (chargerReadings.batteryVolts <= BATTERY_CHARGE_RESUME_VOLTS) {
            requestedState = CHARGER_ENABLED;
        } else {
            // Inside the hysteresis band, retain the actual output state. It
            // starts OFF and remains OFF after any voltage/solar fault.
            requestedState = CHARGER_ENABLED;
        }
    }
    // Print charger diagnostics once every 5 seconds instead of every loop.
    if (static_cast<uint32_t>(now - lastChargerDiagnosticAt) >=
        CHARGER_DIAGNOSTIC_INTERVAL_MS)
    {

        lastChargerDiagnosticAt = now;

        Serial.print(F("[CHARGER] Solar="));
        Serial.print(chargerReadings.solarVolts, 2);
        Serial.print(F("V Battery="));
        Serial.print(chargerReadings.batteryVolts, 2);
        Serial.print(F("V SolarAvailable="));
        Serial.print(solarVoltageAvailable ? F("YES") : F("NO"));
        Serial.print(F(" ReadingsValid="));
        Serial.print(chargerReadings.valid ? F("YES") : F("NO"));
        Serial.print(F(" HardwareReady="));
        Serial.print(chargerHardwareReady() ? F("YES") : F("NO"));
        Serial.print(F(" Requested="));
        Serial.println(requestedState == CHARGER_ENABLED ? F("ON") : F("OFF"));
    }

    setChargerState(requestedState, now);

    if (chargerState != CHARGER_ENABLED) {
        if (chargingLedOn) {
            chargingLedOn = false;
            digitalWrite(PIN_CHARGING_LED, LOW);
        }
        return;
    }

    if (static_cast<uint32_t>(now - lastChargingLedToggleAt) >= CHARGING_LED_BLINK_INTERVAL_MS) {
        lastChargingLedToggleAt = now;
        chargingLedOn = !chargingLedOn;
        digitalWrite(PIN_CHARGING_LED, chargingLedOn ? HIGH : LOW);
    }
}

bool sendTelemetry(uint32_t now, const LightingSnapshot &snapshot) {
    StaticJsonDocument<TELEMETRY_DOC_CAPACITY> document;
    document[F("type")] = F("telemetry");
    document[F("deviceId")] = F(SG_DEVICE_ID);
    document[F("ldrValue")] = snapshot.ldrRaw;
    document[F("isNight")] = (flags.isNight != 0);
    document[F("motionDetected")] = snapshot.motionActive;
    document[F("masterLightEnabled")] = masterLightEnabled;
    document[F("lightEnabled")] = snapshot.brightness > 0;
    document[F("brightness")] = snapshot.brightness;
    document[F("uptimeSeconds")] = static_cast<uint32_t>(now / 1000UL);
    document[F("batteryValid")] =
    chargerReadings.batteryMeasurementValid;

    document[F("solarValid")] =
        chargerReadings.solarMeasurementValid;

    // At least one voltage channel has a valid ADC measurement.
    document[F("voltageValid")] =
        chargerReadings.batteryMeasurementValid ||
        chargerReadings.solarMeasurementValid;

    document[F("solarAvailable")] = solarVoltageAvailable;

    if (chargerReadings.batteryMeasurementValid) {
        document[F("batteryVoltage")] = chargerReadings.batteryVolts;
    } else {
        document[F("batteryVoltage")] = nullptr;
    }

    if (chargerReadings.solarMeasurementValid) {
        document[F("solarVoltage")] = chargerReadings.solarVolts;
    } else {
        document[F("solarVoltage")] = nullptr;
    }
    document[F("motionRemaining")] = snapshot.motionHoldRemainingSeconds;
    document[F("chargerState")] = chargerStateName();
    document[F("chargerReady")] = chargerThresholdsConfigured();

    const bool frameWritten = sendDocument(document);
    Serial.print(F("LDR raw="));
    Serial.print(snapshot.ldrRaw);
    Serial.print(F(" PIR pin="));
    Serial.print(snapshot.pirPinHigh ? F("HIGH") : F("LOW"));
    Serial.print(F(" ready="));
    Serial.print(snapshot.pirReady ? F("yes") : F("no"));
    Serial.print(F(" motion="));
    Serial.print(snapshot.motionActive ? F("motion/hold") :
        (snapshot.pirReady ? F("clear") : F("stabilizing")));
    Serial.print(F(" PWM="));
    Serial.print(snapshot.brightness);
    Serial.print(F("% masterLightEnabled="));
    Serial.print(masterLightEnabled ? F("true") : F("false"));
    Serial.print(F(" | A1 ADC="));
    Serial.print(chargerReadings.solarRaw);
    Serial.print(F(" uncalibrated="));
    Serial.print(chargerReadings.solarUncalibratedVolts, 3);
    Serial.print(F("V factor="));
    Serial.print(SOLAR_VOLTAGE_CALIBRATION_FACTOR, 4);
    Serial.print(F(" final="));
    Serial.print(chargerReadings.solarVolts, 3);
    Serial.print(F("V valid="));
    Serial.print(chargerReadings.solarMeasurementValid ? F("yes") : F("no"));
    Serial.print(F(" | A2 ADC="));
    Serial.print(chargerReadings.batteryRaw);
    Serial.print(F(" uncalibrated="));
    Serial.print(chargerReadings.batteryUncalibratedVolts, 3);
    Serial.print(F("V factor="));
    Serial.print(BATTERY_VOLTAGE_CALIBRATION_FACTOR, 4);
    Serial.print(F(" final="));
    Serial.print(chargerReadings.batteryVolts, 3);
    Serial.print(F("V valid="));
    Serial.print(chargerReadings.batteryMeasurementValid ? F("yes") : F("no"));
    Serial.print(F(" telemetryVoltageValid="));
    Serial.print(chargerReadings.valid ? F("yes") : F("no"));
    Serial.print(F(" | charger="));
    Serial.print(chargerStateName());
    Serial.print(F(" ready="));
    Serial.print(chargerHardwareReady() ? F("yes") : F("no"));
    Serial.print(F(" D9="));
    Serial.print(chargerState == CHARGER_ENABLED ? F("ON") : F("OFF"));
    if (!CHARGER_STAGE_VERIFIED) Serial.print(F(" (hardware interlock: unverified charger stage)"));
    Serial.println();
    return frameWritten;
}

void scheduleStateSnapshot(uint32_t now) {
    stateSnapshotPending = true;
    stateSnapshotDueAt = now + UART_POST_ACK_SNAPSHOT_DELAY_MS;
}

bool uartReceiveIsQuietForTelemetry(uint32_t now) {
    return !flags.uartFrameStarted && espSerial.available() == 0 &&
        static_cast<uint32_t>(now - lastUartByteAt) >= UART_TX_AFTER_RX_QUIET_MS;
}

} // namespace

void setup() {
    // Drive the configured inactive level before enabling D9 as an output.
    digitalWrite(PIN_BUCK_CHARGER_ENABLE, BUCK_CHARGER_ENABLE_INACTIVE_LEVEL);
    pinMode(PIN_BUCK_CHARGER_ENABLE, OUTPUT);
    digitalWrite(PIN_CHARGING_LED, LOW);
    pinMode(PIN_CHARGING_LED, OUTPUT);
    pinMode(PIN_LED_MOSFET_GATE, OUTPUT);
    analogWrite(PIN_LED_MOSFET_GATE, 0);
    pinMode(PIN_PIR, INPUT);

    Serial.begin(115200); // USB diagnostics only; ESP UART uses SoftwareSerial pins.
    Serial.println(F("========== SMART SOLAR DIAGNOSTICS =========="));
    Serial.println(F("[NANO] Initializing lighting controller..."));
    espSerial.begin(ESP_UART_BAUD);
    Serial.println(F("[NANO] UART initialized."));
    loadConfig();
    masterLightEnabled = true;
    pirStabilizationStartedAt = millis();
    lastTelemetryAt = millis();
    diagnoseChargerConfiguration();
    Serial.print(F("[NANO] PIR startup stabilization: "));
    Serial.print(PIR_STARTUP_STABILIZATION_MS / 1000UL);
    Serial.println(F(" seconds; local lighting remains active."));
    Serial.println(F("[NANO] Lighting control: READY"));
    Serial.println(F("[NANO] PIR: STABILIZING before motion detection is enabled."));
    Serial.println(F("=============================================="));
}

void loop() {
    readUart();
    const uint32_t now = millis();
    const LightingSnapshot snapshot = updateLighting();
    updateCharging(now);
    if (stateSnapshotPending) {
        if (static_cast<int32_t>(now - stateSnapshotDueAt) >= 0 &&
            uartReceiveIsQuietForTelemetry(now) && sendTelemetry(now, snapshot)) {
            stateSnapshotPending = false;
            lastTelemetryAt = now;
        }
    } else if (static_cast<uint32_t>(now - lastTelemetryAt) >= TELEMETRY_INTERVAL_MS &&
               uartReceiveIsQuietForTelemetry(now)) {
        if (sendTelemetry(now, snapshot)) lastTelemetryAt = now;
    }
}

