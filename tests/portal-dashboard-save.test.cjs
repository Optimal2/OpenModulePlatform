// Run with: node --test tests/portal-dashboard-save.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const settle = () => new Promise(resolve => setImmediate(resolve));

// Every POST stays pending until the test answers it. No network, browser
// profile, server or production test exports are used.
function dashboard(widgetId = -1) {
    const requests = [];
    const storage = new Map();
    const saveButton = { disabled: false, setAttribute() {} };
    const root = {
        dataset: { saveUrl: '/dashboard/save', removeUrl: '/dashboard/remove', dashboardDraftKey: 'test', canEdit: 'true' },
        classList: { toggle() {} },
        querySelector: selector => selector === '[data-dashboard-save]' ? saveButton : null
    };
    const createWidget = (dataset, style) => ({
        dataset: { ...dataset },
        style: { ...style },
        offsetWidth: 320,
        offsetHeight: 160,
        closest: () => root,
        querySelector: () => null,
        cloneNode() { return createWidget(this.dataset, this.style); }
    });
    const canvas = {
        widgets: [createWidget({ userActiveWidgetId: String(widgetId), widgetId: '7' }, { top: '0px', left: '0px', zIndex: '1' })],
        querySelectorAll: () => canvas.widgets.slice(),
        querySelector: selector => canvas.widgets.find(widget => selector.includes(`="${widget.dataset.userActiveWidgetId}"`)) || null
    };
    const state = {
        alignToGrid: false, expandedCanvas: false, savedSnapshot: null, savedSignature: 'before the change', savePromise: null,
        addedWidgetIds: new Set(widgetId <= 0 ? [widgetId] : []), pendingRemovedWidgetIds: new Set(),
        draftWriteTimer: 0, draftWriteSequence: 0
    };
    const context = {
        FormData,
        window: {
            CSS: { escape: value => value }, addEventListener() {}, clearTimeout() {},
            localStorage: {
                getItem: key => storage.get(key) ?? null,
                setItem: (key, value) => storage.set(key, value),
                removeItem: key => storage.delete(key)
            }
        },
        document: { readyState: 'loading', addEventListener() {} },
        fetch: (url, options) => new Promise((resolve, reject) => {
            requests.push({
                url,
                field: name => options.body.get(name),
                respond: payload => resolve({
                    ok: true, status: 200, url, redirected: false,
                    headers: { get: () => 'application/json' }, json: async () => payload
                }),
                fail: () => reject(new Error('offline'))
            });
        })
    };
    const source = fs.readFileSync(path.join(__dirname, '../OpenModulePlatform.Portal/wwwroot/js/portal-dashboard.js'), 'utf8');
    vm.runInNewContext(source.replace(/\}\)\(\);\s*$/, `
        // The widgets here have no controls, so there are no markers to clear.
        clearDashboardBindingMarkers = () => {};
        window.testApi = { saveDashboardChanges, updateDashboardDirtyState };
    })();`), context);
    const api = context.window.testApi;
    return {
        requests, canvas, state, saveButton,
        draft: () => storage.size === 0 ? null : JSON.parse([...storage.values()][0]),
        save: () => api.saveDashboardChanges(root, canvas, '', state),
        isDirty: () => api.updateDashboardDirtyState(root, canvas, state)
    };
}

const created = { addedWidgets: [{ temporaryUserActiveWidgetId: -1, userActiveWidgetId: 57 }] };

test('a second save during the first one does not create the new widget twice', async () => {
    const d = dashboard();
    const first = d.save();
    const second = d.save();
    await settle();
    assert.equal(d.requests.length, 1);
    assert.equal(d.saveButton.disabled, true);

    d.requests[0].respond(created);
    await Promise.all([first, second]);
    assert.equal(d.requests.length, 1);
    assert.equal(d.canvas.widgets[0].dataset.userActiveWidgetId, '57');
    assert.equal(d.state.savedSnapshot.widgets[0].dataset.userActiveWidgetId, '57');
    assert.equal(d.state.addedWidgetIds.size, 0);
    assert.equal(d.isDirty(), false);
});

test('a widget moved during the save is still unsaved and goes with the next one', async () => {
    const d = dashboard();
    const first = d.save();
    await settle();
    d.canvas.widgets[0].style.top = '64px';
    d.requests[0].respond(created);
    await first;
    assert.equal(d.isDirty(), true);
    assert.equal(d.saveButton.disabled, false);
    assert.equal(d.state.savedSnapshot.widgets[0].style.top, '0px');

    const second = d.save();
    await settle();
    const [posted] = JSON.parse(d.requests[1].field('widgetsJson'));
    assert.equal(posted.userActiveWidgetId, 57);
    assert.equal(posted.offsetTop, 64);
    d.requests[1].respond({ addedWidgets: [] });
    await second;
    assert.equal(d.isDirty(), false);
});

test('a new widget removed during the save that creates it is deleted by the next one', async () => {
    const d = dashboard();
    const first = d.save();
    await settle();
    d.canvas.widgets = [];
    d.requests[0].respond(created);
    await first;
    assert.equal(d.isDirty(), true);

    const second = d.save();
    await settle();
    d.requests[1].respond({ addedWidgets: [] });
    await settle();
    assert.equal(d.requests[2].url, '/dashboard/remove');
    assert.equal(d.requests[2].field('userActiveWidgetId'), '57');
    d.requests[2].respond({});
    await second;
    assert.equal(d.state.pendingRemovedWidgetIds.size, 0);
    assert.equal(d.isDirty(), false);
});

test('a widget removed while another removal is sent stays pending', async () => {
    const d = dashboard(12);
    d.state.pendingRemovedWidgetIds.add(11);
    const saving = d.save();
    await settle();
    d.requests[0].respond({ addedWidgets: [] });
    await settle();
    assert.equal(d.requests[1].field('userActiveWidgetId'), '11');
    d.canvas.widgets = [];
    d.state.pendingRemovedWidgetIds.add(12);
    d.requests[1].respond({});
    await saving;
    assert.deepEqual([...d.state.pendingRemovedWidgetIds], [12]);
    assert.equal(d.isDirty(), true);
});

test('a failed removal keeps the new widget under its real ID', async () => {
    const d = dashboard();
    d.state.pendingRemovedWidgetIds.add(11);
    const failed = assert.rejects(d.save());
    await settle();
    d.requests[0].respond(created);
    await settle();
    assert.equal(d.requests[1].url, '/dashboard/remove');
    d.requests[1].fail();
    await failed;
    assert.deepEqual(d.draft().widgets.map(widget => widget.userActiveWidgetId), [57]);
    assert.deepEqual(d.draft().pendingRemovedWidgetIds, [11]);
    assert.deepEqual([...d.state.addedWidgetIds], [57]);
    assert.equal(d.isDirty(), true);

    const retry = d.save();
    await settle();
    d.requests[2].respond({ addedWidgets: [] });
    await settle();
    d.requests[3].respond({});
    await retry;
    assert.equal(d.draft(), null);
    assert.equal(d.state.addedWidgetIds.size, 0);
    assert.equal(d.isDirty(), false);
});

test('a failed save enables Save again, and a save that waited for it is still sent', async () => {
    const d = dashboard();
    const failed = assert.rejects(d.save());
    const waiting = d.save();
    await settle();
    d.requests[0].fail();
    await failed;
    await settle();
    assert.equal(d.requests.length, 2);
    d.requests[1].respond(created);
    await waiting;
    assert.equal(d.state.savePromise, null);
    assert.equal(d.isDirty(), false);

    d.canvas.widgets[0].style.left = '32px';
    const last = assert.rejects(d.save());
    await settle();
    d.requests[2].fail();
    await last;
    assert.equal(d.state.savePromise, null);
    assert.equal(d.saveButton.disabled, false);
});
