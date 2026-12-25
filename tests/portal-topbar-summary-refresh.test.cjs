// Run with: node --test tests/portal-topbar-summary-refresh.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname,
    '../OpenModulePlatform.Web.Shared/wwwroot/js/portal-topbar.js'), 'utf8');
const settle = () => new Promise(resolve => setImmediate(resolve));

function topbarPage(mode) {
    const timers = new Map();
    const requests = [];
    let nextTimer = 1;
    const window = {
        setTimeout(callback, ms) {
            timers.set(nextTimer, { callback, ms });
            return nextTimer++;
        },
        clearTimeout(id) { timers.delete(id); }
    };
    vm.runInNewContext(
        source.replace(/\}\)\(\);\s*$/, '    window.testApi = { topbarPollingState, scheduleTopbarSummaryRefresh, '
            + 'runTopbarSummaryRefresh, runTopbarSummaryRefreshForRoot };\n})();'),
        {
            window,
            document: { readyState: 'loading', visibilityState: 'visible', addEventListener() {} },
            fetch: () => new Promise((resolve, reject) => requests.push({
                succeed: () => resolve({
                    status: 200,
                    ok: true,
                    url: '',
                    redirected: false,
                    headers: { get: () => 'application/json' },
                    json: async () => ({})
                }),
                fail: () => reject(new Error('synthetic failure'))
            }))
        });

    const attributes = { 'data-notification-update-mode': mode, 'data-notification-poll-interval': '60' };
    const root = { getAttribute: name => attributes[name] ?? null };
    window.testApi.topbarPollingState.root = root;
    return {
        api: window.testApi,
        root,
        requests,
        delays: () => [...timers.values()].map(timer => timer.ms),
        runTimers() {
            const due = [...timers.values()];
            timers.clear();
            due.forEach(timer => timer.callback());
        }
    };
}

for (const outcome of ['succeed', 'fail']) {
    test(`a poll tick during a manual refresh runs afterwards and polling goes on (${outcome})`, async () => {
        const page = topbarPage('poll');
        page.api.runTopbarSummaryRefreshForRoot(page.root);
        page.api.scheduleTopbarSummaryRefresh(0, false);
        page.runTimers();
        assert.equal(page.requests.length, 1, 'only one fetch may be in flight');
        assert.deepEqual(page.delays(), []);

        page.requests[0][outcome]();
        await settle();
        assert.deepEqual(page.delays(), [0]);

        page.runTimers();
        assert.equal(page.requests.length, 2);
        page.requests[1].succeed();
        await settle();
        assert.deepEqual(page.delays(), [60000]);
    });
}

test('several requests during one fetch cause one further fetch', async () => {
    const page = topbarPage('poll');
    page.api.runTopbarSummaryRefresh(false);
    page.api.runTopbarSummaryRefreshForRoot(page.root);
    page.api.runTopbarSummaryRefresh(false);
    page.api.runTopbarSummaryRefresh(true);

    page.requests[0].succeed();
    await settle();
    assert.deepEqual(page.delays(), [0]);
    page.runTimers();
    assert.equal(page.requests.length, 2);

    page.requests[1].succeed();
    await settle();
    assert.deepEqual(page.delays(), [60000]);
});

test('a push-triggered refresh during a fetch is kept although push mode does not poll', async () => {
    const page = topbarPage('push');
    page.api.runTopbarSummaryRefreshForRoot(page.root);
    page.api.runTopbarSummaryRefresh(true);

    page.requests[0].succeed();
    await settle();
    page.runTimers();
    assert.equal(page.requests.length, 2);

    page.requests[1].succeed();
    await settle();
    assert.deepEqual(page.delays(), []);
});
