// Run with: node --test tests/message-thread-page-visibility.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const refreshDelay = 350;

// Runs the page script against stub elements and manual timers. Every refresh
// answers with one message more than the page shows.
function thread(mode, visibilityState) {
    let timers = [];
    let nextTimerId = 1;
    let content;
    const requests = [];
    const sounds = [];
    const listeners = new Map();
    const listen = (name, handler) => listeners.set(name, [...(listeners.get(name) || []), handler]);
    const createContent = latestMessageId => ({
        dataset: { latestMessageId: String(latestMessageId) },
        replaceWith(next) { content = next; }
    });
    content = createContent(1);

    const scrollContainer = {
        dataset: {}, scrollTop: 0, scrollHeight: 400, clientHeight: 400,
        addEventListener() {}, querySelector: () => content, querySelectorAll: () => []
    };
    const form = {
        dataset: { conversationId: '7', refreshUrl: '/messages/7?handler=Messages' },
        addEventListener() {}, getAttribute: () => '', querySelector: () => null, querySelectorAll: () => []
    };
    const topbar = {
        getAttribute: name => ({
            'data-notification-update-mode': mode,
            'data-notification-poll-interval': '60',
            'data-topbar-polling-hidden-interval': '300'
        })[name] ?? null
    };
    const elements = {
        '[data-message-thread-scroll]': scrollContainer,
        '[data-message-thread-composer]': form,
        '[data-portal-topbar-root]': topbar
    };
    const document = {
        visibilityState,
        focused: false,
        hasFocus: () => document.focused,
        querySelector: selector => elements[selector] || null,
        addEventListener: listen,
        createElement: () => ({
            content: { querySelector: () => createContent(Number(content.dataset.latestMessageId) + 1) }
        })
    };
    const window = {
        location: { href: 'https://portal.example.invalid/messages/7' },
        addEventListener: listen,
        setTimeout: (callback, delay) => { timers.push({ id: nextTimerId, callback, delay }); return nextTimerId++; },
        clearTimeout: id => { timers = timers.filter(timer => timer.id !== id); },
        ompToastSound: { playMessage: value => sounds.push(value) }
    };
    const source = fs.readFileSync(path.join(__dirname, '../OpenModulePlatform.Portal/wwwroot/js/message-thread-page.js'), 'utf8');
    vm.runInNewContext(source, {
        window, document, URL,
        fetch: async url => { requests.push(String(url)); return { ok: true, status: 200, text: async () => '<div></div>' }; }
    });

    const fire = (name, event = {}) => (listeners.get(name) || []).forEach(handler => handler(event));
    return {
        requests, sounds, document,
        push: () => fire('omp:push-event', {
            detail: { category: 'topbar.message-state-changed', payload: { conversationId: 7 } }
        }),
        show() { document.visibilityState = 'visible'; fire('visibilitychange'); },
        focus() { document.focused = true; fire('focus'); },
        async runTimers(delay) {
            const due = timers.filter(timer => timer.delay === delay);
            timers = timers.filter(timer => timer.delay !== delay);
            due.forEach(timer => timer.callback());
            await new Promise(resolve => setImmediate(resolve));
            return due.length;
        }
    };
}

test('push: a hidden thread is not refreshed until it is shown, then once and silently', async () => {
    const page = thread('push', 'hidden');
    for (let message = 0; message < 2; message++) {
        page.push();
        assert.equal(await page.runTimers(refreshDelay), 1);
    }
    assert.equal(page.requests.length, 0);

    page.show(); // Shown without focus, for example beside the active window.
    await page.runTimers(refreshDelay);
    assert.equal(page.requests.length, 1);
    assert.equal(page.sounds.length, 0);

    page.show(); // Nothing was missed since.
    await page.runTimers(refreshDelay);
    assert.equal(page.requests.length, 1);
});

test('push: a visible thread is refreshed at once, with the sound', async () => {
    const page = thread('push', 'visible');
    page.push();
    await page.runTimers(refreshDelay);
    assert.equal(page.requests.length, 1);
    assert.equal(page.sounds.length, 1);
});

test('push: a visible thread without focus is not marked as read until it gets focus', async () => {
    const page = thread('push', 'visible');
    page.push();
    await page.runTimers(refreshDelay);
    page.focus();
    await page.runTimers(refreshDelay);

    assert.deepEqual(page.requests, [
        'https://portal.example.invalid/messages/7?handler=Messages&markRead=false',
        'https://portal.example.invalid/messages/7?handler=Messages'
    ]);
});

test('poll: the timer goes on while the thread is hidden but does not refresh it', async () => {
    const page = thread('poll', 'hidden');
    assert.equal(await page.runTimers(300000), 1);
    assert.equal(await page.runTimers(300000), 1);
    assert.equal(page.requests.length, 0);

    page.show();
    await page.runTimers(refreshDelay);
    assert.equal(page.requests.length, 1);
    assert.equal(await page.runTimers(60000), 1);
    assert.equal(page.requests.length, 2);
});
