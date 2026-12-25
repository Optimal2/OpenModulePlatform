// Run with: node --test tests/context-guard-heartbeat.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname,
    '../OpenModulePlatform.Web.ContextGuardModule/wwwroot/js/context-guard.js'), 'utf8');
const settle = () => new Promise(resolve => setImmediate(resolve));

function guardPage(fetch, { delivery = 'embed', intervalMs = '5000' } = {}) {
    const timers = [];
    const requestTimeouts = [];
    const root = {
        dataset: {
            delivery,
            heartbeatUrl: '/guard/context/synthetic/heartbeat',
            heartbeatIntervalMs: intervalMs,
            heartbeatFailureLimit: '3',
            antiforgeryToken: 'synthetic-token',
            contextId: 'synthetic',
            supersededMessage: 'superseded',
            endedMessage: 'ended'
        }
    };
    const frame = { src: 'https://target.example/', removed: false, remove() { this.removed = true; } };
    const status = { textContent: '', dataset: {} };
    const elements = {
        'context-guard': root,
        'context-delivery': { submit() {}, remove() {} },
        'context-target': frame,
        'context-status': status
    };
    vm.runInNewContext(source, {
        window: {
            location: { search: '', pathname: '/guard/show', hash: '' },
            setTimeout(callback, ms) { timers.push({ callback, ms }); return timers.length; },
            clearTimeout() {},
            close() {}
        },
        document: { getElementById: id => elements[id] ?? null },
        AbortSignal: {
            timeout(ms) {
                const controller = new AbortController();
                requestTimeouts.push({ ms, expire: () => controller.abort(new Error('timeout')) });
                return controller.signal;
            }
        },
        fetch
    });
    return { timers, requestTimeouts, frame, status };
}

const unanswered = (_url, options) => new Promise((_resolve, reject) => {
    options.signal?.addEventListener('abort', () => reject(options.signal.reason));
});

test('unanswered heartbeats count as failures and blank the target at the limit', async () => {
    const page = guardPage(unanswered);
    for (let attempt = 1; attempt <= 3; attempt += 1) {
        const timer = page.timers.shift();
        assert.ok(timer, `heartbeat ${attempt} must be scheduled`);
        timer.callback();
        await settle();
        assert.equal(page.frame.removed, false);
        page.requestTimeouts.shift()?.expire();
        await settle();
    }
    assert.equal(page.frame.src, 'about:blank');
    assert.equal(page.frame.removed, true);
    assert.equal(page.status.dataset.outcome, 'ended');
    assert.equal(page.timers.length, 0);
});

test('the request timeout follows the interval but leaves a short interval room to answer', async () => {
    for (const [intervalMs, expected] of [['20000', 20000], ['1000', 5000]]) {
        const page = guardPage(unanswered, { intervalMs });
        page.timers.shift().callback();
        await settle();
        assert.equal(page.requestTimeouts[0]?.ms, expected);
    }
});

test('an answered heartbeat keeps the target and schedules the next one', async () => {
    const page = guardPage(async () => ({ ok: true, json: async () => ({ state: 'current' }) }));
    page.timers.shift().callback();
    await settle();
    assert.equal(page.frame.removed, false);
    assert.equal(page.timers.length, 1);
    assert.equal(page.timers[0].ms, 5000);
});

test('the delivery mode is matched without regard to casing', () => {
    assert.equal(guardPage(unanswered, { delivery: 'Embed' }).timers.length, 1);
    assert.equal(guardPage(unanswered, { delivery: 'Redirect' }).timers.length, 0);
});
