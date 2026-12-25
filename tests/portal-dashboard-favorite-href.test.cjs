// Run with: node --test tests/portal-dashboard-favorite-href.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname,
    '../OpenModulePlatform.Portal/wwwroot/js/portal-dashboard.js'), 'utf8');

function createElement(tag) {
    return {
        tag,
        dataset: {},
        children: [],
        setAttribute() {},
        appendChild(child) { this.children.push(child); },
        querySelectorAll: () => []
    };
}

const window = { addEventListener() {} };
// Expose the production closure only in this VM; no test API ships to the browser.
vm.runInNewContext(
    source.replace(/\}\)\(\);\s*$/, '    window.testApi = { createEntryRowFromFavoritePayload };\n})();'),
    {
        window,
        URL,
        document: {
            readyState: 'loading',
            baseURI: 'https://portal.example/portal/',
            addEventListener() {},
            createElement
        }
    });

function createdRowHref(href) {
    const row = window.testApi.createEntryRowFromFavoritePayload({ dataset: {} }, {
        entryKey: 'synthetic', isFavorite: true, href, entryTitle: 'Synthetic'
    });
    return row.children.find(child => child.tag === 'a').href;
}

test('a favorite row links to the http or https address in the payload', () => {
    for (const href of ['/app', 'http://other.example/app?x=1', 'https://portal.example/app']) {
        assert.equal(createdRowHref(href), href);
    }
});

test('a favorite row with another scheme or no address links nowhere', () => {
    for (const href of [
        'javascript:void(0)', ' JavaScript:void(0)', 'java\nscript:void(0)', 'data:text/html,x', '', '   ', 7, null
    ]) {
        assert.equal(createdRowHref(href), '#', JSON.stringify(href));
    }
});
