#include <Arduino.h>
#include <ArduinoJson.h>
#include <WiFi.h>             //#include<ESP8266WiFi.h>
#include <WiFiClientSecure.h> //#include <SoftwareSerial.h>
#include "EMQXCertificate.h"

#include <MQTT.h>
#include <time.h>
#include <cmath>
#include <string.h>
#include "ESP8266LocalConfig.h"

// Network credentials and broker LAN address belong in the local-only header.
// 127.0.0.1 is the ESP itself, not the Windows PC running Mosquitto.
// #ifndef SOLARGUARD_MQTT_BROKER_IP
// #define SOLARGUARD_MQTT_BROKER_IP "192.168.234.239"
// #endif

static const char MQTT_HOST[] = "u0f186f6.ala.eu-central-1.emqxsl.com";
static const uint16_t MQTT_PORT = 8883; // 1883
static const char MQTT_USERNAME[] = "solarguard_device";

static const char DEVICE_ID[] = "device001";
static const char FIRMWARE_VERSION[] = "nano-lolin32-esp32-1.0"; //"nano-esp8266mod-1.0";
    static const uint16_t UART_MAX_LINE_BYTES = 448;
static const uint16_t MQTT_MAX_PAYLOAD_BYTES = 512;
static const uint8_t COMMAND_QUEUE_CAPACITY = 4;
static const uint8_t ACK_QUEUE_CAPACITY = 4;
static const uint32_t WIFI_RETRY_INTERVAL_MS = 20000;
static const uint32_t MQTT_RETRY_INTERVAL_MS = 5000;
static const uint32_t HEARTBEAT_INTERVAL_MS = 10000;
static const uint32_t UART_HEARTBEAT_INTERVAL_MS = 10000;
static const uint32_t TELEMETRY_DIAGNOSTIC_INTERVAL_MS = 30000;
static const uint32_t UART_RETRY_INTERVAL_MS = 1500;
static const uint8_t UART_MAX_ATTEMPTS = 3;
static const uint32_t UART_PARTIAL_FRAME_TIMEOUT_MS = 1000;
static const uint32_t UART_TX_WINDOW_MS = 250;
static const uint32_t UART_RECONCILE_IDLE_MS = 6500;
static const uint32_t UART_ERROR_DIAGNOSTIC_INTERVAL_MS = 5000;

// ESP32 network client
WiFiClientSecure network;

// ESP8266 alternative:
// WiFiClient network;

MQTTClient mqtt(768, 768);

// LOLIN32 Lite (ESP32) <-> Arduino Nano UART
static const uint8_t PIN_NANO_RX = 16; // ESP32 GPIO16: receives Nano TX
static const uint8_t PIN_NANO_TX = 17; // ESP32 GPIO17: transmits to Nano RX

HardwareSerial nanoSerial(2);

// ESP8266 alternative:
// static const uint8_t PIN_NANO_RX = 14;
// static const uint8_t PIN_NANO_TX = 12;
// SoftwareSerial nanoSerial(PIN_NANO_RX, PIN_NANO_TX);

char telemetryTopic[80];
char commandsTopic[80];
char configTopic[80];
char ackTopic[80];
char availabilityTopic[80];
char statusTopic[80];
char offlineWill[112];
char statusPayload[512];
char lastDisconnectReason[96] = "";

char uartLine[UART_MAX_LINE_BYTES + 1];
uint16_t uartLineLength = 0;
bool uartOverflow = false;
bool uartFrameStarted = false;
// Commands share a Nano telemetry transmit turn; the Nano ACK and delayed
// post-command snapshot complete before ESP writes another UART frame.
bool nanoUartTxPermit = false;
uint32_t nanoUartTxPermitAt = 0;
uint32_t lastNanoFrameAt = 0;
uint32_t mqttConnectedAt = 0;
char pendingNanoDiagnostic[160] = "";
bool pendingNanoDiagnosticActive = false;
uint32_t lastUartByteAt = 0;
uint32_t lastUartErrorDiagnosticAt = 0;

struct CommandItem
{
    bool used;
    char commandId[65];
    char command[24];
    bool hasValue;
    int value;
    time_t expiresAt;
    char rejectStatus[8];
    uint8_t rejectCode;
};

// These codes are part of the private Nano/ESP UART contract. Nano maps them
// to the established human-readable command acknowledgement message.
enum CommandRejectCode : uint8_t {
    REJECT_NONE = 0,
    REJECT_UNSUPPORTED_COMMAND = 1,
    REJECT_INVALID_EXPIRY = 2,
    REJECT_CLOCK_UNSYNCHRONIZED = 3,
    REJECT_EXPIRED_BEFORE_NANO = 4,
    REJECT_EXPIRY_OVER_LIMIT = 5,
    REJECT_EXPIRED_WAITING_FOR_NANO = 6
};

struct AckItem {
    bool used;
    char commandId[65];
    char payload[256];
    uint8_t attempts;
    uint32_t nextTryAt;
};

struct PendingCommand {
    bool active;
    CommandItem item;
    uint8_t attempts;
    uint32_t lastSentAt;
};

struct PendingConfig {
    bool active;
    char messageId[40];
    uint8_t standbyBrightness;
    uint8_t motionBrightness;
    uint16_t motionHoldDuration;
    uint32_t lastSentAt;
    uint8_t attempts;
};

CommandItem commandQueue[COMMAND_QUEUE_CAPACITY];
AckItem ackQueue[ACK_QUEUE_CAPACITY];
PendingCommand pendingCommand;
PendingConfig pendingConfig;

bool wifiBeginRequested = false;
bool wasWifiConnected = false;
bool wifiAddressStatusReported = false;
bool wifiAddressReported = false;
bool wasMqttConnected = false;
bool mqttReady = false;
bool ntpStarted = false;
bool nanoHelloAnswered = false;
bool telemetryPublishingReported = false;
bool systemReadyReported = false;
uint32_t wifiStartupAt = 0;
uint32_t lastWifiAttemptAt = 0;
uint32_t lastMqttAttemptAt = 0;
uint32_t lastHeartbeatAt = 0;
uint32_t lastUartHeartbeatAt = 0;
uint32_t lastTelemetryDiagnosticAt = 0;
uint32_t lastHelloAt = 0;
uint32_t wifiConnectionAttempts = 0;
uint32_t mqttConnectionAttempts = 0;
uint32_t telemetryForwardedCount = 0;

static bool validDeviceId(const char *value) {
    if (value == nullptr || strlen(value) == 0 || strlen(value) > 64) return false;
    for (const char *p = value; *p; ++p) {
        const char c = *p;
        if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
              (c >= '0' && c <= '9') || c == '_' || c == '-')) return false;
    }
    return true;
}

static bool validCommandId(const char *value) {
    return validDeviceId(value);
}

static bool isDigits(const char *value, size_t start, size_t count) {
    for (size_t i = start; i < start + count; ++i)
        if (value[i] < '0' || value[i] > '9') return false;
    return true;
}

static bool leapYear(int year) {
    return (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;
}

static int daysInMonth(int year, int month) {
    static const uint8_t lengths[] = {31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31};
    if (month < 1 || month > 12) return 0;
    if (month == 2 && leapYear(year)) return 29;
    return lengths[month - 1];
}

static int64_t daysFromCivil(int year, unsigned month, unsigned day) {
    year -= month <= 2;
    const int era = (year >= 0 ? year : year - 399) / 400;
    const unsigned yearOfEra = static_cast<unsigned>(year - era * 400);
    const unsigned adjustedMonth = month > 2 ? month - 3 : month + 9;
    const unsigned dayOfYear = (153 * adjustedMonth + 2) / 5 + day - 1;
    const unsigned dayOfEra = yearOfEra * 365 + yearOfEra / 4 - yearOfEra / 100 + dayOfYear;
    return static_cast<int64_t>(era) * 146097 + static_cast<int64_t>(dayOfEra) - 719468;
}

static bool parseUtcTimestamp(const char *value, time_t &result) {
    if (value == nullptr) return false;
    const size_t length = strlen(value);
    if (length < 20 || value[4] != '-' || value[7] != '-' || value[10] != 'T' ||
        value[13] != ':' || value[16] != ':' || value[length - 1] != 'Z' ||
        !isDigits(value, 0, 4) || !isDigits(value, 5, 2) || !isDigits(value, 8, 2) ||
        !isDigits(value, 11, 2) || !isDigits(value, 14, 2) || !isDigits(value, 17, 2)) return false;
    if (length > 20) {
        if (value[19] != '.') return false;
        for (size_t i = 20; i < length - 1; ++i)
            if (value[i] < '0' || value[i] > '9') return false;
    }

    const int year = atoi(value);
    const int month = atoi(value + 5);
    const int day = atoi(value + 8);
    const int hour = atoi(value + 11);
    const int minute = atoi(value + 14);
    const int second = atoi(value + 17);
    if (year < 2020 || month < 1 || month > 12 || day < 1 || day > daysInMonth(year, month) ||
        hour > 23 || minute > 59 || second > 59) return false;

    const int64_t epoch = daysFromCivil(year, static_cast<unsigned>(month), static_cast<unsigned>(day)) * 86400LL +
        hour * 3600LL + minute * 60LL + second;
    result = static_cast<time_t>(epoch);
    return true;
}

static bool utcClockReady() {
    return time(nullptr) >= 1700000000;
}

static bool commandIsKnown(const char *command, bool hasValue, int value) {
    (void)value;
    // Relay obsolete MANUAL commands so the Nano can reject them with the
    // original command ID and the normal persisted acknowledgement path.
    if (strcmp(command, "SET_MODE_MANUAL") == 0) return !hasValue;
    if (strcmp(command, "LIGHT_ON") == 0 || strcmp(command, "LIGHT_OFF") == 0) return !hasValue;
    return false;
}

static bool serializeJsonBounded(JsonDocument &document, char *output, size_t capacity) {
    if (document.overflowed() || capacity < 2) return false;
    const size_t expectedLength = measureJson(document);
    if (expectedLength == 0 || expectedLength >= capacity) return false;
    return serializeJson(document, output, capacity) == expectedLength;
}

static void sendNanoDiagnostic(const char *message) {
    if (message == nullptr || message[0] == '\0') return;
    strncpy(pendingNanoDiagnostic, message, sizeof(pendingNanoDiagnostic) - 1);
    pendingNanoDiagnostic[sizeof(pendingNanoDiagnostic) - 1] = '\0';
    pendingNanoDiagnosticActive = true;
}

static void reportSystemReadyIfConnected() {
    if (!systemReadyReported && mqttReady && nanoHelloAnswered && telemetryPublishingReported) {
        systemReadyReported = true;
        sendNanoDiagnostic("[SYSTEM] Device communication: READY");
    }
}

static void serialDiagnostic(const char *message) {
    Serial.println(message);
}

static void commandDiagnostic(const char *stage, const char *commandId, const char *detail = nullptr) {
    char message[160];
    const char *direction = "ESP internal";
    const char *messageType = "command";
    if (strstr(stage, "received from MQTT") != nullptr || strstr(stage, "queued for Nano") != nullptr) direction = "MQTT->ESP";
    else if (strstr(stage, "UART frame written") != nullptr) direction = "ESP->Nano";
    else if (strstr(stage, "Nano result received") != nullptr) { direction = "Nano->ESP"; messageType = "commandResult"; }
    else if (strstr(stage, "MQTT acknowledgement") != nullptr) { direction = "ESP->MQTT"; messageType = "ack"; }
    if (detail != nullptr && detail[0] != '\0')
        snprintf(message, sizeof(message), "[COMMAND] id=%s type=%s direction=%s detail=%s stage=%s", commandId, messageType, direction, detail, stage);
    else
        snprintf(message, sizeof(message), "[COMMAND] id=%s type=%s direction=%s stage=%s", commandId, messageType, direction, stage);
    serialDiagnostic(message);
}

static void reportNanoFrameError(const char *line, const char *reason) {
    const uint32_t now = millis();
    if (lastUartErrorDiagnosticAt != 0 &&
        static_cast<uint32_t>(now - lastUartErrorDiagnosticAt) < UART_ERROR_DIAGNOSTIC_INTERVAL_MS) return;
    lastUartErrorDiagnosticAt = now;
    char message[112];
    const char *typeValue = strstr(line, "\"type\"");
    if (typeValue != nullptr) {
        typeValue = strchr(typeValue, ':');
        if (typeValue != nullptr) {
            ++typeValue;
            while (*typeValue == ' ' || *typeValue == '\t') ++typeValue;
            if (*typeValue == '"') {
                ++typeValue;
                const char *end = strchr(typeValue, '"');
                const size_t typeLength = end == nullptr ? 0 : static_cast<size_t>(end - typeValue);
                if (typeLength > 0 && typeLength < 24) {
                    snprintf(message, sizeof(message), "[UART] Rejected Nano frame type=%.*s reason=%s",
                             static_cast<int>(typeLength), typeValue, reason);
                    serialDiagnostic(message);
                    return;
                }
            }
        }
    }
    snprintf(message, sizeof(message), "[UART] Rejected Nano frame type=unknown reason=%s", reason);
    serialDiagnostic(message);
}

static bool enqueueCommand(const CommandItem &item) {
    for (uint8_t i = 0; i < COMMAND_QUEUE_CAPACITY; ++i) {
        if (!commandQueue[i].used) {
            commandQueue[i] = item;
            commandQueue[i].used = true;
            return true;
        }
    }
    return false;
}

static bool enqueueAck(const char *payload, const char *commandId) {
    for (uint8_t i = 0; i < ACK_QUEUE_CAPACITY; ++i) {
        if (!ackQueue[i].used) {
            ackQueue[i].used = true;
            strncpy(ackQueue[i].commandId, commandId, sizeof(ackQueue[i].commandId) - 1);
            ackQueue[i].commandId[sizeof(ackQueue[i].commandId) - 1] = '\0';
            strncpy(ackQueue[i].payload, payload, sizeof(ackQueue[i].payload) - 1);
            ackQueue[i].payload[sizeof(ackQueue[i].payload) - 1] = '\0';
            ackQueue[i].attempts = 0;
            ackQueue[i].nextTryAt = millis();
            return true;
        }
    }
    return false;
}

static bool publishAckPayload(const char *payload, const char *commandId) {
    const bool published = mqtt.connected() && mqtt.publish(ackTopic, payload, false, 1);
    commandDiagnostic(published ? "MQTT acknowledgement published QoS 1" : "MQTT acknowledgement publish failed", commandId);
    return published;
}

static void queueCommandFromMqtt(const uint8_t *payload, unsigned int length) {
    if (length == 0 || length > MQTT_MAX_PAYLOAD_BYTES) return;
    char json[MQTT_MAX_PAYLOAD_BYTES + 1];
    memcpy(json, payload, length);
    json[length] = '\0';

    StaticJsonDocument<512> document;
    if (deserializeJson(document, json) || !document.is<JsonObject>()) {
        serialDiagnostic("[COMMAND] MQTT payload rejected: invalid JSON object.");
        return;
    }
    const char *deviceId = document["deviceId"] | "";
    const char *commandId = document["commandId"] | "";
    const char *command = document["command"] | "";
    if (!validCommandId(commandId)) {
        serialDiagnostic("[COMMAND] MQTT payload rejected: invalid command ID.");
        return;
    }
    if (strcmp(deviceId, DEVICE_ID) != 0) {
        commandDiagnostic("rejected wrong device ID", commandId, command);
        return;
    }

    const bool hasValue = !document["value"].isNull();
    const int value = hasValue ? (document["value"] | -1) : 0;
    time_t expiresAt;
    const bool expiryValid = parseUtcTimestamp(document["expiresAtUtc"] | "", expiresAt);

    CommandItem item;
    memset(&item, 0, sizeof(item));
    item.used = true;
    strncpy(item.commandId, commandId, sizeof(item.commandId) - 1);
    strncpy(item.command, command, sizeof(item.command) - 1);
    item.hasValue = hasValue;
    item.value = value;
    item.expiresAt = expiryValid ? expiresAt : 0;

    // The ESP performs the trusted UTC preflight, but sends the rejection to
    // the Nano. Only a Nano commandResult becomes an MQTT acknowledgement.
    if (!commandIsKnown(command, hasValue, value)) {
        strcpy(item.rejectStatus, "Failed");
        item.rejectCode = REJECT_UNSUPPORTED_COMMAND;
    } else if (!expiryValid) {
        strcpy(item.rejectStatus, "Failed");
        item.rejectCode = REJECT_INVALID_EXPIRY;
    } else if (!utcClockReady()) {
        strcpy(item.rejectStatus, "Failed");
        item.rejectCode = REJECT_CLOCK_UNSYNCHRONIZED;
    } else {
        const time_t now = time(nullptr);
        if (expiresAt <= now) {
            strcpy(item.rejectStatus, "Expired");
            item.rejectCode = REJECT_EXPIRED_BEFORE_NANO;
        } else if (expiresAt - now > 300) {
            strcpy(item.rejectStatus, "Failed");
            item.rejectCode = REJECT_EXPIRY_OVER_LIMIT;
        }
    }

    if (!enqueueCommand(item)) {
        commandDiagnostic("MQTT command queue full; no UART frame sent", commandId, command);
    } else {
        commandDiagnostic(item.rejectStatus[0] == '\0' ? "received from MQTT and queued" : "queued for Nano with preflight rejection", commandId, command);
    }
}

static uint32_t makeMessageId(const char *value, char *output, size_t capacity) {
    uint32_t hash = 2166136261UL;
    while (*value) {
        hash ^= static_cast<uint8_t>(*value++);
        hash *= 16777619UL;
    }
    snprintf(output, capacity, "cfg-%08lx", static_cast<unsigned long>(hash));
    return hash;
}

static void receiveConfiguration(const uint8_t *payload, unsigned int length) {
    if (length == 0 || length > MQTT_MAX_PAYLOAD_BYTES) return;
    char json[MQTT_MAX_PAYLOAD_BYTES + 1];
    memcpy(json, payload, length);
    json[length] = '\0';
    StaticJsonDocument<512> document;
    if (deserializeJson(document, json) || !document.is<JsonObject>()) return;

    const char *deviceId = document["deviceId"] | "";
    const int standby = document["standbyBrightness"] | -1;
    const int motion = document["motionBrightness"] | -1;
    const int hold = document["motionHoldDuration"] | -1;
    if (strcmp(deviceId, DEVICE_ID) != 0 || standby < 0 || standby > 100 ||
        motion < 0 || motion > 100 || hold < 1 || hold > 3600) {
        sendNanoDiagnostic("Rejected invalid retained configuration.");
        return;
    }

    const char *updatedAt = document["updatedAtUtc"] | "retained-config";
    makeMessageId(updatedAt, pendingConfig.messageId, sizeof(pendingConfig.messageId));
    pendingConfig.standbyBrightness = static_cast<uint8_t>(standby);
    pendingConfig.motionBrightness = static_cast<uint8_t>(motion);
    pendingConfig.motionHoldDuration = static_cast<uint16_t>(hold);
    pendingConfig.active = true;
    pendingConfig.attempts = 0;
    pendingConfig.lastSentAt = 0;
    sendNanoDiagnostic("Retained configuration received; forwarding to Nano.");
}

static void mqttMessageAdvanced(MQTTClient *client, char topic[], char payload[], int length) {
    (void)client;
    if (length <= 0 || length > MQTT_MAX_PAYLOAD_BYTES) return;
    if (strcmp(topic, commandsTopic) == 0)
        queueCommandFromMqtt(reinterpret_cast<const uint8_t *>(payload), static_cast<unsigned int>(length));
    else if (strcmp(topic, configTopic) == 0)
        receiveConfiguration(reinterpret_cast<const uint8_t *>(payload), static_cast<unsigned int>(length));
}


static bool publishTelemetry(JsonDocument &document) {
    const JsonVariantConst battery = document["batteryVoltage"];
    const JsonVariantConst solar = document["solarVoltage"];
    const JsonObjectConst fields = document.as<JsonObjectConst>();
    if (!document["voltageValid"].is<bool>() ||
        !document["batteryValid"].is<bool>() || !document["solarValid"].is<bool>() ||
        !document["solarAvailable"].is<bool>() ||
        !document["masterLightEnabled"].is<bool>() || !document["lightEnabled"].is<bool>() ||
        !fields.containsKey("batteryVoltage") || !fields.containsKey("solarVoltage")) {
        reportNanoFrameError("\"type\":\"telemetry\"", "missing or invalid required voltage fields");
        return false;
    }
    const bool reportedVoltageValid = document["voltageValid"].as<bool>();
    const bool batteryVoltageValid = document["batteryValid"].as<bool>();
    const bool solarVoltageValid = document["solarValid"].as<bool>();
    const bool solarAvailable = document["solarAvailable"].as<bool>();
    const bool masterLightEnabled = document["masterLightEnabled"].as<bool>();
    // Nano's UART contract marks voltageValid when either ADC channel is valid.
    // The ASP.NET MQTT contract defines it as both channels being valid, so
    // validate the Nano flag as OR here and derive the outbound flag as AND.
    const bool anyVoltageValid = batteryVoltageValid || solarVoltageValid;
    const bool voltageValid = batteryVoltageValid && solarVoltageValid;
    if (reportedVoltageValid != anyVoltageValid || batteryVoltageValid != !battery.isNull() ||
        solarVoltageValid != !solar.isNull() || (solarAvailable && !solarVoltageValid)) {
        reportNanoFrameError("\"type\":\"telemetry\"", "voltage validity flags do not match values");
        return false;
    }

    const double batteryVoltage = batteryVoltageValid ? battery.as<double>() : 0.0;
    const double solarVoltage = solarVoltageValid ? solar.as<double>() : 0.0;
    const int ldrValue = document["ldrValue"] | -1;
    const int brightness = document["brightness"] | -1;
    const long uptime = document["uptimeSeconds"] | -1L;

    Serial.println(F("========== NANO TELEMETRY DEBUG =========="));

    Serial.printf("ldrValue: %d\n", ldrValue);
    Serial.printf("brightness: %d\n", brightness);
    Serial.printf("uptimeSeconds: %ld\n", uptime);
    Serial.printf("masterLightEnabled: %d\n", masterLightEnabled);

    Serial.printf("isNight is bool: %d\n",
                document["isNight"].is<bool>());

    Serial.printf("motionDetected is bool: %d\n",
                document["motionDetected"].is<bool>());

    Serial.printf("lightEnabled is bool: %d\n",
                document["lightEnabled"].is<bool>());

    Serial.printf("voltageValid: %d\n", reportedVoltageValid);
    Serial.printf("batteryVoltageValid: %d\n", batteryVoltageValid);
    Serial.printf("solarVoltageValid: %d\n", solarVoltageValid);

    Serial.println(F("=========================================="));

    if ((batteryVoltageValid && (!std::isfinite(batteryVoltage) || batteryVoltage < 0 || batteryVoltage > 60)) ||
        (solarVoltageValid && (!std::isfinite(solarVoltage) || solarVoltage < 0 || solarVoltage > 100)) ||
        ldrValue < 0 || ldrValue > 1023 || brightness < 0 || brightness > 100 || uptime < 0 ||
        !document["isNight"].is<bool>() || !document["motionDetected"].is<bool>() ||
        !document["lightEnabled"].is<bool>()) {
        reportNanoFrameError("\"type\":\"telemetry\"", "telemetry fields failed range or type validation");
        return false;
    }
    StaticJsonDocument<512> telemetry;
    telemetry["deviceId"] = DEVICE_ID;
    telemetry["voltageValid"] = voltageValid;
    telemetry["batteryVoltageValid"] = batteryVoltageValid;
    telemetry["solarVoltageValid"] = solarVoltageValid;
    telemetry["solarAvailable"] = solarAvailable;
    if (batteryVoltageValid) {
        telemetry["batteryVoltage"] = batteryVoltage;
    } else {
        telemetry["batteryVoltage"] = nullptr;
    }
    if (solarVoltageValid) {
        telemetry["solarVoltage"] = solarVoltage;
    } else {
        telemetry["solarVoltage"] = nullptr;
    }
    telemetry["ldrValue"] = ldrValue;
    telemetry["isNight"] = document["isNight"].as<bool>();
    telemetry["motionDetected"] = document["motionDetected"].as<bool>();
    telemetry["masterLightEnabled"] = masterLightEnabled;
    telemetry["lightEnabled"] = document["lightEnabled"].as<bool>();
    telemetry["brightness"] = brightness;
    telemetry["uptimeSeconds"] = uptime;
    if (!document["motionRemaining"].is<int>() ||
        !document["chargerState"].is<const char *>() || !document["chargerReady"].is<bool>()) {
        reportNanoFrameError("\"type\":\"telemetry\"", "missing or invalid required controller fields");
        return false;
    }
    const int motionRemaining = document["motionRemaining"].as<int>();
    if (motionRemaining < -1 || motionRemaining > 3600) {
        reportNanoFrameError("\"type\":\"telemetry\"", "motionRemaining is outside 0..3600");
        return false;
    }
    if (motionRemaining >= 0) telemetry["motionHoldRemainingSeconds"] = motionRemaining;
    telemetry["source"] = "physical";
    const char *chargerState = document["chargerState"].as<const char *>();
    if (strcmp(chargerState, "enabled") != 0 && strcmp(chargerState, "disabled") != 0 &&
        strcmp(chargerState, "unavailable") != 0) {
        reportNanoFrameError("\"type\":\"telemetry\"", "unsupported chargerState");
        return false;
    }
    telemetry["chargerState"] = chargerState;
    telemetry["chargerReady"] = document["chargerReady"].as<bool>();
    telemetry["chargingFeedbackAvailable"] = document["chargingFeedbackAvailable"] | false;
    char output[512];
    if (!serializeJsonBounded(telemetry, output, sizeof(output))) {
        sendNanoDiagnostic("Telemetry JSON exceeded its document or buffer capacity.");
        return false;
    }
    if (!mqtt.connected()) return true;

    if (!mqtt.publish(telemetryTopic, output, false, 1)) {
        telemetryPublishingReported = false;
        systemReadyReported = false;
        sendNanoDiagnostic("QoS 1 telemetry publish failed; the next telemetry interval will retry.");
        return true;
    }

    ++telemetryForwardedCount;
    const uint32_t telemetryNow = millis();
    if (telemetryForwardedCount == 1 ||
        static_cast<uint32_t>(telemetryNow - lastTelemetryDiagnosticAt) >= TELEMETRY_DIAGNOSTIC_INTERVAL_MS) {
        char publishMessage[160];
        snprintf(publishMessage, sizeof(publishMessage),
                 "MQTT telemetry published: device=%s topic=%s bytes=%u QoS=1 retain=false",
                 DEVICE_ID, telemetryTopic, static_cast<unsigned int>(strlen(output)));
        sendNanoDiagnostic(publishMessage);
        lastTelemetryDiagnosticAt = telemetryNow;
    }

    if (!telemetryPublishingReported) {
        telemetryPublishingReported = true;
        sendNanoDiagnostic("[MQTT] Telemetry publishing: ACTIVE");
        reportSystemReadyIfConnected();
    }
    return true;
}

static void queueNanoCommandResult(JsonDocument &document) {
    const char *deviceId = document["deviceId"] | "";
    const char *commandId = document["commandId"] | "";
    const char *status = document["status"] | "";
    const char *message = document["message"] | "Nano confirmed command execution.";
    if (strcmp(deviceId, DEVICE_ID) != 0 || !validCommandId(commandId) ||
        (strcmp(status, "Succeeded") != 0 && strcmp(status, "Failed") != 0 && strcmp(status, "Expired") != 0)) return;

    commandDiagnostic("Nano result received over UART", commandId, status);

    StaticJsonDocument<384> acknowledgement;
    acknowledgement["deviceId"] = DEVICE_ID;
    acknowledgement["commandId"] = commandId;
    acknowledgement["status"] = status;
    acknowledgement["message"] = message;
    acknowledgement["source"] = "physical";
    char output[256];
    if (!serializeJsonBounded(acknowledgement, output, sizeof(output))) {
        commandDiagnostic("Nano result could not be serialized for MQTT acknowledgement", commandId, status);
        return;
    }

    if (!publishAckPayload(output, commandId) && !enqueueAck(output, commandId))
        commandDiagnostic("MQTT acknowledgement queue full", commandId, status);

    if (pendingCommand.active && strcmp(pendingCommand.item.commandId, commandId) == 0)
        pendingCommand.active = false;
}

static void processNanoLine(char *line)
{
    StaticJsonDocument<512> document;

    const DeserializationError error = deserializeJson(document, line);

    if (error)
    {
        reportNanoFrameError(line, error.c_str());
        return;
    }

    if (!document.is<JsonObject>())
    {
        reportNanoFrameError(line, "root is not a JSON object");
        return;
    }

    const char *type = document["type"] | "";
    const char *deviceId = document["deviceId"] | "";

    Serial.printf("[UART] RX <- Nano type=%s bytes=%u\n",
                  type,
                  static_cast<unsigned int>(strlen(line)));

    // Explicit Nano-to-ESP32 handshake response.
    if (strcmp(type, "hello_ack") == 0)
    {
        if (strcmp(deviceId, DEVICE_ID) == 0)
        {
            nanoHelloAnswered = true;

            Serial.println(
                F("[UART] Nano handshake established (HELLO_ACK)."));

            reportSystemReadyIfConnected();
        }
        else
        {
            reportNanoFrameError(line, "HELLO_ACK device ID mismatch");
        }

        return;
    }

    // Nano telemetry.
    if (strcmp(type, "telemetry") == 0)
    {
        if (strcmp(deviceId, DEVICE_ID) != 0)
        {
            reportNanoFrameError(line, "telemetry device ID mismatch");
            return;
        }

        const uint32_t now = millis();

        // Every complete telemetry frame opens one bounded ESP32
        // transmission opportunity, independently of MQTT publishing.
        nanoUartTxPermit = true;
        nanoUartTxPermitAt = now;

        if (!nanoHelloAnswered)
        {
            nanoHelloAnswered = true;

            Serial.println(
                F("[UART] Nano telemetry confirmed; device state reconciled."));
        }

        publishTelemetry(document);
        reportSystemReadyIfConnected();
        return;
    }

    // Command execution results.
    if (strcmp(type, "commandResult") == 0 ||
        strcmp(type, "lastCommandResult") == 0)
    {

        if (strcmp(deviceId, DEVICE_ID) != 0)
        {
            reportNanoFrameError(line, "command result device ID mismatch");
            return;
        }

        if (document["commandId"].is<const char *>())
        {
            queueNanoCommandResult(document);
        }

        return;
    }

    // Configuration acknowledgement.
    if (strcmp(type, "configResult") == 0)
    {
        if (strcmp(deviceId, DEVICE_ID) != 0)
        {
            reportNanoFrameError(line, "configuration result device ID mismatch");
            return;
        }

        const char *messageId = document["messageId"] | "";
        const char *status = document["status"] | "";

        if (pendingConfig.active &&
            strcmp(messageId, pendingConfig.messageId) == 0)
        {

            if (strcmp(status, "Succeeded") == 0)
            {
                pendingConfig.active = false;
                sendNanoDiagnostic("Nano applied retained configuration.");
            }
            else if (strcmp(status, "Failed") == 0)
            {
                pendingConfig.active = false;
                sendNanoDiagnostic("Nano rejected retained configuration.");
            }
        }

        return;
    }

    // Nano diagnostic messages.
    if (strcmp(type, "diagnostic") == 0)
    {
        if (strcmp(deviceId, DEVICE_ID) != 0)
        {
            reportNanoFrameError(line, "diagnostic device ID mismatch");
            return;
        }

        const char *message = document["message"] | "ESP diagnostic.";
        sendNanoDiagnostic(message);
        return;
    }

    reportNanoFrameError(
        line,
        type[0] == '\0' ? "missing message type" : "unsupported message type");
}

static void readNanoUart() {
    // Handle incomplete UART frames.
    if (uartFrameStarted &&
        static_cast<uint32_t>(millis() - lastUartByteAt) >= UART_PARTIAL_FRAME_TIMEOUT_MS) {

        uartLine[uartLineLength] = '\0';
        reportNanoFrameError(uartLine, "partial frame timed out");

        uartLineLength = 0;
        uartOverflow = false;
        uartFrameStarted = false;
    }

    // Read incoming Nano UART data.
    while (nanoSerial.available() > 0) {
        const char value = static_cast<char>(nanoSerial.read());

        if (value == '\r') continue;

        if (value == '\n') {
            if (uartFrameStarted && !uartOverflow && uartLineLength > 0) {
                uartLine[uartLineLength] = '\0';

                // Display the actual complete Nano JSON frame.
                Serial.println();
                Serial.println(F("========== RAW NANO UART FRAME =========="));
                Serial.println(uartLine);
                Serial.println(F("=========================================="));

                // Continue with existing JSON processing.
                processNanoLine(uartLine);
                lastNanoFrameAt = millis();

            } else if (uartFrameStarted && uartOverflow) {
                uartLine[UART_MAX_LINE_BYTES] = '\0';
                reportNanoFrameError(uartLine, "frame exceeds 448-byte limit");
            }

            uartLineLength = 0;
            uartOverflow = false;
            uartFrameStarted = false;

        } else if (!uartFrameStarted) {
            // Start only at a JSON object boundary.
            if (value == '{') {
                nanoUartTxPermit = false;
                uartFrameStarted = true;
                uartLineLength = 0;
                uartOverflow = false;
                uartLine[uartLineLength++] = value;
                lastUartByteAt = millis();
            }

        } else {
            lastUartByteAt = millis();

            if (!uartOverflow) {
                if (uartLineLength >= UART_MAX_LINE_BYTES) {
                    uartOverflow = true;
                } else {
                    uartLine[uartLineLength++] = value;
                }
            }
        }
    }
}

static bool uartTransmitWindowOpen()
{
    if (uartFrameStarted || nanoSerial.available() > 0)
    {
        return false;
    }

    // Permission remains valid until the Nano begins another UART frame.
    return nanoUartTxPermit;
}

static bool writeNanoFrame(const char *payload, const char *messageType, const char *messageId = nullptr) {
    if (!uartTransmitWindowOpen() || payload == nullptr || messageType == nullptr) return false;
    const size_t length = strlen(payload);
    if (length == 0 || length > UART_MAX_LINE_BYTES) {
        Serial.printf("[UART] TX -> Nano type=%s id=%s result=rejected reason=frame length %u outside limit\n",
                      messageType, messageId == nullptr ? "-" : messageId,
                      static_cast<unsigned int>(length));
        return false;
    }

    // Consume the turn before writing, including partial-write failure, so a
    // retry cannot collide with a Nano response or a still-active Nano frame.
    nanoUartTxPermit = false;
    const size_t written = nanoSerial.write(reinterpret_cast<const uint8_t *>(payload), length);
    const size_t newlineWritten = nanoSerial.write('\n');
    if (written != length || newlineWritten != 1) {
        Serial.printf("[UART] TX -> Nano type=%s id=%s result=failed reason=short write (%u/%u)\n",
                      messageType, messageId == nullptr ? "-" : messageId,
                      static_cast<unsigned int>(written), static_cast<unsigned int>(length));
        return false;
    }
    Serial.printf("[UART] TX -> Nano type=%s id=%s bytes=%u result=complete\n",
                  messageType, messageId == nullptr ? "-" : messageId,
                  static_cast<unsigned int>(length));
    return true;
}

static bool sendPendingNanoDiagnostic() {
    if (!pendingNanoDiagnosticActive || !uartTransmitWindowOpen()) return false;
    StaticJsonDocument<384> document;
    document["type"] = "diagnostic";
    document["deviceId"] = DEVICE_ID;
    document["message"] = pendingNanoDiagnostic;
    document["uptimeMs"] = millis();
    document["wifiConnected"] = WiFi.status() == WL_CONNECTED;
    document["mqttConnected"] = mqtt.connected();
    if (WiFi.status() == WL_CONNECTED) {
        const IPAddress address = WiFi.localIP();
        if (!(address[0] == 0 && address[1] == 0 && address[2] == 0 && address[3] == 0)) {
            char ipAddress[16];
            snprintf(ipAddress, sizeof(ipAddress), "%u.%u.%u.%u",
                     static_cast<unsigned int>(address[0]), static_cast<unsigned int>(address[1]),
                     static_cast<unsigned int>(address[2]), static_cast<unsigned int>(address[3]));
            document["ipAddress"] = ipAddress;
        }
    }
    char payload[UART_MAX_LINE_BYTES + 1];
    if (!serializeJsonBounded(document, payload, sizeof(payload))) {
        pendingNanoDiagnosticActive = false;
        serialDiagnostic("[UART] ESP->Nano diagnostic rejected: serialization exceeded the frame limit.");
        return false;
    }
    if (!writeNanoFrame(payload, "diagnostic")) return false;
    pendingNanoDiagnosticActive = false;
    return true;
}

static bool sendHello() {
    StaticJsonDocument<128> document;
    document["type"] = "hello";
    document["deviceId"] = DEVICE_ID;
    char payload[128];
    if (!serializeJsonBounded(document, payload, sizeof(payload))) return false;
    return writeNanoFrame(payload, "hello");
}

static void sendConfigurationFrame() {
    if (!pendingConfig.active) return;
    StaticJsonDocument<384> document;
    document["type"] = "configuration";
    document["deviceId"] = DEVICE_ID;
    document["messageId"] = pendingConfig.messageId;
    document["standbyBrightness"] = pendingConfig.standbyBrightness;
    document["motionBrightness"] = pendingConfig.motionBrightness;
    document["motionHoldDuration"] = pendingConfig.motionHoldDuration;
    char payload[UART_MAX_LINE_BYTES + 1];
    if (serializeJsonBounded(document, payload, sizeof(payload))) {
        if (writeNanoFrame(payload, "configuration", pendingConfig.messageId)) {
            pendingConfig.lastSentAt = millis();
            if (pendingConfig.attempts < 255) ++pendingConfig.attempts;
        }
    } else {
        sendNanoDiagnostic("Configuration UART frame exceeded its document or buffer capacity.");
    }
}

static void servicePendingConfiguration(uint32_t now)
{
    if (pendingCommand.active)
    {
        return;
    }

    if (!mqttReady || !nanoHelloAnswered || !pendingConfig.active)
    {
        return;
    }

    // Wait for the retry interval after a previous transmission.
    if (pendingConfig.lastSentAt != 0 &&
        static_cast<uint32_t>(now - pendingConfig.lastSentAt) < UART_RETRY_INTERVAL_MS)
    {
        return;
    }

    // Stop retrying after the configured maximum number of attempts.
    if (pendingConfig.attempts >= UART_MAX_ATTEMPTS)
    {
        pendingConfig.active = false;

        sendNanoDiagnostic(
            "Configuration acknowledgement timeout after three attempts. "
            "The retained configuration was not confirmed by the Nano.");

        Serial.println(
            F("[CONFIG] Retry limit reached; configuration forwarding stopped."));

        return;
    }

    // Only transmit when the Nano has provided a UART transmission opportunity.
    if (!uartTransmitWindowOpen())
    {
        return;
    }

    sendConfigurationFrame();
}

static uint32_t remainingMilliseconds(time_t expiry) {
    const time_t now = time(nullptr);
    if (expiry <= now + 1) return 0;
    // Subtract a full second to account for time()'s one-second resolution.
    return static_cast<uint32_t>((expiry - now - 1) * 1000L);
}

static void sendActiveCommand() {
    if (!pendingCommand.active) return;
    uint32_t remaining = remainingMilliseconds(pendingCommand.item.expiresAt);
    if (pendingCommand.item.rejectCode != REJECT_NONE) remaining = 0;
    else if (remaining == 0) {
        strcpy(pendingCommand.item.rejectStatus, "Expired");
        pendingCommand.item.rejectCode = REJECT_EXPIRED_WAITING_FOR_NANO;
    }

    StaticJsonDocument<512> document;
    document["type"] = "command";
    document["deviceId"] = DEVICE_ID;
    document["commandId"] = pendingCommand.item.commandId;
    document["command"] = pendingCommand.item.command;
    if (pendingCommand.item.hasValue) document["value"] = pendingCommand.item.value;
    else document["value"] = nullptr;
    document["remainingMs"] = remaining;
    if (pendingCommand.item.rejectStatus[0] != '\0') {
        document["rejectStatus"] = pendingCommand.item.rejectStatus;
        document["rejectCode"] = pendingCommand.item.rejectCode;
    }
    char payload[UART_MAX_LINE_BYTES + 1];
    if (serializeJsonBounded(document, payload, sizeof(payload))) {
        if (writeNanoFrame(payload, "command", pendingCommand.item.commandId)) {
            pendingCommand.lastSentAt = millis();
            if (pendingCommand.attempts < 255) ++pendingCommand.attempts;
            char stage[40];
            snprintf(stage, sizeof(stage), "UART frame written attempt %u/%u", pendingCommand.attempts, UART_MAX_ATTEMPTS);
            commandDiagnostic(stage, pendingCommand.item.commandId, pendingCommand.item.command);
        }
    } else {
        sendNanoDiagnostic("Command UART frame exceeded its document or buffer capacity.");
    }
}

static void serviceCommandQueue(uint32_t now)
{
    static uint32_t lastQueueDiagnostic = 0;

    if (static_cast<uint32_t>(now - lastQueueDiagnostic) >= 3000)
    {
        lastQueueDiagnostic = now;

        uint8_t queued = 0;

        for (uint8_t i = 0; i < COMMAND_QUEUE_CAPACITY; i++)
        {
            if (commandQueue[i].used)
            {
                queued++;
            }
        }

        Serial.printf(
            "[QUEUE DEBUG] queued=%u/%u pendingCommand=%s pendingConfig=%s hello=%s mqtt=%s txPermit=%s uartAvailable=%d\n",
            queued,
            COMMAND_QUEUE_CAPACITY,
            pendingCommand.active ? "YES" : "NO",
            pendingConfig.active ? "YES" : "NO",
            nanoHelloAnswered ? "YES" : "NO",
            mqttReady ? "YES" : "NO",
            nanoUartTxPermit ? "YES" : "NO",
            nanoSerial.available());
    }

    // Configuration must not permanently block lighting commands.
    if (!mqttReady || !nanoHelloAnswered || !uartTransmitWindowOpen())
    {
        return;
    }

    if (!pendingCommand.active)
    {
        for (uint8_t i = 0; i < COMMAND_QUEUE_CAPACITY; i++)
        {
            if (commandQueue[i].used)
            {
                pendingCommand.active = true;
                pendingCommand.item = commandQueue[i];

                commandQueue[i].used = false;

                pendingCommand.attempts = 0;
                pendingCommand.lastSentAt = 0;

                break;
            }
        }

        if (pendingCommand.active)
        {
            sendActiveCommand();
        }

        return;
    }

    if (static_cast<uint32_t>(now - pendingCommand.lastSentAt) <
        UART_RETRY_INTERVAL_MS)
    {
        return;
    }

    if (pendingCommand.attempts < UART_MAX_ATTEMPTS)
    {
        // Retain the original command ID so the Nano can deduplicate retries.
        sendActiveCommand();
    }
    else
    {
        commandDiagnostic(
            "Nano result timeout after retries; no MQTT success acknowledgement",
            pendingCommand.item.commandId,
            pendingCommand.item.command);

        pendingCommand.active = false;
    }
}

static bool hasQueuedCommand() {
    if (pendingCommand.active) return true;
    for (uint8_t i = 0; i < COMMAND_QUEUE_CAPACITY; ++i)
        if (commandQueue[i].used) return true;
    return false;
}

static void servicePendingNanoDiagnostic() {
    if (pendingNanoDiagnosticActive && !pendingConfig.active && !hasQueuedCommand())
        sendPendingNanoDiagnostic();
}

static void serviceHello(uint32_t now)
{
    if (!mqttReady || nanoHelloAnswered)
    {
        return;
    }

    // Retry HELLO every 3 seconds until the Nano acknowledges it.
    if (static_cast<uint32_t>(now - lastHelloAt) < 3000)
    {
        return;
    }

    // A HELLO transmission gets its own bounded transmit opportunity.
    // It does not wait for a telemetry frame or configuration response.
    if (!nanoUartTxPermit &&
        !uartFrameStarted &&
        nanoSerial.available() == 0)
    {

        nanoUartTxPermit = true;
        nanoUartTxPermitAt = now;
    }

    if (uartTransmitWindowOpen() && sendHello())
    {
        lastHelloAt = millis();

        Serial.println(
            F("[UART] HELLO sent; waiting for Nano HELLO_ACK."));
    }
}

static void serviceAckQueue(uint32_t now) {
    if (!mqttReady) return;
    for (uint8_t i = 0; i < ACK_QUEUE_CAPACITY; ++i) {
        AckItem &item = ackQueue[i];
        if (!item.used || static_cast<int32_t>(now - item.nextTryAt) < 0) continue;
        if (publishAckPayload(item.payload, item.commandId)) {
            item.used = false;
        } else {
            ++item.attempts;
            item.nextTryAt = now + 2000;
            if (item.attempts >= 10) {
                item.used = false;
                sendNanoDiagnostic("Dropping MQTT ack after repeated broker publish failures; Nano can replay its latest result on hello.");
            }
        }
    }
}

static void setLastDisconnectReason(const char *reason) {
    if (reason == nullptr) return;
    strncpy(lastDisconnectReason, reason, sizeof(lastDisconnectReason) - 1);
    lastDisconnectReason[sizeof(lastDisconnectReason) - 1] = '\0';
}

static bool buildOnlineStatusPayload() {
    const IPAddress address = WiFi.localIP();
    if (address[0] == 0 && address[1] == 0 && address[2] == 0 && address[3] == 0) return false;
    char ipAddress[16];
    snprintf(ipAddress, sizeof(ipAddress), "%u.%u.%u.%u",
             static_cast<unsigned int>(address[0]), static_cast<unsigned int>(address[1]),
             static_cast<unsigned int>(address[2]), static_cast<unsigned int>(address[3]));

    StaticJsonDocument<512> status;
    status["deviceId"] = DEVICE_ID;
    status["status"] = "online";
    status["source"] = "physical";
    status["firmwareVersion"] = FIRMWARE_VERSION;
    status["ipAddress"] = ipAddress;
    status["wifiRssiDbm"] = WiFi.RSSI();
    status["wifiConnected"] = WiFi.status() == WL_CONNECTED;
    status["mqttConnected"] = mqtt.connected();
    status["uptimeSeconds"] = millis() / 1000UL;
    status["wifiConnectionAttempts"] = wifiConnectionAttempts;
    status["mqttConnectionAttempts"] = mqttConnectionAttempts;
    if (lastDisconnectReason[0] != '\0') status["lastDisconnectReason"] = lastDisconnectReason;
    if (status.overflowed() || measureJson(status) >= sizeof(statusPayload)) return false;
    return serializeJson(status, statusPayload, sizeof(statusPayload)) == measureJson(status);
}

static bool publishOnlineState(bool heartbeat) {
    if (!mqtt.connected() || !buildOnlineStatusPayload()) return false;
    // Retained startup snapshots help late subscribers learn the last reported
    // state. Only non-retained availability packets count as live heartbeats.
    const bool retained = !heartbeat;
    if (!mqtt.publish(availabilityTopic, statusPayload, retained, 1)) return false;
    if (!heartbeat && !mqtt.publish(statusTopic, statusPayload, true, 1)) return false;

    // Both publishes use the MQTT 2.5.3 MQTTClient QoS/retain overload. Its
    // return value reflects the completed publish operation, including QoS 1.
    lastHeartbeatAt = millis();
    if (heartbeat)
        serialDiagnostic("[MQTT] Live availability heartbeat published (non-retained QoS 1).");
    else
        serialDiagnostic("[MQTT] Initial availability and status snapshots published (retained QoS 1).");
    return true;
}

static void reportWifiDetails() {
    char message[96];
    const String ssid = WiFi.SSID();
    snprintf(message, sizeof(message), "[ESP] Connected SSID: %s", ssid.c_str());
    serialDiagnostic(message);

    const IPAddress address = WiFi.localIP();
    snprintf(message, sizeof(message), "[ESP] IP address: %u.%u.%u.%u",
             static_cast<unsigned int>(address[0]), static_cast<unsigned int>(address[1]),
             static_cast<unsigned int>(address[2]), static_cast<unsigned int>(address[3]));
    serialDiagnostic(message);

    const IPAddress gateway = WiFi.gatewayIP();
    snprintf(message, sizeof(message), "[ESP] Gateway: %u.%u.%u.%u",
             static_cast<unsigned int>(gateway[0]), static_cast<unsigned int>(gateway[1]),
             static_cast<unsigned int>(gateway[2]), static_cast<unsigned int>(gateway[3]));
    serialDiagnostic(message);
    snprintf(message, sizeof(message), "[ESP] Wi-Fi RSSI: %d dBm", WiFi.RSSI());
    serialDiagnostic(message);
}

static void serviceWifi(uint32_t now) {
    const bool connected = WiFi.status() == WL_CONNECTED;
    if (connected) {
        if (!wasWifiConnected) {
            wasWifiConnected = true;
            wifiAddressStatusReported = false;
            wifiAddressReported = false;
            serialDiagnostic("[ESP] Wi-Fi connected.");
            reportWifiDetails();
        }

        const IPAddress address = WiFi.localIP();
        if (!wifiAddressReported) {
            if (address[0] == 0 && address[1] == 0 && address[2] == 0 && address[3] == 0) {
                if (!wifiAddressStatusReported) {
                    serialDiagnostic("[ESP] Wi-Fi connected, waiting for DHCP IPv4 address.");
                    wifiAddressStatusReported = true;
                }
            } else {
                reportWifiDetails();
                wifiAddressReported = true;
            }
        }
        if (!ntpStarted) {
            configTime(0, 0, "pool.ntp.org", "time.nist.gov");
            ntpStarted = true;
        }
        return;
    }

    if (!wifiBeginRequested) {
        if (static_cast<uint32_t>(now - wifiStartupAt) < 500) return;
        serialDiagnostic("[ESP] Initializing Wi-Fi...");
        ++wifiConnectionAttempts;
        char attemptMessage[72];
        snprintf(attemptMessage, sizeof(attemptMessage), "[ESP] Wi-Fi connecting; attempt #%lu started.", static_cast<unsigned long>(wifiConnectionAttempts));
        serialDiagnostic(attemptMessage);
        WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
        wifiBeginRequested = true;
        lastWifiAttemptAt = now;
        return;
    }

    if (wasWifiConnected) {
        setLastDisconnectReason(wasMqttConnected ? "Wi-Fi disconnected while MQTT was connected; exact cause unavailable." : "Wi-Fi disconnected; exact cause unavailable.");
        wasWifiConnected = false;
        wifiAddressStatusReported = false;
        wifiAddressReported = false;
        wasMqttConnected = false;
        mqttReady = false;
        serialDiagnostic("Wi-Fi disconnected; retrying in five seconds.");
    }
    if (static_cast<uint32_t>(now - lastWifiAttemptAt) >= WIFI_RETRY_INTERVAL_MS) {
        char message[72];
        snprintf(message, sizeof(message), "Wi-Fi attempt timed out; status code=%d", static_cast<int>(WiFi.status()));
        serialDiagnostic(message);
        ++wifiConnectionAttempts;
        snprintf(message, sizeof(message), "Retrying Wi-Fi #%lu; status code=%d",
                 static_cast<unsigned long>(wifiConnectionAttempts), static_cast<int>(WiFi.status()));
        serialDiagnostic(message);
        WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
        wifiBeginRequested = true;
        lastWifiAttemptAt = now;
    }
}

static void connectMqttIfDue(uint32_t now) {
    if (WiFi.status() != WL_CONNECTED || mqtt.connected() ||
        static_cast<uint32_t>(now - lastMqttAttemptAt) < MQTT_RETRY_INTERVAL_MS) return;
    lastMqttAttemptAt = now;

    ++mqttConnectionAttempts;
    serialDiagnostic("[MQTT] Connecting to broker...");
    char attemptMessage[80];
    snprintf(attemptMessage, sizeof(attemptMessage), "[MQTT] Broker connection attempt #%lu",
             static_cast<unsigned long>(mqttConnectionAttempts));
    serialDiagnostic(attemptMessage);
    if (!mqtt.connect(DEVICE_ID, MQTT_USERNAME, MQTT_PASSWORD)) {
        char reason[96];
        snprintf(reason, sizeof(reason), "MQTT connect failed; library error=%d broker return=%d.",
                 static_cast<int>(mqtt.lastError()), static_cast<int>(mqtt.returnCode()));
        setLastDisconnectReason(reason);
        mqttReady = false;
        telemetryPublishingReported = false;
        systemReadyReported = false;
        char failure[128];
        snprintf(failure, sizeof(failure), "[MQTT] Broker connection FAILED; error=%d return=%d; retry in five seconds.",
                 static_cast<int>(mqtt.lastError()), static_cast<int>(mqtt.returnCode()));
        serialDiagnostic(failure);
        return;
    }
    lastDisconnectReason[0] = '\0';
    serialDiagnostic("[MQTT] Broker connection: SUCCESS");

    const bool commandSubscribed = mqtt.subscribe(commandsTopic, 1);
    const bool configSubscribed = mqtt.subscribe(configTopic, 1);
    if (!commandSubscribed || !configSubscribed) {
        if (!commandSubscribed)
            serialDiagnostic("[MQTT] QoS 1 commands subscription failed; reconnecting.");
        if (!configSubscribed)
            serialDiagnostic("[MQTT] QoS 1 configuration subscription failed; reconnecting.");
        mqttReady = false;
        telemetryPublishingReported = false;
        systemReadyReported = false;
        serialDiagnostic("[MQTT] Subscriptions: FAILED; reconnecting.");
        mqtt.disconnect();
        return;
    }
    char subscriptionMessage[112];
    snprintf(subscriptionMessage, sizeof(subscriptionMessage), "[MQTT] Subscribed %s QoS 1 (SUBACK).", commandsTopic);
    serialDiagnostic(subscriptionMessage);
    snprintf(subscriptionMessage, sizeof(subscriptionMessage), "[MQTT] Subscribed %s QoS 1 (SUBACK).", configTopic);
    serialDiagnostic(subscriptionMessage);

    // Report online only after both subscriptions have been acknowledged.
    if (!publishOnlineState(false)) {
        mqttReady = false;
        telemetryPublishingReported = false;
        systemReadyReported = false;
        serialDiagnostic("[MQTT] Online status publish failed; reconnecting.");
        mqtt.disconnect();
        return;
    }
    mqttReady = true;
    wasMqttConnected = true;
    nanoHelloAnswered = false;
    mqttConnectedAt = millis();
    telemetryPublishingReported = false;
    systemReadyReported = false;
    lastHelloAt = 0;
}

static void serviceUartHeartbeat(uint32_t now) {
    if (static_cast<uint32_t>(now - lastUartHeartbeatAt) < UART_HEARTBEAT_INTERVAL_MS) return;
    lastUartHeartbeatAt = now;
    const bool wifiConnected = WiFi.status() == WL_CONNECTED;
    const bool mqttConnected = mqtt.connected();
    char message[96];
    snprintf(message, sizeof(message), "[ESP] Heartbeat: firmware running; Wi-Fi %s; MQTT %s.",
             wifiConnected ? "connected" : "disconnected",
             mqttConnected ? "connected" : "disconnected");
    serialDiagnostic(message);
}


static void scanWifiNetworks() {
    Serial.println();
    Serial.println("========== WIFI SCAN ==========");

    WiFi.mode(WIFI_STA);
    WiFi.disconnect();
    delay(500);

    int count = WiFi.scanNetworks();

    Serial.printf("Networks found: %d\n", count);

    for (int i = 0; i < count; i++) {
        Serial.printf(
            "%d. SSID: %s | RSSI: %d dBm | Channel: %d | Security: %d\n",
            i + 1,
            WiFi.SSID(i).c_str(),
            WiFi.RSSI(i),
            WiFi.channel(i),
            WiFi.encryptionType(i)
        );
    }

    Serial.println("========== SCAN COMPLETE ==========");
    WiFi.scanDelete();
}


void setup() {
    snprintf(telemetryTopic, sizeof(telemetryTopic), "smartsolar/%s/telemetry", DEVICE_ID);
    snprintf(commandsTopic, sizeof(commandsTopic), "smartsolar/%s/commands", DEVICE_ID);
    snprintf(configTopic, sizeof(configTopic), "smartsolar/%s/config", DEVICE_ID);
    snprintf(ackTopic, sizeof(ackTopic), "smartsolar/%s/ack", DEVICE_ID);
    snprintf(availabilityTopic, sizeof(availabilityTopic), "smartsolar/%s/availability", DEVICE_ID);
    snprintf(statusTopic, sizeof(statusTopic), "smartsolar/%s/status", DEVICE_ID);
    snprintf(offlineWill, sizeof(offlineWill), "{\"deviceId\":\"%s\",\"status\":\"offline\",\"source\":\"physical\"}", DEVICE_ID);

    Serial.begin(115200);
    nanoSerial.begin(9600, SERIAL_8N1, PIN_NANO_RX, PIN_NANO_TX); // nanoSerial.begin(9600); // Shared Nano UART; view framed ESP diagnostics on Nano USB at 115200 baud.
    lastNanoFrameAt = millis();
    //serialDiagnostic("[ESP] Boot complete; initializing ESP8266MOD network and MQTT client.");
    //serialDiagnostic("[ESP] UART diagnostics use JSON lines at 9600 baud; passwords are never transmitted.");
    serialDiagnostic("[ESP] Boot complete; initializing LOLIN32 Lite ESP32 network and MQTT client.");
    serialDiagnostic("[ESP] UART diagnostics use JSON lines at 9600 baud; passwords are never transmitted.");
    WiFi.mode(WIFI_STA);
    scanWifiNetworks();
    WiFi.setAutoReconnect(true);
    network.setTimeout(1000);
    network.setCACert(EMQX_CA_CERT);
    mqtt.begin(MQTT_HOST, MQTT_PORT, network);
    mqtt.setOptions(20, true, 1000);
    mqtt.setWill(availabilityTopic, offlineWill, true, 1);
    mqtt.onMessageAdvanced(mqttMessageAdvanced);
    wifiStartupAt = millis();
    serialDiagnostic("[ESP] Wi-Fi station mode initialized.");
    serialDiagnostic("[MQTT] Client configured; broker connection will be retried asynchronously.");
}

void loop()
{
    const uint32_t now = millis();

    readNanoUart();

    serviceWifi(now);
    serviceUartHeartbeat(now);

    if (WiFi.status() == WL_CONNECTED)
    {
        if (!mqtt.connected())
        {
            connectMqttIfDue(now);
        }
        else
        {
            mqtt.loop();

            const uint32_t heartbeatNow = millis();

            if (mqttReady &&
                mqtt.connected() &&
                static_cast<uint32_t>(heartbeatNow - lastHeartbeatAt) >= HEARTBEAT_INTERVAL_MS)
            {
                if (!publishOnlineState(true))
                {
                    setLastDisconnectReason(
                        "MQTT heartbeat publish failed; reconnecting.");

                    mqttReady = false;
                    telemetryPublishingReported = false;
                    systemReadyReported = false;

                    serialDiagnostic(
                        "[MQTT] Heartbeat publish failed; reconnecting.");

                    if (mqtt.connected())
                    {
                        mqtt.disconnect();
                    }
                }
            }
        }
    }
    else if (mqtt.connected())
    {
        mqtt.disconnect();
    }

    if (wasMqttConnected && !mqtt.connected())
    {
        if (lastDisconnectReason[0] == '\0')
        {
            setLastDisconnectReason(
                "MQTT connection lost; exact broker or transport cause unavailable.");
        }

        wasMqttConnected = false;
        mqttReady = false;
        telemetryPublishingReported = false;
        systemReadyReported = false;

        serialDiagnostic(
            "[MQTT] Broker disconnected; reconnecting.");
    }

    // Establish communication with the Nano.
    serviceHello(millis());

    // Process lighting commands first.
    serviceCommandQueue(millis());

    // Forward configuration only when no command is awaiting acknowledgement.
    servicePendingConfiguration(millis());

    // Forward pending diagnostics when the UART is available.
    servicePendingNanoDiagnostic();

    // Retry MQTT acknowledgements.
    serviceAckQueue(millis());

    yield();
}
