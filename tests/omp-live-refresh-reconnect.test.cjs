// Run with: node --test tests/omp-live-refresh-reconnect.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname,
    '../OpenModulePlatform.Web.Shared/wwwroot/js/omp-live-refresh.js'), 'utf8');

function livePage({ connected }) {
    const timers = new Map();
    const listeners = new Map();
    let nextTimer = 1;
    const window = {
        ompPushChannel: { connected },
        setTimeout(callback, ms) {
            timers.set(nextTimer, { callback, ms });
            return nextTimer++;
        },
        clearTimeout(id) { timers.delete(id); },
        addEventListener(name, listener) { listeners.set(name, listener); }
    };
    vm.runInNewContext(source, {
        window,
        document: { visibilityState: 'visible', querySelector: () => null, addEventListener() {} }
    });

    return {
        subscribe: options => window.ompLiveRefresh.subscribe({ module: 'synthetic', ...options }),
        setConnected(value) {
            window.ompPushChannel = { connected: value };
            listeners.get('omp:push-channel-state')({ detail: { connected: value } });
        },
        push(payload) {
            listeners.get('omp:push-event')({ detail: { category: 'module.state-changed', payload } });
        },
        runTimers() {
            const due = [...timers.values()];
            timers.clear();
            due.forEach(timer => timer.callback());
        }
    };
}

for (const fallback of [{ intervalMs: 60000 }, null]) {
    test(`a returning channel refreshes once ${fallback ? 'with' : 'without'} fallback polling`, () => {
        const page = livePage({ connected: true });
        const refreshes = [];
        page.subscribe({ fallback, onRefresh: info => refreshes.push(info.source) });

        page.setConnected(false);
        page.setConnected(true);
        page.runTimers();
        page.runTimers();

        assert.deepEqual(refreshes, ['fallback']);
    });
}

test('a channel that is live from the start causes no refresh', () => {
    const page = livePage({ connected: true });
    const refreshes = [];
    page.subscribe({ fallback: { intervalMs: 60000 }, onRefresh: info => refreshes.push(info.source) });

    page.setConnected(true);
    page.runTimers();

    assert.deepEqual(refreshes, []);
});

test('a pending push refresh is kept and not doubled when the channel returns', () => {
    const page = livePage({ connected: false });
    const refreshes = [];
    page.subscribe({ onRefresh: info => refreshes.push(info) });

    page.push({ module: 'synthetic', value: 7 });
    page.setConnected(true);
    page.runTimers();
    page.runTimers();

    assert.equal(refreshes.length, 1);
    assert.equal(refreshes[0].source, 'push');
    assert.equal(refreshes[0].detail.payload.value, 7);
});

test('an ended subscription is not refreshed when the channel returns', () => {
    const page = livePage({ connected: false });
    const refreshes = [];
    const handle = page.subscribe({
        onRefresh: info => refreshes.push(info.source),
        onStateChange: state => { if (state.live) handle.unsubscribe(); }
    });

    page.setConnected(true);
    page.runTimers();

    assert.deepEqual(refreshes, []);
});
