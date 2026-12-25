// Run with: node --test tests/portal-topbar-favorite-href.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname,
    '../OpenModulePlatform.Web.Shared/wwwroot/js/portal-topbar.js'), 'utf8');

function renderedFavoriteHref(href) {
    const window = {};
    vm.runInNewContext(
        source.replace(/\}\)\(\);\s*$/, '    window.testApi = { updateFavoritesMenu };\n})();'),
        {
            window,
            URL,
            document: {
                readyState: 'loading',
                baseURI: 'https://portal.example/portal/',
                addEventListener() {},
                createElement: () => ({}),
                createTextNode: () => ({})
            }
        });

    const link = { href: '', replaceChildren() {}, appendChild() {} };
    const attributes = { 'data-favorite-entry-key': 'synthetic', 'data-favorite-app-instance-id': '' };
    const row = { getAttribute: name => attributes[name] ?? null, querySelector: () => link };
    const list = { querySelectorAll: () => [row] };
    const root = {
        querySelector: selector => selector === '[data-portal-topbar-favorites-list]' ? list : null,
        querySelectorAll: selector => selector === '[data-portal-topbar-favorite-row]' ? [row] : []
    };
    window.testApi.updateFavoritesMenu(root, {
        entryKey: 'synthetic', isFavorite: true, href, entryTitle: 'Synthetic'
    });
    return link.href;
}

test('a new favorite links to the http or https address the server sent', () => {
    for (const href of [
        'https://portal.example/app', 'http://other.example/app?x=1', '/app', 'app/page', '//other.example/app'
    ]) {
        assert.equal(renderedFavoriteHref(href), href);
    }
});

test('a favorite address with another scheme or no address links nowhere', () => {
    for (const href of [
        'javascript:void(0)', ' JavaScript:void(0)', 'java\nscript:void(0)', 'data:text/html,x', '', '   ', 7, null
    ]) {
        assert.equal(renderedFavoriteHref(href), '#', JSON.stringify(href));
    }
});
