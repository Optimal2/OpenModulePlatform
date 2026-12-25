// Run with: node --test tests/portal-dashboard-restore-bindings.test.cjs
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

// A small DOM fixture: deep clones copy attributes and children, never listeners.
class Element {
    constructor(dataset = {}, children = []) {
        this.dataset = { ...dataset };
        this.children = children;
        this.style = {};
    }
    matches(selector) {
        const match = /^\[data-([a-z-]+)\]$/.exec(selector);
        return !!match && match[1].replace(/-([a-z])/g, (_, letter) => letter.toUpperCase()) in this.dataset;
    }
    querySelectorAll(selector) {
        return this.children.flatMap(child => [
            ...(child.matches(selector) ? [child] : []), ...child.querySelectorAll(selector)
        ]);
    }
    cloneNode() { return new Element(this.dataset, this.children.map(child => child.cloneNode())); }
}

const controls = [
    ['dashboardEntryFilter', 'dashboardEntryFilterBound'],
    ['blankWidget', 'blankWidgetRuntimeBound'],
    ['blankWidgetAdmin', 'blankWidgetAdminBound'],
    ['widgetEntryFilterControl', 'dashboardWidgetSettingsBound'],
    ['widgetPresetZoomControl', 'dashboardWidgetSettingsBound'],
    ['blankWidgetStyleControl', 'dashboardWidgetSettingsBound']
];

test('a snapshot keeps no bound marker, so every restored control is bound again', () => {
    const widget = new Element(
        { dashboardWidget: '' },
        controls.map(([control, marker]) => new Element({ [control]: '', [marker]: 'true' })));
    const canvas = new Element({}, [widget]);
    const context = {
        window: { addEventListener() {} },
        document: { readyState: 'loading', addEventListener() {} }
    };
    const source = fs.readFileSync(path.join(__dirname, '../OpenModulePlatform.Portal/wwwroot/js/portal-dashboard.js'), 'utf8');
    vm.runInNewContext(source.replace(/\}\)\(\);\s*$/, `
        window.testApi = { captureDashboardSnapshot };
    })();`), context);

    const [clone] = context.window.testApi.captureDashboardSnapshot(canvas, {}).widgets;
    controls.forEach(([control, marker], index) => {
        assert.equal(marker in clone.children[index].dataset, false, control);
        assert.equal(widget.children[index].dataset[marker], 'true', `${control} on the page keeps its marker`);
    });
});
