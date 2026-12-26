// Run with: node --test tests/portal-dashboard-webamp-skin.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const SKIN = '/lib/webamp/skins/winomp.wsz';

class Element {
    constructor(dataset = {}, parts = {}) {
        this.dataset = dataset;
        this.parts = parts;
        this.hidden = true;
        this.classes = new Set();
        this.classList = { add: value => this.classes.add(value), remove: value => this.classes.delete(value) };
        this.style = { setProperty() {} };
    }
    querySelector(selector) { return this.parts[selector] || null; }
    querySelectorAll() { return []; }
    closest() { return this.widget || null; }
}

// Stands in for the vendored bundle: webamp 2.3.1 marks the skin as loaded and then reports a
// failure with a blocking alert(), one text for a refused download and one for a body cut short.
function fixture({ failure = '', other = '' } = {}) {
    const alerts = [];
    const state = { disposed: 0 };
    const window = {
        location: { href: 'http://fixture.invalid/' }, addEventListener() {}, setTimeout: () => 0, clearTimeout() {},
        alert: message => alerts.push(message)
    };
    window.Webamp = class {
        async renderInto() {
            await null; // the download
            for (const message of [failure, other]) if (message) window.alert(message);
        }
        async skinIsLoaded() {}
        dispose() { state.disposed++; }
    };
    const context = {
        URL, window, console, setTimeout: () => 0,
        document: { readyState: 'loading', baseURI: 'http://fixture.invalid/', body: {}, addEventListener() {}, querySelectorAll: () => [] },
        fetch: async () => ({ ok: false })
    };
    const source = fs.readFileSync(path.join(__dirname, '../OpenModulePlatform.Portal/wwwroot/js/portal-dashboard.js'), 'utf8');
    vm.runInNewContext(source.replace(/\}\)\(\);\s*$/, `
        window.testApi = { initDashboardWebampPlayer };
    })();`), context);
    const mount = new Element();
    const player = new Element(
        { webampSrc: '/lib/webamp/webamp.bundle.min.js', webampSkins: JSON.stringify([{ url: SKIN, name: 'WINOMP' }]) },
        { '[data-music-webamp]': mount });
    player.widget = new Element();
    return { alerts, state, window, mount, player, start: () => window.testApi.initDashboardWebampPlayer(player) };
}

for (const failure of [`Failed to download skin from ${SKIN}`, 'Failed to parse skin']) {
    test(`"${failure}" while loading shows no dialog and falls back to the classic player`, async () => {
        const d = fixture({ failure });
        for (let attempt = 1; attempt <= 2; attempt++) {
            assert.equal(await d.start(), false);
            assert.deepEqual(d.alerts, [], 'a dialog would block the page change that cut the skin off');
            assert.equal(d.state.disposed, attempt);
            assert.equal(d.mount.hidden, true);
            assert.equal(d.player.classes.size, 0);
            assert.equal(d.player.widget.classes.size, 0);
        }
        // A skin chosen later from webamp's own menu still reports its failure.
        d.window.alert(failure);
        assert.deepEqual(d.alerts, [failure]);
    });
}

test('a loaded skin keeps webamp, and other dialogs are shown while it loads', async () => {
    const d = fixture({ other: 'Something else' });
    assert.equal(await d.start(), true);
    assert.equal(d.state.disposed, 0);
    assert.equal(d.mount.hidden, false);
    assert.deepEqual(d.alerts, ['Something else']);
});
