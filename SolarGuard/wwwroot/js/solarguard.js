(() => {
    const state = {
        deviceId: localStorage.getItem('sg-device') || '',
        devices: [],
        latest: null,
        connectionCheck: null,
        systemStatus: null,
        hub: null,
        charts: {},
        monitoringEnabled: true,
        hubStarting: false,
        hubHasConnected: false,
        hubStatus: 'Connecting',
        refreshTimer: null,
        hubRetryTimer: null,
        lightCommandSyncTimer: null,
        signalRStartAttempts: 0,
        lastSignalRStartErrorLogAt: 0,
        pendingLightCommand: null,
        activeLightSyncing: false,
        acknowledgedLightState: null,
        lightCommandFeedback: null,
        lightCommandFeedbackKind: null,
        lastSignalRTelemetryLogAt: 0,
        eventPage: 1,
        eventPageSize: 10,
        eventTotal: 0,
        telemetryPage: 1,
        telemetryPageSize: 10,
        telemetryTotal: 0,
        telemetryHistoryLoading: false
    };

    const $ = id => document.getElementById(id);
    const page = document.body.dataset.page || '';
    const escapeHtml = value => String(value ?? '').replace(/[&<>"']/g, c => ({
        '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;'
    }[c]));
    const localTime = value => value ? new Date(value).toLocaleString() : 'No reading';

    async function api(path, options = {}) {
        const headers = new Headers(options.headers || {});

        if (!headers.has('Content-Type'))
            headers.set('Content-Type', 'application/json');

        const method = String(options.method || 'GET').toUpperCase();

        if (!['GET', 'HEAD', 'OPTIONS'].includes(method)) {
            const token = document.querySelector('meta[name="request-verification-token"]')?.content;
            if (token) headers.set('X-CSRF-TOKEN', token);
        }

        const response = await fetch(path, {
            ...options,
            method,
            headers,
            credentials: 'same-origin'
        });

        const raw = await response.text();
        let data = null;

        try {
            data = raw ? JSON.parse(raw) : null;
        } catch {
            data = raw;
        }

        if (!response.ok) {
            const error = new Error(
                data?.error || data?.title || `Request failed (${response.status})`
            );
            error.status = response.status;
            error.data = data;
            throw error;
        }

        return data;
    }

    function showMessage(message, kind = 'info') {
        const el = $('app-message');
        if (!el) return;

        el.className = `app-message app-message-${kind}`;
        el.textContent = message;
        el.hidden = false;

        window.clearTimeout(showMessage.timer);
        showMessage.timer = window.setTimeout(() => {
            el.hidden = true;
        }, 7000);
    }

    function currentDevice() {
        return state.devices.find(x => x.deviceIdentifier === state.deviceId);
    }

    function setDeviceLabels(device) {
        if (!device) return;

        const labels = {
            'setting-name': device.name,
            'setting-id': device.deviceIdentifier,
            'setting-location': device.location
        };

        for (const [id, value] of Object.entries(labels)) {
            const field = $(id);
            if (field && value !== undefined && value !== null)
                field.value = value;
        }
    }

    function renderDevicePresence(check) {
        const online = check?.deviceAvailable === true;
        const known = check != null;
        const label = !known ? 'Device Unknown' : online ? 'Device Online' : 'Device Offline';
        const el = $('device-presence-status');

        if (el) {
            el.textContent = label;
            el.setAttribute('aria-label', `Physical device status: ${label}`);
            el.classList.toggle('is-online', online);
            el.classList.toggle('is-offline', known && !online);
            el.classList.toggle('is-unknown', !known);
        }
    }

    async function loadDevices() {
        state.devices = await api('/api/devices');
        const picker = $('device-picker');

        if (!state.devices.length) {
            state.deviceId = '';
            localStorage.removeItem('sg-device');

            if (picker) {
                picker.innerHTML = '<option value="">ESP not detected by SolarGuard</option>';
                picker.disabled = true;
            }

            state.latest = null;
            state.connectionCheck = null;
            state.pendingLightCommand = null;

            setNoTelemetryState();
            setNoDeviceEventState();
            setEmptyCharts('Waiting for real device telemetry.');
            return false;
        }

        if (!state.devices.some(x => x.deviceIdentifier === state.deviceId))
            state.deviceId = state.devices[0].deviceIdentifier;

        localStorage.setItem('sg-device', state.deviceId);

        if (picker) {
            picker.innerHTML = state.devices.map(d =>
                `<option value="${escapeHtml(d.deviceIdentifier)}">${escapeHtml(d.name)} - ${escapeHtml(d.deviceIdentifier)}</option>`
            ).join('');

            picker.value = state.deviceId;
            picker.disabled = false;
        }

        return true;
    }

    function voltageText(value, valid) {
        return value === null || value === undefined || !valid || !Number.isFinite(Number(value))
            ? 'No reading'
            : `${Number(value).toFixed(2)} V`;
    }

    function telemetryIsFresh(latest) {
        const latestAt = Date.parse(latest?.recordedAt || '');
        const check = state.connectionCheck;

        if (check?.deviceIdentifier === state.deviceId &&
            typeof check.telemetryFresh === 'boolean')
            return check.telemetryFresh;

        const timeoutMs = Number(check?.heartbeatTimeoutSeconds || 30) * 1000;
        const ageMs = Date.now() - latestAt;

        return Number.isFinite(latestAt) && ageMs >= -30000 && ageMs <= timeoutMs;
    }

    function solarAvailabilityText(latest) {
        return latest?.solarAvailable === true ? 'Available' : 'Unavailable';
    }

    function refreshSolarStatusDisplay() {
        const latest = state.latest;
        if (!latest) return;

        const hasSolar = latest.solarVoltageValid === true &&
            latest.solarVoltage != null &&
            Number.isFinite(Number(latest.solarVoltage));

        const availability = solarAvailabilityText(latest);

        for (const id of ['solar-card-status', 'solar-availability']) {
            if ($(id)) $(id).textContent = availability;
        }

        const rows = $('sensor-details');

        if (rows) {
            for (const row of rows.children) {
                const label = row.querySelector('.state-label')?.textContent;
                const value = row.querySelector('.state-value');
                if (!value) continue;

                if (label === 'Solar voltage sensor')
                    value.textContent = hasSolar ? 'Valid' : 'Invalid / no reading';
                else if (label === 'Solar availability')
                    value.textContent = availability;
                else if (label === 'Telemetry freshness')
                    value.textContent = telemetryIsFresh(latest) ? 'Fresh' : 'Stale';
            }
        }
    }

    function setRows(target, rows) {
        const el = $(target);
        if (!el) return;

        el.innerHTML = rows.map(([label, value]) =>
            `<div><span class="state-label">${escapeHtml(label)}</span><span class="state-value">${escapeHtml(value)}</span></div>`
        ).join('');
    }

    function setNoTelemetryState() {
        const values = {
            'battery-voltage': 'No reading',
            'solar-voltage': 'No reading',
            'brightness': 'No reading',
            'uptime': 'No reading',
            'master-light-state': 'No reading',
            'day-state': 'No reading',
            'motion-state': 'No reading',
            'ldr-value': 'No reading',
            'charger-card-state': 'Unknown',
            'solar-availability': 'Unknown',
            'pir-card-state': 'No reading',
            'ldr-card-state': 'No reading',
            'ldr-card-value': 'No reading',
            'master-light-status': 'Device state has not been confirmed.',
            'master-light-toggle-label': 'Waiting for device telemetry',
            'charger-state': 'Unknown',
            'charger-ready': 'Unknown',
            'charging-feedback': 'Unavailable (no feedback sensor)',
            'motion-hold-remaining': 'No reading',
            'battery-soc': 'Unavailable',
            'battery-soc-status': 'Estimate unavailable',
            'solar-card-status': 'No reading',
            'light-state': 'Waiting for real device telemetry'
        };

        for (const [id, value] of Object.entries(values)) {
            if ($(id)) $(id).textContent = value;
        }

        for (const id of ['battery-unit', 'battery-soc-unit', 'solar-unit', 'brightness-unit']) {
            if ($(id)) $(id).hidden = true;
        }

        for (const id of [
            'battery-updated', 'solar-updated', 'lighting-updated',
            'uptime-updated', 'charger-updated', 'solar-availability-updated',
            'motion-updated', 'ldr-updated'
        ]) {
            if ($(id)) $(id).textContent = 'No reading';
        }

        if ($('telemetry-waiting')) $('telemetry-waiting').hidden = false;

        renderDevicePresence(state.connectionCheck);

        setRows('sensor-details', [
            ['Battery voltage', 'No reading'],
            ['Solar panel voltage', 'No reading'],
            ['Battery voltage sensor', 'No reading'],
            ['Solar voltage sensor', 'No reading'],
            ['Solar availability', 'Unknown'],
            ['LDR reading', 'No reading'],
            ['Ambient state', 'No reading'],
            ['PIR motion', 'No reading'],
            ['Motion hold remaining', 'No reading'],
            ['Master light control', 'No reading'],
            ['Lamp output', 'No reading'],
            ['Brightness', 'No reading'],
            ['Charger state', 'Unknown'],
            ['Charger readiness', 'Unknown'],
            ['Actual charge feedback', 'Unavailable (no feedback sensor)'],
            ['Uptime', 'No reading'],
            ['Last successful telemetry', 'No reading']
        ]);

        updateMasterLightToggle();
    }

    function setNoDeviceEventState() {
        if ($('recent-events'))
            $('recent-events').innerHTML = '<div class="empty-state">Waiting for real device telemetry.</div>';

        if ($('fault-list'))
            $('fault-list').innerHTML = '<div class="empty-state">Waiting for real device telemetry.</div>';

        if ($('events-table'))
            $('events-table').innerHTML = '<tr><td colspan="4" class="empty-state">Waiting for real device telemetry.</td></tr>';
    }

    function setChartEmptyState(id, hasData, message) {
        const canvas = $(id);
        if (!canvas) return false;

        const wrapper = canvas.closest('.chart-wrap');
        if (!wrapper) return false;

        let empty = wrapper.querySelector('[data-chart-empty]');

        if (!hasData) {
            if (state.charts[id]) {
                state.charts[id].destroy();
                delete state.charts[id];
            }

            canvas.hidden = true;

            if (!empty) {
                empty = document.createElement('div');
                empty.className = 'empty-state chart-empty-state';
                empty.dataset.chartEmpty = 'true';
                wrapper.append(empty);
            }

            empty.textContent = message;
            return false;
        }

        canvas.hidden = false;
        empty?.remove();
        return true;
    }

    function setEmptyCharts(message) {
        for (const id of [
            'overview-chart', 'battery-chart', 'solar-chart',
            'brightness-chart', 'motion-chart', 'availability-chart'
        ]) {
            setChartEmptyState(id, false, message);
        }

        if ($('motion-summary'))
            $('motion-summary').innerHTML = `<div class="empty-state">${escapeHtml(message)}</div>`;
    }

    function connectionRows(check) {
        const rows = [['Browser to SignalR', state.hubStatus]];

        if (!check) {
            rows.push([
                'SolarGuard to MQTT broker',
                state.systemStatus
                    ? state.systemStatus.mqttConnected ? 'Connected' : 'Disconnected'
                    : 'Unknown'
            ]);

            setRows('device-connection-details', rows);
            return;
        }

        const reportedState = (value, link) => {
            if (value === true) return 'Connected';
            if (value === false) return 'Disconnected';

            if (check.status === 'ESP MQTT DISCONNECTED - WI-FI STATE UNKNOWN')
                return link === 'mqtt'
                    ? 'Disconnected (broker Last Will)'
                    : 'Unknown while ESP MQTT is disconnected';

            return check.lastSeen ? 'No fresh report' : 'ESP not detected by SolarGuard';
        };

        rows.push(
            ['SolarGuard to MQTT broker', check.mqttConnected ? 'Connected' : 'Disconnected'],
            ['ESP-01 Wi-Fi', reportedState(check.espWifiConnected, 'wifi')],
            ['ESP-01 MQTT', reportedState(check.espMqttConnected, 'mqtt')],
            [
                'Physical device presence',
                check.deviceAvailable
                    ? 'Online'
                    : check.status === 'ESP MQTT DISCONNECTED - WI-FI STATE UNKNOWN'
                        ? 'Offline; Wi-Fi state unknown'
                        : check.lastSeen ? 'Offline' : 'ESP not detected by SolarGuard'
            ],
            ['Last valid telemetry', localTime(check.lastTelemetryAt)],
            ['Last live heartbeat', localTime(check.lastHeartbeatAt)],
            ['Last device data', localTime(check.lastSeen)],
            ['ESP-01 IP address', check.wifiIpAddress || 'No reading'],
            ['Wi-Fi RSSI', check.wifiRssiDbm == null ? 'No reading' : `${check.wifiRssiDbm} dBm`],
            ['Wi-Fi connection attempts', check.wifiConnectionAttempts ?? 'No reading'],
            ['MQTT connection attempts', check.mqttConnectionAttempts ?? 'No reading'],
            ['Last disconnection reason', check.lastDisconnectReason || 'None reported']
        );

        setRows('device-connection-details', rows);
    }

    async function loadLatest() {
        if (!state.deviceId) {
            setNoTelemetryState();
            return;
        }

        try {
            const latest = await api(
                `/api/devices/${encodeURIComponent(state.deviceId)}/telemetry/latest`
            );

            const previousAt = Date.parse(state.latest?.recordedAt || '');
            const incomingAt = Date.parse(latest?.recordedAt || '');

            if (Number.isFinite(previousAt) &&
                Number.isFinite(incomingAt) &&
                incomingAt < previousAt)
                return;

            state.latest = latest;

            if ($('telemetry-waiting')) $('telemetry-waiting').hidden = true;

            const device = currentDevice();

            try {
                setDeviceLabels(device);
            } catch (error) {
                console.warn('[SolarGuard] Could not update device profile labels:', error);
            }

            const hasBattery = latest.batteryVoltageValid === true &&
                latest.batteryVoltage != null &&
                Number.isFinite(Number(latest.batteryVoltage));

            const hasSolar = latest.solarVoltageValid === true &&
                latest.solarVoltage != null &&
                Number.isFinite(Number(latest.solarVoltage));

            const hasSocEstimate = hasBattery &&
                latest.batteryStateOfChargeStatus === 'Fresh' &&
                Number.isFinite(Number(latest.batteryStateOfChargePercent));

            if ($('battery-voltage'))
                $('battery-voltage').textContent = hasBattery
                    ? Number(latest.batteryVoltage).toFixed(2)
                    : 'No reading';

            if ($('battery-soc'))
                $('battery-soc').textContent = hasSocEstimate
                    ? String(latest.batteryStateOfChargePercent)
                    : 'Unavailable';

            if ($('solar-voltage'))
                $('solar-voltage').textContent = hasSolar
                    ? Number(latest.solarVoltage).toFixed(2)
                    : 'Unavailable';

            if ($('battery-unit')) $('battery-unit').hidden = !hasBattery;
            if ($('battery-soc-unit')) $('battery-soc-unit').hidden = !hasSocEstimate;
            if ($('solar-unit')) $('solar-unit').hidden = !hasSolar;

            if ($('brightness'))
                $('brightness').textContent = latest.brightness == null
                    ? 'No reading'
                    : latest.brightness;

            if ($('brightness-unit'))
                $('brightness-unit').hidden = latest.brightness == null;

            if ($('battery-soc-status')) {
                $('battery-soc-status').textContent = hasSocEstimate
                    ? 'Estimated from pack voltage'
                    : latest.batteryStateOfChargeStatus === 'Stale'
                        ? 'Stale voltage reading'
                        : latest.batteryStateOfChargeStatus === 'Invalid'
                            ? 'Invalid voltage reading'
                            : 'Estimate unavailable';
            }

            if ($('light-state'))
                $('light-state').textContent = latest.lightEnabled == null
                    ? 'No reading'
                    : latest.lightEnabled ? 'Lamp output active' : 'Lamp output off';

            if ($('master-light-state'))
                $('master-light-state').textContent = latest.masterLightEnabled == null
                    ? 'No reading'
                    : latest.masterLightEnabled ? 'Enabled' : 'Disabled';

            if ($('uptime')) $('uptime').textContent = formatUptime(latest.uptimeSeconds);

            if ($('day-state'))
                $('day-state').textContent = latest.isNight == null
                    ? 'No reading'
                    : latest.isNight ? 'Night' : 'Day';

            if ($('motion-state'))
                $('motion-state').textContent = latest.motionDetected == null
                    ? 'No reading'
                    : latest.motionDetected ? 'Motion detected' : 'No motion';

            if ($('ldr-value'))
                $('ldr-value').textContent = latest.ldrValue == null
                    ? 'No reading'
                    : latest.ldrValue;

            if ($('last-seen') && device)
                $('last-seen').textContent = localTime(device.lastSeen);

            if ($('monitor-uptime'))
                $('monitor-uptime').textContent = formatUptime(latest.uptimeSeconds);

            updateMasterLightToggle();

            const chargerState = String(latest.chargerState || 'unavailable').toLowerCase();
            const chargerStateText = chargerState === 'enabled'
                ? 'Enabled (output active)'
                : chargerState === 'disabled' ? 'Disabled' : 'Unknown';

            const chargerReadyText = latest.chargerReady == null
                ? 'Unknown'
                : latest.chargerReady ? 'Ready' : 'Not ready';

            const feedbackText = latest.chargingFeedbackAvailable == null
                ? 'Unknown'
                : latest.chargingFeedbackAvailable
                    ? 'Available'
                    : 'Unavailable (no feedback sensor)';

            const reportedAt = localTime(latest.recordedAt);
            const solarAvailability = solarAvailabilityText(latest);

            if ($('charger-state')) $('charger-state').textContent = chargerStateText;
            if ($('charger-ready')) $('charger-ready').textContent = chargerReadyText;
            if ($('charging-feedback')) $('charging-feedback').textContent = feedbackText;
            if ($('solar-card-status')) $('solar-card-status').textContent = solarAvailability;
            if ($('battery-updated')) $('battery-updated').textContent = reportedAt;
            if ($('solar-updated')) $('solar-updated').textContent = reportedAt;
            if ($('lighting-updated')) $('lighting-updated').textContent = reportedAt;
            if ($('uptime-updated')) $('uptime-updated').textContent = reportedAt;
            if ($('charger-card-state')) $('charger-card-state').textContent = chargerStateText;
            if ($('charger-updated')) $('charger-updated').textContent = reportedAt;
            if ($('solar-availability')) $('solar-availability').textContent = solarAvailability;
            if ($('solar-availability-updated')) $('solar-availability-updated').textContent = reportedAt;

            if ($('pir-card-state'))
                $('pir-card-state').textContent = latest.motionDetected == null
                    ? 'No reading'
                    : latest.motionDetected ? 'Detected' : 'Clear';

            if ($('motion-hold-remaining'))
                $('motion-hold-remaining').textContent = latest.motionHoldRemainingSeconds == null
                    ? 'No reading'
                    : `${latest.motionHoldRemainingSeconds}s`;

            if ($('motion-updated')) $('motion-updated').textContent = reportedAt;

            if ($('ldr-card-state'))
                $('ldr-card-state').textContent = latest.isNight == null
                    ? 'No reading'
                    : latest.isNight ? 'Night' : 'Day';

            if ($('ldr-card-value'))
                $('ldr-card-value').textContent = latest.ldrValue == null
                    ? 'No reading'
                    : latest.ldrValue;

            if ($('ldr-updated')) $('ldr-updated').textContent = reportedAt;

            setRows('sensor-details', [
                ['Battery voltage', voltageText(latest.batteryVoltage, hasBattery)],
                [
                    'Battery state of charge (estimate)',
                    hasSocEstimate
                        ? `${latest.batteryStateOfChargePercent}% (estimated)`
                        : latest.batteryStateOfChargeStatus === 'Stale'
                            ? 'Stale reading'
                            : 'Unavailable'
                ],
                ['Solar panel voltage', hasSolar ? voltageText(latest.solarVoltage, true) : 'Unavailable'],
                ['Battery voltage sensor', hasBattery ? 'Valid' : 'Invalid / no reading'],
                ['Solar voltage sensor', hasSolar ? 'Valid' : 'Unavailable'],
                ['Solar availability', solarAvailability],
                ['Telemetry freshness', telemetryIsFresh(latest) ? 'Fresh' : 'Stale'],
                ['LDR reading', latest.ldrValue == null ? 'No reading' : latest.ldrValue],
                ['Ambient state', latest.isNight == null ? 'No reading' : latest.isNight ? 'Night' : 'Day'],
                ['PIR motion', latest.motionDetected == null ? 'No reading' : latest.motionDetected ? 'Detected' : 'Clear'],
                ['Motion hold remaining', latest.motionHoldRemainingSeconds == null ? 'No reading' : `${latest.motionHoldRemainingSeconds} seconds`],
                ['Master light control', latest.masterLightEnabled == null ? 'No reading' : latest.masterLightEnabled ? 'Enabled' : 'Disabled'],
                ['Lamp output', latest.lightEnabled == null ? 'No reading' : latest.lightEnabled ? 'Active' : 'Off'],
                ['Brightness', latest.brightness == null ? 'No reading' : `${latest.brightness}%`],
                ['Charger state', chargerStateText],
                ['Charger readiness', chargerReadyText],
                ['Actual charge feedback', feedbackText],
                ['Uptime', formatUptime(latest.uptimeSeconds)],
                ['Last successful telemetry', reportedAt],
                ['ESP8266 IP address', device?.wifiIpAddress || 'No reading'],
                ['Wi-Fi RSSI', device?.wifiRssiDbm == null ? 'No reading' : `${device.wifiRssiDbm} dBm`],
                ['MQTT broker', state.systemStatus?.mqttConnected ? 'Connected' : 'Disconnected'],
                ['Last connection report', localTime(device?.lastAvailabilityAt)],
                ['Last disconnection reason', device?.lastDisconnectReason || 'None reported'],
                ['Source', 'Physical device telemetry']
            ]);
        } catch (error) {
            if (error.message.includes('No telemetry')) {
                state.latest = null;
                setNoTelemetryState();
                return;
            }

            console.error('[SolarGuard] Latest-telemetry API request failed:', error);
            showMessage(error.message, 'error');
        }
    }

    function confirmedMasterLightState() {
        const telemetryValue = typeof state.latest?.masterLightEnabled === 'boolean'
            ? state.latest.masterLightEnabled
            : null;

        const telemetryAt = Date.parse(state.latest?.recordedAt || '');
        const ack = state.acknowledgedLightState;
        const ackAt = Date.parse(ack?.acknowledgedAt || '');

        if (ack && (
            telemetryValue === null ||
            !Number.isFinite(telemetryAt) ||
            !Number.isFinite(ackAt) ||
            telemetryAt < ackAt
        )) {
            return ack.enabled;
        }

        return telemetryValue;
    }

    function updateMasterLightToggle() {
        const button = $('master-light-toggle');
        if (!button) return;

        const enabled = confirmedMasterLightState();
        const pending = state.pendingLightCommand;

        const online = state.connectionCheck?.deviceAvailable === true &&
            state.connectionCheck?.mqttConnected === true;

        const label = $('master-light-toggle-label');
        const status = $('master-light-status');

        button.disabled = Boolean(pending) || !online || enabled === null;
        button.classList.toggle('is-enabled', !pending && enabled === true);
        button.classList.toggle('is-disabled', !pending && enabled === false);
        button.classList.toggle('is-pending', Boolean(pending));

        button.setAttribute('aria-pressed', String(enabled === true));
        button.setAttribute('aria-busy', String(Boolean(pending)));

        if (status) {
            status.classList.toggle(
                'is-success',
                state.lightCommandFeedbackKind === 'success' && !pending
            );

            status.classList.toggle(
                'is-error',
                state.lightCommandFeedbackKind === 'failed' && !pending
            );
        }

        if (label) {
            label.textContent = pending
                ? `Turning automatic lighting ${pending.enabled ? 'ON' : 'OFF'}…`
                : enabled === null
                    ? 'Waiting for device state'
                    : `Automatic lighting ${enabled ? 'ON' : 'OFF'} · click to turn ${enabled ? 'OFF' : 'ON'}`;
        }

        if (status) {
            status.textContent = pending
                ? `Command ${pending.commandId || 'being submitted'} is ${pending.status || 'pending'}; waiting for Nano acknowledgement.`
                : state.lightCommandFeedback || (
                    enabled === null
                        ? 'Device state has not been confirmed.'
                        : enabled
                            ? 'Enabled: Nano follows the ambient-light and motion sensors.'
                            : 'Disabled: Nano forces lamp PWM output to zero.'
                );
        }
    }

    function formatUptime(seconds) {
        if (seconds == null ||
            !Number.isFinite(Number(seconds)) ||
            Number(seconds) < 0)
            return 'No reading';

        seconds = Math.floor(Number(seconds));

        const days = Math.floor(seconds / 86400);
        seconds %= 86400;

        const hours = Math.floor(seconds / 3600);
        seconds %= 3600;

        const minutes = Math.floor(seconds / 60);

        return `${days ? `${days}d ` : ''}${hours}h ${minutes}m`;
    }

    function chart(id, label, color, points, labels, options = {}) {
        const canvas = $(id);

        const hasData = points.some(value =>
            value != null && Number.isFinite(Number(value))
        );

        if (!canvas ||
            !window.Chart ||
            !setChartEmptyState(id, hasData, 'No real readings recorded for this period.'))
            return;

        const data = {
            labels,
            datasets: [{
                label,
                data: points,
                borderColor: color,
                backgroundColor: `${color}22`,
                borderWidth: 2,
                pointRadius: points.length > 50 ? 0 : 2,
                fill: true,
                tension: 0.28,
                stepped: options.stepped || false
            }]
        };

        if (state.charts[id]) {
            state.charts[id].data = data;
            state.charts[id].update();
            return;
        }

        state.charts[id] = new Chart(canvas, {
            type: options.type || 'line',
            data,
            options: {
                responsive: true,
                maintainAspectRatio: false,
                plugins: { legend: { display: false } },
                scales: {
                    x: {
                        ticks: { maxTicksLimit: 8, color: '#788397' },
                        grid: { display: false }
                    },
                    y: {
                        ticks: { color: '#788397' },
                        grid: { color: '#edf0f4' }
                    }
                }
            }
        });
    }

    function rangeQuery(fromId, toId) {
        const p = new URLSearchParams();
        const from = $(fromId)?.value;
        const to = $(toId)?.value;

        if (from) p.set('from', new Date(from).toISOString());
        if (to) p.set('to', new Date(to).toISOString());

        return p.toString();
    }

    async function loadAnalytics() {
        if (!state.deviceId) {
            setEmptyCharts('Waiting for real device telemetry.');
            return;
        }

        try {
            const query = rangeQuery('range-from', 'range-to');

            const [history, events] = await Promise.all([
                api(`/api/devices/${encodeURIComponent(state.deviceId)}/telemetry/history?page=1&pageSize=500${query ? `&${query}` : ''}`),
                api(`/api/devices/${encodeURIComponent(state.deviceId)}/events?page=1&pageSize=500${query ? `&${query}` : ''}`)
            ]);

            const points = history.items.slice().reverse();
            const labels = points.map(x => new Date(x.recordedAt).toLocaleString());

            if ($('overview-chart')) {
                const c = $('overview-chart');

                const hasVoltage = points.some(x =>
                    (x.batteryVoltageValid && Number.isFinite(Number(x.batteryVoltage))) ||
                    (x.solarVoltageValid && Number.isFinite(Number(x.solarVoltage)))
                );

                if (window.Chart &&
                    setChartEmptyState('overview-chart', hasVoltage, 'No real voltage readings recorded for this period.')) {

                    const data = {
                        labels,
                        datasets: [
                            {
                                label: 'Battery voltage',
                                data: points.map(x => x.batteryVoltageValid ? x.batteryVoltage : null),
                                borderColor: '#15a879',
                                backgroundColor: '#15a87922',
                                fill: false,
                                tension: .3,
                                pointRadius: 0
                            },
                            {
                                label: 'Solar panel voltage',
                                data: points.map(x => x.solarVoltageValid ? x.solarVoltage : null),
                                borderColor: '#e6a72e',
                                backgroundColor: '#e6a72e22',
                                fill: false,
                                tension: .3,
                                pointRadius: 0
                            }
                        ]
                    };

                    if (state.charts.overview) {
                        state.charts.overview.data = data;
                        state.charts.overview.update();
                    } else {
                        state.charts.overview = new Chart(c, {
                            type: 'line',
                            data,
                            options: chartOptions(true)
                        });
                    }
                }
            }

            chart(
                'battery-chart',
                'Battery voltage',
                '#15a879',
                points.map(x => x.batteryVoltageValid ? x.batteryVoltage : null),
                labels
            );

            chart(
                'solar-chart',
                'Solar voltage',
                '#e6a72e',
                points.map(x => x.solarVoltageValid ? x.solarVoltage : null),
                labels
            );

            chart(
                'brightness-chart',
                'Brightness',
                '#6485e8',
                points.map(x => x.brightness),
                labels
            );

            const motions = events.items.filter(x => x.eventType === 'MOTION_DETECTED');

            chart(
                'motion-chart',
                'Motion detection',
                '#13a879',
                motions.map(() => 1),
                motions.map(x => new Date(x.recordedAt).toLocaleString()),
                { type: 'bar' }
            );

            if ($('motion-summary')) {
                $('motion-summary').innerHTML = motions.length
                    ? `<div class="motion-total">${motions.length}<small>detections in selected range</small></div><div class="motion-times">${motions.slice(0, 12).map(x => `<div>${escapeHtml(localTime(x.recordedAt))}<b>${escapeHtml(x.severity)}</b></div>`).join('')}</div>`
                    : '<div class="empty-state">No real motion events in this range.</div>';
            }

            const availability = events.items
                .filter(x => ['CONNECTED', 'DISCONNECTED'].includes(x.eventType))
                .slice()
                .reverse();

            chart(
                'availability-chart',
                'Online state (1 = online)',
                '#6485e8',
                availability.map(x => x.eventType === 'CONNECTED' ? 1 : 0),
                availability.map(x => new Date(x.recordedAt).toLocaleString()),
                { stepped: 'before' }
            );
        } catch (error) {
            showMessage(error.message, 'error');
        }
    }

    function chartOptions(legend) {
        return {
            responsive: true,
            maintainAspectRatio: false,
            interaction: { mode: 'index', intersect: false },
            plugins: {
                legend: {
                    display: legend,
                    labels: { color: '#566174', usePointStyle: true }
                }
            },
            scales: {
                x: {
                    ticks: { maxTicksLimit: 8, color: '#788397' },
                    grid: { display: false }
                },
                y: {
                    ticks: { color: '#788397' },
                    grid: { color: '#edf0f4' }
                }
            }
        };
    }

    function eventMarkup(item, compact = false) {
        return `<div class="event-item"><span class="event-symbol ${item.severity === 'ERROR' ? 'event-error' : item.severity === 'WARNING' ? 'event-warning' : ''}">?</span><div class="event-copy"><b>${escapeHtml(item.eventType.replaceAll('_', ' '))}</b><small>${escapeHtml(item.description)}</small></div><time>${escapeHtml(localTime(item.recordedAt))}</time>${!compact ? `<span class="severity-tag severity-${escapeHtml(item.severity.toLowerCase())}">${escapeHtml(item.severity)}</span>` : ''}</div>`;
    }

    function renderEventPagination() {
        const totalPages = Math.max(
            1,
            Math.ceil(state.eventTotal / state.eventPageSize)
        );

        const start = state.eventTotal === 0
            ? 0
            : ((state.eventPage - 1) * state.eventPageSize) + 1;

        const end = Math.min(
            state.eventPage * state.eventPageSize,
            state.eventTotal
        );

        const info = $('events-pagination-info');
        const pageInfo = $('events-page-info');
        const previous = $('events-prev');
        const next = $('events-next');

        if (info) {
            info.textContent = state.eventTotal === 0
                ? 'Showing 0 events'
                : `Showing ${start}–${end} of ${state.eventTotal} events`;
        }

        if (pageInfo)
            pageInfo.textContent = `Page ${state.eventPage} of ${totalPages}`;

        if (previous)
            previous.disabled = state.eventPage <= 1;

        if (next)
            next.disabled = state.eventPage >= totalPages;
    }

    async function loadEvents(requestedPage = state.eventPage) {
        if (!state.deviceId) {
            state.eventTotal = 0;
            state.eventPage = 1;
            setNoDeviceEventState();
            renderEventPagination();
            return;
        }

        state.eventPage = Math.max(1, requestedPage);

        try {
            const query = rangeQuery('events-from', 'events-to');
            const deviceId = state.deviceId;

            const tableQuery = new URLSearchParams({
                page: String(state.eventPage),
                pageSize: String(state.eventPageSize)
            });

            if (query) {
                const filters = new URLSearchParams(query);

                for (const [key, value] of filters.entries())
                    tableQuery.set(key, value);
            }

            const tableData = await api(
                `/api/devices/${encodeURIComponent(deviceId)}/events?${tableQuery}`
            );

            if (deviceId !== state.deviceId) return;

            state.eventTotal = Number(tableData.total || 0);

            const totalPages = Math.max(
                1,
                Math.ceil(state.eventTotal / state.eventPageSize)
            );

            // If filters reduce the number of pages, move to the last valid page.
            if (state.eventPage > totalPages) {
                await loadEvents(totalPages);
                return;
            }

            if ($('events-table')) {
                $('events-table').innerHTML = tableData.items.length
                    ? tableData.items.map(x => `
                        <tr>
                            <td>${escapeHtml(localTime(x.recordedAt))}</td>
                            <td><b>${escapeHtml(x.eventType.replaceAll('_', ' '))}</b></td>
                            <td>${escapeHtml(x.description)}</td>
                            <td>
                                <span class="severity-tag severity-${escapeHtml(x.severity.toLowerCase())}">
                                    ${escapeHtml(x.severity)}
                                </span>
                            </td>
                        </tr>
                    `).join('')
                    : '<tr><td colspan="4" class="empty-state">No real device events in the selected range.</td></tr>';
            }

            renderEventPagination();

            // Keep the Overview recent-events and fault lists independent
            // of the Events table's 10-record pagination.
            if ($('recent-events') || $('fault-list')) {
                const dashboardQuery = new URLSearchParams({
                    page: '1',
                    pageSize: '200'
                });

                if (query) {
                    const filters = new URLSearchParams(query);

                    for (const [key, value] of filters.entries())
                        dashboardQuery.set(key, value);
                }

                const dashboardData = await api(
                    `/api/devices/${encodeURIComponent(deviceId)}/events?${dashboardQuery}`
                );

                if (deviceId !== state.deviceId) return;

                const dashboardEvents = dashboardData.items || [];

                if ($('recent-events')) {
                    $('recent-events').innerHTML = dashboardEvents.length
                        ? dashboardEvents.slice(0, 5).map(x => eventMarkup(x, true)).join('')
                        : '<div class="empty-state">No real device events recorded yet.</div>';
                }

                if ($('fault-list')) {
                    const faults = dashboardEvents.filter(x =>
                        ['ERROR', 'WARNING'].includes(x.severity) ||
                        x.eventType.includes('FAULT') ||
                        x.eventType.includes('BATTERY')
                    );

                    $('fault-list').innerHTML = faults.length
                        ? faults.slice(0, 12).map(x => eventMarkup(x, true)).join('')
                        : '<div class="empty-state">No reported faults or warnings.</div>';
                }
            }

            const telemetryUrl =
                `/api/reports/${encodeURIComponent(deviceId)}/telemetry.csv${query ? `?${query}` : ''}`;

            const eventsUrl =
                `/api/reports/${encodeURIComponent(deviceId)}/events.csv${query ? `?${query}` : ''}`;

            for (const id of ['analytics-export', 'telemetry-export']) {
                if ($(id)) $(id).href = telemetryUrl;
            }

            if ($('events-export'))
                $('events-export').href = eventsUrl;

        } catch (error) {
            showMessage(error.message, 'error');
        }
    }
    function renderTelemetryPagination() {
        const totalPages = Math.max(1, Math.ceil(state.telemetryTotal / state.telemetryPageSize));
        const info = $('telemetry-pagination-info');
        const pageInfo = $('telemetry-page-info');
        const previous = $('telemetry-prev');
        const next = $('telemetry-next');
        const container = $('telemetry-pagination');

        if (info) {
            const start = state.telemetryTotal === 0
                ? 0
                : ((state.telemetryPage - 1) * state.telemetryPageSize) + 1;
            const end = Math.min(state.telemetryPage * state.telemetryPageSize, state.telemetryTotal);
            info.textContent = `Showing ${start}-${end} of ${state.telemetryTotal} readings`;
        }

        if (pageInfo) pageInfo.textContent = `Page ${state.telemetryPage} of ${totalPages}`;
        if (previous) previous.disabled = state.telemetryPage <= 1;
        if (next) next.disabled = state.telemetryPage >= totalPages;
        if (container) container.hidden = state.telemetryTotal === 0;
    }

    async function loadTelemetryHistory(requestedPage = state.telemetryPage) {
        const table = $('telemetry-history-table');
        if (!table || state.telemetryHistoryLoading) return;

        const deviceId = state.deviceId;

        if (!deviceId) {
            state.telemetryTotal = 0;
            state.telemetryPage = 1;
            table.innerHTML = '<tr><td colspan="7" class="empty-state">Select a device to view telemetry history.</td></tr>';
            renderTelemetryPagination();
            return;
        }

        state.telemetryPage = Math.max(1, requestedPage);
        state.telemetryHistoryLoading = true;
        table.innerHTML = '<tr><td colspan="7" class="empty-state">Loading telemetry history...</td></tr>';

        try {
            const fromInput = $('monitor-history-from');
            const toInput = $('monitor-history-to');

            const now = new Date();
            const yesterday = new Date(now.getTime() - 24 * 60 * 60 * 1000);

            if (fromInput && !fromInput.value) {
                fromInput.value = yesterday.toISOString().slice(0, 16);
            }

            if (toInput && !toInput.value) {
                toInput.value = now.toISOString().slice(0, 16);
            }

            const query = rangeQuery('monitor-history-from', 'monitor-history-to');

            const params = new URLSearchParams({
                page: String(state.telemetryPage),
                pageSize: String(state.telemetryPageSize)
            });

            if (query) {
                const filters = new URLSearchParams(query);
                for (const [key, value] of filters.entries()) {
                    params.set(key, value);
                }
            }

            const url = `/api/devices/${encodeURIComponent(deviceId)}/telemetry/history?${params.toString()}`;
            let data = await api(url);

            if (deviceId !== state.deviceId) return;

            const total = Number(data?.total ?? 0);
            const totalPages = Math.max(1, Math.ceil(total / state.telemetryPageSize));

            if (total > 0 && state.telemetryPage > totalPages) {
                state.telemetryPage = totalPages;
                params.set('page', String(totalPages));

                data = await api(
                    `/api/devices/${encodeURIComponent(deviceId)}/telemetry/history?${params.toString()}`
                );

                if (deviceId !== state.deviceId) return;
            }

            state.telemetryTotal = Number(data?.total ?? 0);

            const items = Array.isArray(data?.items) ? data.items : [];

            if (!items.length) {
                table.innerHTML = '<tr><td colspan="7" class="empty-state">No telemetry readings found for this date range.</td></tr>';
                renderTelemetryPagination();
                return;
            }

            const voltage = (value, valid) =>
                valid === true && value != null && Number.isFinite(Number(value))
                    ? `${Number(value).toFixed(2)} V`
                    : 'No reading';

            const brightness = value =>
                value == null ? 'No reading' : `${value}%`;

            const ambient = value =>
                value == null ? 'Unknown' : value ? 'Night' : 'Day';

            const motion = value =>
                value == null ? 'Unknown' : value ? 'Detected' : 'Clear';

            const lamp = value =>
                value == null ? 'Unknown' : value ? 'Active' : 'Off';

            const safe = value => escapeHtml(String(value ?? '—'));

            table.innerHTML = items.map(item => {
                const timestamp = item.recordedAt
                    ? new Date(item.recordedAt).toLocaleString()
                    : 'Unknown';

                return `
                    <tr>
                        <td>${safe(timestamp)}</td>
                        <td>${safe(voltage(item.batteryVoltage, item.batteryVoltageValid))}</td>
                        <td>${safe(voltage(item.solarVoltage, item.solarVoltageValid))}</td>
                        <td>${safe(brightness(item.brightness))}</td>
                        <td>${safe(ambient(item.isNight))}</td>
                        <td>${safe(motion(item.motionDetected))}</td>
                        <td>${safe(lamp(item.lightEnabled))}</td>
                    </tr>`;
            }).join('');

            renderTelemetryPagination();
        } catch (error) {
            console.error('Telemetry history could not be loaded:', error);
            table.innerHTML = '<tr><td colspan="7" class="empty-state">Unable to load telemetry history. Please try again.</td></tr>';
        } finally {
            state.telemetryHistoryLoading = false;
        }
    }

    async function loadConfig() {
        if (!state.deviceId) return;

        try {
            const data = await api(
                `/api/devices/${encodeURIComponent(state.deviceId)}/configuration`
            );

            const c = data.configuration || {};

            const values = {
                'standby-brightness': c.standbyBrightness,
                'motion-brightness': c.motionBrightness,
                'motion-hold': c.motionHoldDuration,
                'setting-name': data.name,
                'setting-id': data.deviceIdentifier,
                'setting-location': data.location,
                'setting-standby': c.standbyBrightness,
                'setting-motion': c.motionBrightness,
                'setting-hold': c.motionHoldDuration
            };

            for (const [id, value] of Object.entries(values)) {
                const element = $(id);

                if (
                    element &&
                    value !== undefined &&
                    value !== null &&
                    document.activeElement !== element
                ) {
                    element.value = value;
                }
            }
        } catch (error) {
            showMessage(error.message, 'error');
        }
    }

    function configurationFrom(prefix = 'setting-') {
        const setting = prefix === 'setting-';

        const get = field => $(setting
            ? `setting-${field}`
            : ({
                standby: 'standby-brightness',
                motion: 'motion-brightness',
                hold: 'motion-hold'
            }[field]))?.value;

        return {
            name: setting ? $('setting-name')?.value ?? '' : currentDevice()?.name ?? '',
            location: setting ? $('setting-location')?.value ?? '' : currentDevice()?.location ?? '',
            standbyBrightness: Number(get('standby')),
            motionBrightness: Number(get('motion')),
            motionHoldDuration: Number(get('hold'))
        };
    }

    async function saveConfiguration(data, feedbackId) {
        try {
            const result = await api(
                `/api/devices/${encodeURIComponent(state.deviceId)}/configuration`,
                {
                    method: 'PUT',
                    body: JSON.stringify(data)
                }
            );

            const text = result.message || 'Settings saved.';

            if ($(feedbackId)) $(feedbackId).textContent = text;

            showMessage(text, 'success');

            await Promise.all([loadDevices(), loadConfig()]);
        } catch (error) {
            if ($(feedbackId)) $(feedbackId).textContent = error.message;
            showMessage(error.message, 'error');
        }
    }

    /*
     * Complete the currently tracked command.
     * The command object is kept stable while the same command remains active,
     * so a refresh from another browser cannot accidentally replace it.
     */
    function completeLightCommand(status, pending = state.pendingLightCommand) {
        if (!pending || state.pendingLightCommand !== pending) return;

        if (status.status === 'Succeeded') {
            state.acknowledgedLightState = {
                enabled: pending.enabled,
                acknowledgedAt: status.acknowledgedAt
            };

            state.lightCommandFeedback =
                `Nano acknowledged automatic lighting ${pending.enabled ? 'ON' : 'OFF'}.`;

            state.lightCommandFeedbackKind = 'success';
        } else {
            state.lightCommandFeedback = status.status === 'Failed'
                ? `Command failed: ${status.resultMessage || 'Nano rejected the request.'}`
                : status.status === 'Expired'
                    ? 'Command expired; the device did not confirm this change.'
                    : `Command status: ${status.status}.`;

            state.lightCommandFeedbackKind = 'failed';
        }

        state.pendingLightCommand = null;
        updateMasterLightToggle();
    }

    /*
     * This is the important cross-browser synchronization function.
     * It reads the authoritative active lighting command from the backend.
     */
    async function syncActiveLightCommand() {
        if (!state.deviceId || state.activeLightSyncing) return false;

        state.activeLightSyncing = true;

        try {
            const deviceId = state.deviceId;

            const active = await api(
                `/api/devices/${encodeURIComponent(deviceId)}/commands/active`
            );

            // Ignore a late response if the user has switched devices.
            if (deviceId !== state.deviceId) return false;

            if (active && active.commandId) {
                const enabled = active.commandType === 'LIGHT_ON';
                const existing = state.pendingLightCommand;

                if (existing?.commandId === active.commandId) {
                    existing.enabled = enabled;
                    existing.status = active.status;
                    existing.expiresAt = active.expiresAt;
                } else {
                    state.pendingLightCommand = {
                        enabled,
                        commandId: active.commandId,
                        status: active.status,
                        expiresAt: active.expiresAt,
                        polling: false,
                        discoveredFromServer: true
                    };

                    state.lightCommandFeedback = null;
                    state.lightCommandFeedbackKind = null;
                }

                updateMasterLightToggle();
                return true;
            }

            /*
             * The backend no longer reports an active command.
             * Check the last known command's final status before unlocking.
             */
            const pending = state.pendingLightCommand;

            if (pending?.commandId) {
                try {
                    const result = await api(
                        `/api/devices/${encodeURIComponent(deviceId)}/commands/${encodeURIComponent(pending.commandId)}`
                    );

                    if (deviceId !== state.deviceId) return false;

                    if (!['Pending', 'Sent'].includes(result.status)) {
                        completeLightCommand(result, pending);

                        await Promise.all([
                            loadLatest(),
                            loadEvents()
                        ]);

                        return false;
                    }

                    // The command may still be active while the active-list
                    // request and status request cross in time.
                    pending.status = result.status;
                    updateMasterLightToggle();
                    return true;
                } catch (error) {
                    console.warn(
                        '[SolarGuard] Could not confirm the last lighting command:',
                        error
                    );
                }
            }

            /*
             * Do not clear a command while its POST request is still in flight.
             */
            if (pending && !pending.commandId && pending.status === 'submitting') {
                updateMasterLightToggle();
                return true;
            }

            if (pending && !pending.commandId) {
                state.pendingLightCommand = null;
            }

            updateMasterLightToggle();
            return false;
        } catch (error) {
            console.warn(
                '[SolarGuard] Could not synchronize the active lighting command:',
                error
            );

            return false;
        } finally {
            state.activeLightSyncing = false;
        }
    }

    async function sendMasterLightToggle() {
        if (state.pendingLightCommand) return;

        const confirmed = confirmedMasterLightState();
        if (confirmed === null) return;

        const enabled = !confirmed;

        const pending = {
            enabled,
            commandId: null,
            status: 'submitting',
            polling: false
        };

        state.pendingLightCommand = pending;
        state.lightCommandFeedback = null;
        state.lightCommandFeedbackKind = null;

        updateMasterLightToggle();

        try {
            const command = enabled ? 'LIGHT_ON' : 'LIGHT_OFF';

            const response = await api(
                `/api/devices/${encodeURIComponent(state.deviceId)}/commands`,
                {
                    method: 'POST',
                    body: JSON.stringify({
                        deviceId: state.deviceId,
                        command,
                        value: null,
                        expiresAtUtc: new Date(Date.now() + 120000).toISOString()
                    })
                }
            );

            pending.commandId = response.commandId;
            pending.status = response.status;
            pending.polling = true;

            console.info('[SolarGuard] Master light command submitted', {
                commandId: response.commandId,
                direction: 'dashboard->API',
                command,
                status: response.status
            });

            updateMasterLightToggle();

            /*
             * Verify against the backend's shared active-command record.
             */
            await syncActiveLightCommand();

            const currentPending = state.pendingLightCommand;

            if (!currentPending ||
                currentPending.commandId !== response.commandId)
                return;

            const result = await waitForCommand(
                response.commandId,
                $('command-feedback')
            );

            currentPending.polling = false;

            if (result) {
                completeLightCommand(result, currentPending);
            } else {
                currentPending.status = 'awaiting device acknowledgement';

                state.lightCommandFeedback =
                    `Command ${response.commandId} is still awaiting a device acknowledgement. The dashboard will continue checking its status.`;

                updateMasterLightToggle();
            }
        } catch (error) {
            /*
             * HTTP 409 means another browser already submitted a lighting
             * command. It is not a new command failure.
             */
            if (error.status === 409) {
                state.pendingLightCommand = null;

                await syncActiveLightCommand();

                if (state.pendingLightCommand) {
                    state.lightCommandFeedback =
                        'A lighting command is already being processed. This dashboard is now following that command.';

                    state.lightCommandFeedbackKind = null;
                    updateMasterLightToggle();

                    if ($('command-feedback')) {
                        $('command-feedback').textContent =
                            'Another dashboard submitted the command. Waiting for the same Nano acknowledgement.';
                    }

                    return;
                }
            }

            if (state.pendingLightCommand === pending)
                state.pendingLightCommand = null;

            state.lightCommandFeedback = `Command failed: ${error.message}`;
            state.lightCommandFeedbackKind = 'failed';

            if ($('command-feedback'))
                $('command-feedback').textContent = error.message;

            showMessage(error.message, 'error');
            updateMasterLightToggle();
        }
    }

    async function refreshPendingLightCommand() {
        await syncActiveLightCommand();
    }

    async function waitForCommand(commandId, feedback) {
        for (let i = 0; i < 8; i++) {
            const status = await api(
                `/api/devices/${encodeURIComponent(state.deviceId)}/commands/${encodeURIComponent(commandId)}`
            );

            if (!['Pending', 'Sent'].includes(status.status)) {
                console.info('[SolarGuard] Command result received', {
                    commandId,
                    messageType: 'ack',
                    direction: 'device->backend->dashboard',
                    status: status.status,
                    acknowledgedAt: status.acknowledgedAt
                });

                if (feedback) {
                    if (status.status === 'Succeeded') {
                        feedback.textContent =
                            `Succeeded; device acknowledged: ${status.resultMessage || 'command applied.'}`;
                    } else if (status.status === 'Failed') {
                        feedback.textContent =
                            `Failed; device acknowledged: ${status.resultMessage || 'command rejected.'}`;
                    } else if (status.status === 'Expired' && status.acknowledgedAt) {
                        feedback.textContent =
                            `Expired; device acknowledged: ${status.resultMessage || 'command was not executed before expiry.'}`;
                    } else if (status.status === 'Expired') {
                        feedback.textContent =
                            'Expired without a device acknowledgement; execution is unconfirmed.';
                    } else {
                        feedback.textContent = `Command status: ${status.status}.`;
                    }
                }

                await Promise.all([
                    loadLatest(),
                    loadEvents()
                ]);

                return status;
            }

            if (feedback) {
                feedback.textContent = status.status === 'Sent'
                    ? `Published to the MQTT broker; awaiting device acknowledgement (${commandId}).`
                    : `Accepted and queued; not yet published to MQTT (${commandId}).`;
            }

            await new Promise(resolve => setTimeout(resolve, 1500));
        }

        console.warn(
            '[SolarGuard] No device command acknowledgement received before polling ended',
            { commandId }
        );

        if (feedback) {
            feedback.textContent =
                'No device acknowledgement received yet. Execution is unconfirmed; SolarGuard will continue checking command status.';
        }

        return null;
    }

    async function loadSystemStatus() {
        try {
            const s = await api('/api/system/status');

            state.systemStatus = s;

            if ($('mqtt-link'))
                $('mqtt-link').textContent = s.mqttConnected ? 'Connected' : 'Offline';
        } catch {
            state.systemStatus = null;

            if ($('mqtt-link'))
                $('mqtt-link').textContent = 'Unknown';
        }

        connectionRows(state.connectionCheck);
    }

    async function loadConnectionStatus() {
        if (!state.deviceId) return;

        try {
            const check = await api(
                `/api/devices/${encodeURIComponent(state.deviceId)}/connection-check?checked=${Date.now()}`
            );

            state.connectionCheck = check;

            renderDevicePresence(check);
            connectionRows(check);
            updateMasterLightToggle();
        } catch {
            state.connectionCheck = null;
            renderDevicePresence(null);
            updateMasterLightToggle();
        }
    }

    function setDefaultRanges() {
        const now = new Date();
        const from = new Date(now.getTime() - 24 * 60 * 60 * 1000);

        const localInput = d =>
            new Date(d.getTime() - d.getTimezoneOffset() * 60000)
                .toISOString()
                .slice(0, 16);

        for (const id of ['range-to', 'events-to']) {
            if ($(id)) $(id).value = localInput(now);
        }

        for (const id of ['range-from', 'events-from']) {
            if ($(id)) $(id).value = localInput(from);
        }
    }

    async function refreshAll() {
        let hasDevice;

        try {
            hasDevice = await loadDevices();
        } catch (error) {
            console.error('[SolarGuard] Device-list API request failed:', error);
            showMessage(`Could not reach API: ${error.message}`, 'error');
            return;
        }

        if (!hasDevice) {
            await loadSystemStatus();

            state.connectionCheck = null;
            renderDevicePresence(null);
            updateMasterLightToggle();

            return;
        }

        await Promise.all([
            loadLatest(),
            loadEvents(),
            loadSystemStatus(),
            loadConnectionStatus(),
            refreshPendingLightCommand()
        ]);

        refreshSolarStatusDisplay();

        if (page === 'Analytics' || page === 'Index')
            await loadAnalytics();

        if (page === 'Control' || page === 'Settings')
            await loadConfig();
    
        if (page === 'Monitoring') await loadTelemetryHistory();
    }

    function attachEvents() {
        $('device-picker')?.addEventListener('change', async e => {
            state.deviceId = e.target.value;
            state.eventPage = 1;
    state.telemetryPage = 1;
            localStorage.setItem('sg-device', state.deviceId);

            state.latest = null;
            state.pendingLightCommand = null;
            state.acknowledgedLightState = null;
            state.lightCommandFeedback = null;
            state.lightCommandFeedbackKind = null;

            await refreshAll();
        });

        $('apply-range')?.addEventListener('click', loadAnalytics);
        $('apply-events')?.addEventListener('click', () => {
            state.eventPage = 1;
            void loadEvents(1);
        });

        $('events-prev')?.addEventListener('click', () => {
            if (state.eventPage > 1)
                void loadEvents(state.eventPage - 1);
        });

        $('events-next')?.addEventListener('click', () => {
            const totalPages = Math.max(
                1,
                Math.ceil(state.eventTotal / state.eventPageSize)
            );

            if (state.eventPage < totalPages)
                void loadEvents(state.eventPage + 1);
        });
        $('apply-telemetry-history')?.addEventListener('click', () => {
    state.telemetryPage = 1;
    void loadTelemetryHistory(1);
});

$('telemetry-prev')?.addEventListener('click', () => {
    if (state.telemetryPage > 1) {
        void loadTelemetryHistory(state.telemetryPage - 1);
    }
});

$('telemetry-next')?.addEventListener('click', () => {
    const pages = Math.max(1, Math.ceil(state.telemetryTotal / state.telemetryPageSize));

    if (state.telemetryPage < pages) {
        void loadTelemetryHistory(state.telemetryPage + 1);
    }
});
$('master-light-toggle')?.addEventListener('click', sendMasterLightToggle);

        $('save-control-config')?.addEventListener('click', () => {
            saveConfiguration({
                ...configurationFrom(''),
                standbyBrightness: Number($('standby-brightness').value),
                motionBrightness: Number($('motion-brightness').value),
                motionHoldDuration: Number($('motion-hold').value)
            }, 'command-feedback');
        });

        $('save-settings')?.addEventListener('click', () => {
            saveConfiguration(
                configurationFrom('setting-'),
                'settings-feedback'
            );
        });
    }

    function updateDashboardConnectionUi() {
        const hubState = state.hub?.state;

        if (hubState === 'Connected')
            state.hubStatus = 'Connected';
        else if (hubState === 'Reconnecting')
            state.hubStatus = 'Reconnecting';
        else if (hubState === 'Connecting')
            state.hubStatus = state.hubHasConnected ? 'Reconnecting' : 'Connecting';
        else if (state.hubStarting)
            state.hubStatus = state.hubHasConnected ? 'Reconnecting' : 'Connecting';
        else if (!window.signalR)
            state.hubStatus = 'Disconnected';

        const signalr = $('signalr-state');

        if (signalr) {
            signalr.textContent = state.hubStatus;
            signalr.setAttribute(
                'aria-label',
                `Dashboard SignalR status: ${state.hubStatus}`
            );

            for (const status of [
                'connected',
                'connecting',
                'reconnecting',
                'disconnected'
            ]) {
                signalr.classList.toggle(
                    `is-${status}`,
                    state.hubStatus.toLowerCase() === status
                );
            }
        }

        connectionRows(state.connectionCheck);
    }

    async function startHub() {
        if (!window.signalR) {
            state.hubStatus = 'Disconnected';

            const now = Date.now();

            if (now - state.lastSignalRStartErrorLogAt >= 30000) {
                console.error(
                    '[SolarGuard] SignalR client library is unavailable; expected /js/vendor/signalr.min.js'
                );

                state.lastSignalRStartErrorLogAt = now;
            }

            updateDashboardConnectionUi();
            return false;
        }

        if (state.hubStarting) return false;

        try {
            if (!state.hub) {
                state.hub = new signalR.HubConnectionBuilder()
                    .withUrl('/hubs/devices')
                    .withAutomaticReconnect()
                    .build();

                state.hub.on('TelemetryUpdated', telemetry => {
                    const now = Date.now();

                    if (now - state.lastSignalRTelemetryLogAt >= 30000) {
                        console.info('[SolarGuard] SignalR telemetry event received', {
                            deviceId: telemetry?.deviceId,
                            recordedAt: telemetry?.recordedAt,
                            batteryVoltage: telemetry?.batteryVoltage,
                            solarVoltage: telemetry?.solarVoltage,
                            batteryVoltageValid: telemetry?.batteryVoltageValid,
                            solarVoltageValid: telemetry?.solarVoltageValid,
                            solarAvailable: telemetry?.solarAvailable,
                            masterLightEnabled: telemetry?.masterLightEnabled,
                            lightEnabled: telemetry?.lightEnabled
                        });

                        state.lastSignalRTelemetryLogAt = now;
                    }

                    if (state.monitoringEnabled)
                        refreshAll();
                });

                for (const event of ['AvailabilityChanged', 'EventReceived']) {
                    state.hub.on(event, () => {
                        if (state.monitoringEnabled)
                            refreshAll();
                    });
                }

                /*
                 * The acknowledgement can arrive in any open browser.
                 * Refreshing the backend active-command record synchronizes
                 * the state even if that browser did not submit the command.
                 */
                state.hub.on('CommandAcknowledged', () => {
                    if (state.monitoringEnabled) {
                        void syncActiveLightCommand();
                        void refreshAll();
                    }
                });

                state.hub.onreconnecting(error => {
                    state.hubStatus = 'Reconnecting';

                    console.warn(
                        '[SolarGuard] SignalR reconnecting:',
                        error || 'connection interrupted'
                    );

                    updateDashboardConnectionUi();
                });

                state.hub.onreconnected(connectionId => {
                    state.hubHasConnected = true;
                    state.hubStatus = 'Connected';

                    console.info('[SolarGuard] SignalR reconnected:', connectionId);

                    updateDashboardConnectionUi();

                    if (state.monitoringEnabled)
                        refreshAll();
                });

                state.hub.onclose(error => {
                    state.hubStatus = 'Disconnected';

                    console.warn(
                        '[SolarGuard] SignalR connection closed:',
                        error || 'no error details'
                    );

                    updateDashboardConnectionUi();
                });
            }

            if (state.hub.state === 'Connected') {
                state.hubStatus = 'Connected';
                updateDashboardConnectionUi();
                return true;
            }

            if (state.hub.state !== 'Disconnected') {
                updateDashboardConnectionUi();
                return false;
            }

            state.hubStarting = true;
            state.signalRStartAttempts++;
            state.hubStatus = state.hubHasConnected ? 'Reconnecting' : 'Connecting';

            updateDashboardConnectionUi();

            await state.hub.start();

            state.hubHasConnected = true;
            state.hubStatus = 'Connected';

            console.info('[SolarGuard] SignalR connected to /hubs/devices');

            // Immediately synchronize active commands after connecting.
            void syncActiveLightCommand();

            return true;
        } catch (error) {
            state.hubStatus = 'Disconnected';

            const now = Date.now();

            if (now - state.lastSignalRStartErrorLogAt >= 30000) {
                console.error(
                    '[SolarGuard] SignalR start attempt failed; retrying while disconnected:',
                    {
                        attempt: state.signalRStartAttempts,
                        url: '/hubs/devices',
                        error
                    }
                );

                state.lastSignalRStartErrorLogAt = now;
            }

            return false;
        } finally {
            state.hubStarting = false;
            updateDashboardConnectionUi();
        }
    }

    document.addEventListener('DOMContentLoaded', async () => {
        setDefaultRanges();
        attachEvents();
        updateDashboardConnectionUi();

        // A slow REST request should not delay browser-to-SignalR setup.
        void startHub();
        void refreshAll();

        state.refreshTimer = window.setInterval(() => {
            void refreshAll();
        }, 10000);

        /*
         * Check the shared active lighting command every 2 seconds.
         * This keeps separate browsers synchronized even if no SignalR
         * acknowledgement event reaches one of them.
         */
        state.lightCommandSyncTimer = window.setInterval(() => {
            if (state.deviceId)
                void syncActiveLightCommand();
        }, 2000);

        // AutomaticReconnect covers drops after a successful connection.
        // Retry initial start failures only while the hub is actually stopped.
        state.hubRetryTimer = window.setInterval(() => {
            if (!state.hub || state.hub.state === 'Disconnected')
                void startHub();
        }, 10000);
    });
})();