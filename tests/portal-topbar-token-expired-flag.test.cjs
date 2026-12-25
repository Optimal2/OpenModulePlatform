// Run with: node --test tests/portal-topbar-token-expired-flag.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname,
    '../OpenModulePlatform.Web.Shared/wwwroot/js/portal-topbar.js'), 'utf8');

const historyState = { synthetic: true };

// Loads the script into an already parsed page and returns the replaceState calls it made.
function replacedAddresses(address) {
    const calls = [];
    vm.runInNewContext(source, {
        URL,
        window: {
            location: new URL(address),
            history: { state: historyState, replaceState: (...args) => calls.push(args) }
        },
        document: { readyState: 'complete', querySelectorAll: () => [] }
    });
    return calls;
}

test('the flag is dropped and the other parameters, the fragment and the state are kept', () => {
    const calls = replacedAddresses('https://portal.example/app?a=1&ompTokenExpired=1&b=2#x');
    assert.equal(calls.length, 1);
    const [state, title, url] = calls[0];
    assert.equal(state, historyState);
    assert.equal(title, '');
    assert.equal(url, 'https://portal.example/app?a=1&b=2#x');
});

test('an address without the flag is left alone', () => {
    for (const address of [
        'https://portal.example/app', 'https://portal.example/app?a=1&b=2#x',
        'https://portal.example/app?ompTokenExpiredOther=1'
    ]) {
        assert.equal(replacedAddresses(address).length, 0, address);
    }
});

test('no query remains when the flag was the only parameter', () => {
    const calls = replacedAddresses('https://portal.example/app?ompTokenExpired=1');
    assert.equal(calls.length, 1);
    assert.equal(calls[0][2], 'https://portal.example/app');
});
