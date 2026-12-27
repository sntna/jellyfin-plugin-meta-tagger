import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

const markup = readFileSync(new URL('../../Jellyfin.Plugin.MetaTagger/Configuration/configPage.html', import.meta.url), 'utf8');
const script = markup.match(/<script type="text\/javascript">([\s\S]*?)<\/script>/)[1];

// A DOM substitute for the page's browser seam. Tests use events and rendered
// controls; only Jellyfin requests are deferred, never application functions.
class Element {
    constructor(id = '', type = 'text') {
        this.id = id;
        this.type = type;
        this.value = '';
        this.disabled = false;
        this.checked = false;
        this.hidden = false;
        this.open = false;
        this.children = [];
        this.listeners = new Map();
        this.attributes = new Map();
        this.text = '';
    }
    set textContent(text) { this.text = String(text); this.children = []; }
    get textContent() { return this.text + this.children.map(child => child.textContent).join(''); }
    replaceChildren(...children) { this.text = ''; this.children = children; }
    appendChild(child) { this.children.push(child); }
    setAttribute(name, value) { this.attributes.set(name, value); }
    getAttribute(name) { return this.attributes.get(name); }
    focus() { this.onFocus?.(); }
    scrollIntoView() { this.scrolledIntoView = true; }
    closest(selector) {
        for (let element = this; element; element = element.parentElement) {
            if (element.tagName === selector.toUpperCase()) return element;
        }
        return null;
    }
    addEventListener(name, callback) {
        this.listeners.set(name, [...this.listeners.get(name) || [], callback]);
    }
    dispatch(name, properties = {}) {
        for (const callback of this.listeners.get(name) || []) {
            callback.call(this, { target: this, preventDefault() {}, ...properties });
        }
    }
}

function dashboard() {
    const elements = new Map();
    let attached = true;
    for (const match of markup.matchAll(/<([\w-]+)\b([^>]*\bid="([^"]+)"[^>]*)>/g)) {
        const element = new Element(match[3], match[2].match(/type="([^"]+)"/)?.[1] || match[1]);
        element.tagName = match[1].toUpperCase();
        element.disabled = /\bdisabled\b/.test(match[2]);
        element.hidden = /\bhidden\b/.test(match[2]);
        element.open = /\bopen\b/.test(match[2]);
        for (const attr of match[2].matchAll(/([\w-]+)="([^"]*)"/g)) element.setAttribute(attr[1], attr[2]);
        if (match[1] === 'select') {
            element.value = markup.slice(match.index).match(/<option value="([^"]*)"/)?.[1] || '';
        }
        elements.set('#' + element.id, element);
    }
    let focusedElement;
    for (const element of elements.values()) element.onFocus = () => { focusedElement = element; };
    const stack = [];
    const treeMarkup = markup.replace(/<(style|script)\b[\s\S]*?<\/\1>/g, '');
    for (const match of treeMarkup.matchAll(/<(\/?)([\w-]+)\b([^>]*)>/g)) {
        if (match[1]) { stack.pop(); continue; }
        const id = match[3].match(/\bid="([^"]+)"/)?.[1];
        const element = elements.get('#' + id) || new Element();
        element.tagName = match[2].toUpperCase();
        element.parentElement = stack.at(-1);
        if (!['input', 'img', 'meta', 'link', 'path', 'br', 'hr'].includes(match[2]) && !match[3].endsWith('/')) stack.push(element);
    }
    const configForm = markup.slice(markup.indexOf('id="MetaTaggerConfigForm"'), markup.indexOf('</form>'));
    const cleanupMarkup = markup.slice(markup.indexOf('id="CleanupControls"'), markup.indexOf('id="SaveBar"'));
    const inputsIn = text => [...elements.values()].filter(element =>
        ['input', 'select', 'button'].includes(element.type) || ['text', 'number', 'checkbox'].includes(element.type))
        .filter(element => text.includes('id="' + element.id + '"'));
    const requests = [];
    elements.get('#MetaTaggerConfigForm').reportValidity = () => {
        const invalid = inputsIn(configForm).filter(element => {
            if (element.disabled || element.type !== 'number' || element.value === '') return false;
            const value = Number(element.value);
            const min = Number(element.getAttribute('min') || 0);
            const step = Number(element.getAttribute('step') || 1);
            return !Number.isFinite(value) || value < min || (value - min) % step !== 0;
        });
        invalid.forEach(element => element.dispatch('invalid'));
        invalid[0]?.focus();
        return invalid.length === 0;
    };
    const timers = new Map();
    let nextTimer = 0;
    function request(kind, body, method) {
        return new Promise((resolve, reject) => requests.push({ kind, method, body: structuredClone(body), resolve, reject }));
    }
    vm.runInNewContext(script, {
        setTimeout(callback) { timers.set(++nextTimer, callback); return nextTimer; },
        clearTimeout(id) { timers.delete(id); },
        document: {
            get activeElement() { return focusedElement; },
            querySelector(selector) {
                if (!attached) return null;
                assert.ok(elements.has(selector), 'Unsupported selector ' + selector);
                return elements.get(selector);
            },
            querySelectorAll(selector) {
                if (selector.startsWith('#CleanupControls ')) return inputsIn(cleanupMarkup);
                if (selector.startsWith('#MetaTaggerConfigForm ')) return inputsIn(configForm);
                throw new Error('Unsupported selector ' + selector);
            },
            createElement() { const element = new Element(); element.onFocus = () => { focusedElement = element; }; return element; },
            createTextNode(text) { const node = new Element(); node.textContent = text; return node; }
        },
        ApiClient: {
            getUrl(path, params) { return path + (params ? "?" + new URLSearchParams(params) : ""); },
            getJSON(path) { return request(path); },
            ajax(options) {
                return request(options.url, options.data ? JSON.parse(options.data) : undefined, options.type).then(value =>
                    options.dataType === 'json' && value === undefined ? JSON.parse('') : value);
            },
            getPluginConfiguration() { return request('load-settings'); }
        },
        location: { reload() { elements.get('#ReloadSettingsButton').reloaded = true; } },
        Dashboard: { showLoadingMsg() {}, hideLoadingMsg() {}, processPluginConfigurationUpdateResult() {} },
        Option: function(text, value) { const option = new Element(); option.textContent = text; option.value = value; return option; }
    });
    elements.get('#MetaTaggerConfigPage').querySelectorAll = () => [];
    const flush = () => new Promise(resolve => setImmediate(resolve));
    return {
        async disclose(id, open = true) {
            this.element(id).open = open;
            await this.event(id, 'toggle');
        },
        async go(name) {
            assert.ok(['Activity', 'Items', 'Settings', 'Maintenance'].includes(name), 'Unknown dashboard section ' + name);
            await this.click('Tab' + name);
        },
        async activate(element) { element.focus(); element.dispatch("click"); await flush(); },
        focused() { return focusedElement; },
        detach() { attached = false; },
        async tick() { const callbacks = [...timers.values()]; timers.clear(); callbacks.forEach(fn => fn()); await flush(); },
        element(id) { return elements.get('#' + id); },
        async event(id, name, properties) { elements.get('#' + id).dispatch(name, properties); await flush(); },
        async click(id) {
            if (!elements.get('#' + id).disabled) { elements.get('#' + id).focus(); await this.event(id, 'click'); }
        },
        async edit(id, value) {
            const element = this.element(id);
            assert.equal(element.disabled, false, id + ' should be editable');
            if (element.type === 'checkbox') element.checked = value;
            else element.value = value;
            await this.event(id, 'input');
            await this.event('MetaTaggerConfigForm', 'input', { target: element });
        },
        request(kind) {
            const found = requests.find(request => (request.kind === kind || request.kind.startsWith(kind + "?")) && !request.done);
            assert.ok(found, 'Expected request ' + kind);
            found.done = true;
            return found;
        },
        async respond(kind, value) { this.request(kind).resolve(value); await flush(); },
        async fail(kind, error = new Error('Injected request failure')) { this.request(kind).reject(error); await flush(); },
        async acceptSave(server = {}) {
            const save = this.request('MetaTagger/Settings');
            save.resolve(storedSettings(save, server));
            await flush();
        },
        // Invalid settings: the endpoint answers 400 with the field errors and stores nothing.
        async rejectSave(errors) {
            const body = { ConfigurationRevision: null, Settings: null, Errors: errors };
            this.request('MetaTagger/Settings').reject({ status: 400, json: () => Promise.resolve(body) });
            await flush();
        },
        sent(kind) { return requests.filter(request => request.kind === kind || request.kind.startsWith(kind + "?")); },
        async open(configuration = {}) {
            await this.event('MetaTaggerConfigPage', 'pageshow');
            await this.respond('MetaTagger/RunHandles/Current', null);
            await this.respond('load-settings', {
                GeneratedTagPrefix: 'meta', ManualTagPrefix: 'manual', TagSeparator: ':',
                IsEnabled: true, ConfigurationRevision: 'revision', IncludeMovies: true, PreviewOnly: true, DefaultRunMode: 'Incremental', StaleTagMode: 'Keep', ...configuration
            });
        }
    };
}

// View fixtures start from the JSON examples that C# serializes from the server's view types
// (Jellyfin.Plugin.MetaTagger.Tests/ViewExampleTests.cs). Server-decided labels, tones and codes
// are written into each fixture as the server would send them; tests never derive them.
function viewExample(name) {
    return JSON.parse(readFileSync(new URL(`../../Jellyfin.Plugin.MetaTagger.Tests/ViewExamples/${name}.json`, import.meta.url), 'utf8'));
}
const examples = {
    run: viewExample('run-detail'), review: viewExample('review'), status: viewExample('run-status'), cleanup: viewExample('cleanup-preview')
};
// Objects merge; arrays, null and undefined replace.
function merge(base, overrides = {}) {
    const result = structuredClone(base);
    for (const [key, value] of Object.entries(overrides)) {
        const nested = value && typeof value === 'object' && !Array.isArray(value);
        const target = result[key];
        result[key] = nested && target && typeof target === 'object' && !Array.isArray(target) ? merge(target, value) : value;
    }
    return result;
}
function summaryView(overrides) { return merge(examples.run.Summary, overrides); }
function runItem(overrides) { return merge(examples.run.Items[0], overrides); }
// Later layers override earlier ones, so a shared base keeps its summary fields under a test's own.
function runView(...layers) { return layers.reduce((view, layer) => merge(view, layer), { ...examples.run, Items: [] }); }
function reviewView(overrides) { return merge(examples.review, overrides); }
// A finished run handle; runningStatus is one still in progress, without a summary.
function runStatus(overrides) { return merge(examples.status, overrides); }
function runningStatus(overrides) {
    const { ScopeLabel, Guidance, Summary, ...status } = examples.status;
    return merge({ ...status, State: 'Running', ItemsScanned: 0, WritesApplied: 0 }, overrides);
}
function cleanupView(overrides) { return merge(examples.cleanup, overrides); }
function previewChange(overrides) {
    return { ItemId: 'movie', ItemName: 'Movie', ItemType: 'Movie', AddedTags: [], RemovedTags: [], PreviewRemovedTags: [], ...overrides };
}
const noReview = { Status: 'None', Source: 'None', Tone: 'neutral', Changes: [] };

const preview = reviewView({
    Changes: [previewChange({ ItemName: 'Old preview', AddedTags: ['meta:genre:drama'] })]
});

test('the unsaved bar can stick to the viewport inside Jellyfin page chrome', () => {
    // Jellyfin clips [data-role="content"], which makes a sticky bar scroll with the content instead. The page must lift that clip.
    assert.match(markup, /#MetaTaggerConfigPage \[data-role="content"\]\s*\{[^}]*overflow:\s*visible/);
    assert.match(markup, /\.metadataTaggerSaveBar\s*\{[^}]*position:\s*sticky;[^}]*bottom:\s*0/);
});

test('every style selector names an element or class the page uses', () => {
    const style = markup.match(/<style>([\s\S]*?)<\/style>/)[1];
    const page = markup.replace(style, '');
    // Jellyfin's emby-* components render these classes at runtime.
    const hostClasses = ['checkboxIcon', 'checkboxOutline', 'inputLabelFocused', 'selectArrowContainer', 'selectLabelFocused'];
    const selectors = style.replace(/\/\*[\s\S]*?\*\//g, '').replace(/\{[^{}]*\}/g, '{}');
    const orphans = [...new Set([...selectors.matchAll(/([#.])([A-Za-z][\w-]*)/g)].map(match => match[0]))]
        .filter(selector => !hostClasses.includes(selector.slice(1)))
        .filter(selector => !new RegExp(`\\b${selector.slice(1)}\\b`).test(page));
    assert.deepEqual(orphans, []);
});

test('public docs name only labels the page shows', () => {
    const docs = ['README.md', 'docs/dashboard.md', 'docs/meta-tagger-plugin.md']
        .map(path => [path, readFileSync(new URL(`../../${path}`, import.meta.url), 'utf8')]);
    // The page also shows the labels the server sends: those from its one label formatter, and
    // outcomes the formatter passes through unchanged.
    const formatter = readFileSync(new URL('../../Jellyfin.Plugin.MetaTagger/MetaTaggerRunSummaryFormatter.cs', import.meta.url), 'utf8');
    const serverLabels = [...formatter.matchAll(/=> "([^"\n]+)"/g)].map(match => match[1]).concat(['Skipped: cooldown', 'Baseline unavailable']);
    const pageText = [markup.replace(/&amp;/g, '&'), ...serverLabels].join(' ').replace(/\s+/g, ' ');
    // Bold text that is not this page's: Jellyfin navigation, a task name, the supported server
    // version, Jellyfin's own metadata refresh options, and the docs' word for an unusable control.
    const jellyfinLabels = ['Dashboard → Plugins → Repositories', 'Apply metadata tag changes', '12.0.0',
        'Replace all metadata', 'Scan for new and updated files', 'Search for missing metadata', 'Identify', 'Disabled'];
    // Labels and navigation the four-tab redesign removed.
    const removed = ['Overview', 'Browse items', 'History', 'Try these settings', 'Try unsaved settings on an item', 'More sources',
        'Edit settings', 'Review removal', 'Recent runs', 'Refresh history', 'Tracking and legacy tag settings', 'workspace',
        'Back button', 'Escape', 'earlier installation temporarily', 'Apply changes across all libraries', 'Temporary maintenance'];
    for (const [path, text] of docs) {
        const prose = text.replace(/\s+/g, ' ');
        for (const [, label] of prose.matchAll(/\*\*([^*]+)\*\*/g)) {
            if (!jellyfinLabels.includes(label)) assert.ok(pageText.includes(label), `${path} names "${label}", which the page does not show`);
        }
        for (const label of removed) assert.equal(prose.includes(label), false, `${path} still mentions "${label}"`);
    }
});

test('settings item choices search automatically and show selection with source values', async () => {
    const page = await readyDashboard();
    await page.go('Settings');
    page.element('ExampleSearch').value = 'Apollo';
    await page.event('ExampleSearch', 'input');
    await page.tick();
    assert.ok(page.sent('MetaTagger/Items').length, 'typing should search without a search button');
    await page.respond('MetaTagger/Items', { totalCount: 31, items: [{ itemId: 'apollo', name: 'Apollo', itemType: 'Video', year: 1971 }] });
    assert.match(page.element('ExampleSearchFeedback').textContent, /1 of 31/);
    const choice = page.element('ExampleResults').children[0].children[0];
    assert.match(choice.textContent, /Apollo.*Video.*1971/);
    await page.activate(choice);
    await page.tick();
    assert.match(page.element('ExampleSelected').textContent, /Selected: Apollo/);
    assert.equal(choice.getAttribute('aria-pressed'), 'true');
    await page.respond('MetaTagger/Example', { generatedTags: ['meta:audio-language:eng'],
        sources: [{ source: 'audio-language', values: ['eng'], tag: 'meta:audio-language:eng' }] });
    assert.match(page.element('ExampleTags').textContent, /meta:audio-language:eng.*Audio languages: eng/);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});

test('editing settings keeps an earlier preview response out of the displayed results', async () => {
    const page = dashboard();
    await page.open();
    await page.edit('GeneratedTagPrefix', 'custom');
    await page.respond('MetaTagger/Preview', preview);
    assert.equal(page.element('PreviewChanges').children.length, 0);
    assert.match(page.element('PreviewFeedback').textContent, /Settings changed/);
});

const cleanupPreview = cleanupView({
    Token: 'approved-movie', Changes: [previewChange({ RemovedTags: ['meta:genre:drama'] })]
});

test('editing settings prevents a pending cleanup preview from restoring approval', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', preview);
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.edit('GeneratedTagPrefix', 'custom');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    assert.equal(page.element('CleanupChanges').children.length, 0);
    assert.equal(page.element('ConfirmCleanup').disabled, true);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    assert.match(page.element('CleanupFeedback').textContent, /Settings changed/);
});

test('settings edited during a save remain unsaved when the earlier save finishes', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', preview);
    await page.edit('GeneratedTagPrefix', 'saved-prefix');
    await page.event('MetaTaggerConfigForm', 'submit');
    const save = page.request('MetaTagger/Settings');
    assert.equal(save.body.Settings.GeneratedTagPrefix, 'saved-prefix');
    await page.edit('GeneratedTagPrefix', 'newer-prefix');
    save.resolve(storedSettings(save));
    await page.event('GeneratedTagPrefix', 'blur');
    assert.equal(page.element('GeneratedTagPrefix').value, 'newer-prefix');
    assert.match(page.element('SettingsFeedback').textContent, /unsaved/);
    assert.equal(page.element('PreviewCleanupButton').disabled, true);
    assert.equal(page.element('SaveSettingsButton').disabled, false);
});

// The plugin's settings endpoint accepting a save. It keeps its own next-run actions (`server`)
// unless the save requests a change, and answers with what it stored and the new revision.
function storedSettings(save, server = {}) {
    const ConfigurationRevision = server.ConfigurationRevision || 'saved-revision';
    const Settings = { ...save.body.Settings, ...server, ...save.body.NextRunActions, ConfigurationRevision };
    return { ConfigurationRevision, Settings, Errors: [] };
}

async function readyDashboard(configuration = {}) {
    const page = dashboard();
    await page.open(configuration);
    await page.respond('MetaTagger/Preview', preview);
    return page;
}

async function confirmCleanup(page) {
    page.element('ConfirmCleanup').checked = true;
    await page.event('ConfirmCleanup', 'change');
}

// Shared ordering only. Each view still supplies its public actions, response
// fixtures, and visible-state checks. Writes and run polling stay specialized.
async function exerciseObsoleteRead(view, { transition, outcome, arrival }) {
    const old = view.request();
    if (transition === 'replacement') await view.replace();
    else {
        await view.close();
        if (transition === 'reopen') await view.reopen();
    }
    let current;
    if (transition !== 'close') {
        current = view.request();
        view.assertLoading();
        if (arrival === 'results') {
            current.resolve(view.currentResponse);
            await view.flush();
            view.assertResults();
        }
    }
    if (outcome === 'success') old.resolve(view.obsoleteResponse);
    else old.reject(new Error('Obsolete read failure'));
    await view.flush();
    if (transition === 'close') {
        view.assertClosed();
        await view.reopen();
        current = view.request();
    } else if (arrival === 'results') {
        view.assertResults();
        view.assertWrites();
        return;
    }
    view.assertLoading();
    current.reject(new Error('Current read failure'));
    await view.flush();
    await view.assertFailure();
    await view.retry();
    const retry = view.request();
    assert.equal(retry.kind, current.kind, 'retry should read the same current target');
    view.assertLoading();
    retry.resolve(view.currentResponse);
    await view.flush();
    view.assertResults();
    view.assertWrites();
}

function assertNoReadWrites(page) {
    for (const kind of ['MetaTagger/Settings', 'MetaTagger/Cleanup/Apply', 'MetaTagger/RunHandles/Items/movie/Apply', 'MetaTagger/RunHandles/Apply']) {
        assert.equal(page.sent(kind).length, 0, kind + ' should not be sent by a read retry');
    }
    assert.equal(page.element('ConfirmCleanup').checked, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
}

test('a fresh cleanup requires confirmation and consumes approval before sending one apply', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    assert.equal(page.element('PreviewCleanupButton').disabled, true);
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    assert.equal(page.element('CleanupChanges').children.length, 1);
    assert.equal(page.element('ConfirmCleanup').disabled, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    await confirmCleanup(page);
    await page.click('ApplyCleanupButton');
    await page.click('ApplyCleanupButton');
    assert.equal(page.sent('MetaTagger/Cleanup/Apply').length, 1);
    assert.deepEqual(page.sent('MetaTagger/Cleanup/Apply')[0].body, { token: 'approved-movie' });
    assert.equal(page.element('ConfirmCleanup').checked, false);
    await page.respond('MetaTagger/Cleanup/Apply', summaryView({ Invocation: 'ExplicitOptions', RunMode: 'ClearGeneratedTags', PreviewOnly: false, WritesApplied: 1 }));
    assert.match(page.element('CleanupFeedback').textContent, /Items updated: 1/);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
});

test('a removal preview during another run says to wait and offers no confirmation', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupView({ Token: null, Changes: [],
        Summary: { Outcome: 'Run in progress', OutcomeLabel: 'Run in progress', Tone: 'warning', PreviewOnly: true } }));
    assert.match(page.element('CleanupFeedback').textContent, /Another tag run is in progress\. No tags were changed\. Preview tag removal again after it finishes\./);
    assert.equal(page.element('CleanupFeedback').getAttribute('data-feedback-tone'), 'warning');
    assert.equal(page.element('ConfirmCleanup').disabled, true);
    assert.equal(page.element('PreviewCleanupButton').disabled, false);
});

test('a removal during another run reports that no tags were removed', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    await confirmCleanup(page);
    await page.click('ApplyCleanupButton');
    await page.respond('MetaTagger/Cleanup/Apply', summaryView({ Outcome: 'Run in progress', OutcomeLabel: 'Run in progress', Tone: 'warning', WritesApplied: 0, PreviewOnly: false }));
    assert.match(page.element('CleanupFeedback').textContent, /Another tag run is in progress\. No tags were removed\. Preview tag removal again after it finishes\./);
    assert.equal(page.element('CleanupFeedback').getAttribute('data-feedback-tone'), 'warning');
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    assert.equal(page.element('PreviewCleanupButton').disabled, false);
});

test('an item check during another run explains the wait and keeps Apply available', async () => {
    const page = await readyDashboard();
    const article = page.element('PreviewChanges').children[0];
    await page.activate(article.children.find(child => child.textContent === 'Preview this item'));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { itemId: 'movie', status: 'RunInProgress', canApply: true, tone: 'warning', reason: 'Another tag run is in progress. Select Check changes first again after it finishes.' });
    assert.match(page.element('InspectorFeedback').textContent, /Another tag run is in progress/);
    assert.equal(page.element('InspectorFeedback').getAttribute('data-feedback-tone'), 'warning');
    assert.equal(page.element('PreviewItemButton').disabled, false);
    assert.equal(page.element('ApplyItemButton').disabled, false);
});

test('a late cleanup failure cannot replace the settings-changed warning', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.edit('EnableGenres', true);
    await page.fail('MetaTagger/Cleanup/Preview');
    assert.match(page.element('CleanupFeedback').textContent, /Settings changed/);
    assert.equal(page.element('ConfirmCleanup').disabled, true);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
});

test('current preview failures release controls and allow a successful retry', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.fail('MetaTagger/Cleanup/Preview');
    assert.match(page.element('CleanupFeedback').textContent, /Tag removal preview failed/);
    assert.equal(page.element('PreviewCleanupButton').disabled, false);
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    assert.equal(page.element('ConfirmCleanup').disabled, false);
});

test('a removal preview explains unavailable plugin records instead of implying there are no tags to remove', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupView({ Token: null, Changes: [],
        Summary: { Outcome: 'Preview fallback', OutcomeLabel: 'No tags changed; plugin tag records unavailable', Tone: 'error', PreviewOnly: true, ItemsScanned: 0 } }));
    assert.match(page.element('CleanupFeedback').textContent, /plugin could not read or save its tag records/);
    assert.match(page.element('CleanupFeedback').textContent, /No tags were changed/);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
});

test('saving settings keeps old approval invalid and permits a newly calculated preview', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    await confirmCleanup(page);
    await page.edit('GeneratedTagPrefix', 'custom');
    await page.event('MetaTaggerConfigForm', 'submit');
    assert.equal(page.element('PreviewCleanupButton').disabled, true);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    await page.acceptSave();
    assert.equal(page.element('PreviewCleanupButton').disabled, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', { ...cleanupPreview, Token: 'new-approval' });
    await confirmCleanup(page);
    await page.click('ApplyCleanupButton');
    assert.deepEqual(page.sent('MetaTagger/Cleanup/Apply')[0].body, { token: 'new-approval' });
});

test('changing the cleanup target clears both displayed removals and confirmation', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    await confirmCleanup(page);
    page.element('CleanupScope').value = 'item';
    await page.event('CleanupScope', 'change');
    assert.equal(page.element('CleanupChanges').children.length, 0);
    assert.equal(page.element('ConfirmCleanup').checked, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
});

test('reopening the page ignores an earlier preview without unlocking the newer request', async () => {
    const page = dashboard();
    await page.open();
    const earlier = page.request('MetaTagger/Preview');
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.open();
    earlier.resolve(preview);
    await page.event('MetaTaggerConfigPage', 'focus');
    assert.equal(page.element('PreviewChanges').children.length, 0);
    assert.equal(page.element('RefreshPreviewButton').disabled, true);
    await page.respond('MetaTagger/Preview', reviewView({ Status: 'NoChanges', Changes: [] }));
    assert.match(page.element('PreviewFeedback').textContent, /No tag differences found/);
    assert.equal(page.element('RefreshPreviewButton').disabled, false);
});

test('settings load failure leaves cleanup unavailable', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.fail('load-settings');
    assert.equal(page.element('PreviewCleanupButton').disabled, true);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    assert.match(page.element('SettingsFeedback').textContent, /could not be loaded/);
    assert.equal(page.element('PageLoadError').hidden, false);
    assert.equal(page.element('PageLoadError').getAttribute('role'), 'alert');
    assert.match(page.element('OverviewOutcome').textContent, /unavailable/i);
    await page.click('ReloadSettingsButton');
    assert.equal(page.element('ReloadSettingsButton').reloaded, true);
});

test('save sends the submitted values and keeps an edit made while it is pending', async () => {
    const page = await readyDashboard();
    await page.edit('GeneratedTagPrefix', 'submitted');
    await page.event('MetaTaggerConfigForm', 'submit');
    await page.edit('GeneratedTagPrefix', 'edited-during-save');
    assert.equal(page.sent('MetaTagger/Settings')[0].body.Settings.GeneratedTagPrefix, 'submitted');
    await page.acceptSave();
    assert.equal(page.element('GeneratedTagPrefix').value, 'edited-during-save');
    assert.match(page.element('SettingsFeedback').textContent, /unsaved/);
});

test('an obsolete settings load cannot restart the current preview request', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    const earlier = page.request('load-settings');
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.open();
    const current = page.request('MetaTagger/Preview');
    earlier.resolve({ GeneratedTagPrefix: 'obsolete', ManualTagPrefix: 'manual', TagSeparator: ':' });
    await page.event('MetaTaggerConfigPage', 'focus');
    current.resolve(preview);
    await page.event('MetaTaggerConfigPage', 'focus');
    assert.equal(page.element('GeneratedTagPrefix').value, 'meta');
    assert.equal(page.element('PreviewChanges').children.length, 1);
    assert.equal(page.element('RefreshPreviewButton').disabled, false);
});

test('reopening during a save waits for the write before reading saved settings', async () => {
    const page = await readyDashboard();
    await page.edit('GeneratedTagPrefix', 'saved-prefix');
    await page.event('MetaTaggerConfigForm', 'submit');
    const save = page.request('MetaTagger/Settings');
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.event('MetaTaggerConfigPage', 'pageshow');
    // A read now could return the configuration that the pending write replaces.
    assert.equal(page.sent('load-settings').length, 1);
    save.resolve(storedSettings(save));
    await page.event('MetaTaggerConfigPage', 'focus');
    await page.respond('load-settings', { GeneratedTagPrefix: 'saved-prefix', ManualTagPrefix: 'manual', TagSeparator: ':' });
    assert.equal(page.element('GeneratedTagPrefix').value, 'saved-prefix');
    assert.equal(page.element('GeneratedTagPrefix').disabled, false);
});


test('requests finishing after the page is removed do not touch its DOM', async () => {
    const page = dashboard();
    await page.open();
    await page.event('MetaTaggerConfigPage', 'pagehide');
    page.detach();
    await page.respond('MetaTagger/Preview', preview);
    assert.equal(page.element('PreviewChanges').children.length, 0);
});

test('leaving Settings for Activity and back preserves the unsaved draft without requests', async () => {
    const page = await readyDashboard();
    await page.go('Settings');
    await page.edit('GeneratedTagPrefix', 'draft');
    await page.go('Activity');
    assert.equal(page.element('PanelActivity').hidden, false);
    assert.equal(page.element('PanelSettings').hidden, true);
    await page.go('Settings');
    assert.equal(page.element('GeneratedTagPrefix').value, 'draft');
    assert.equal(page.element('PanelSettings').hidden, false);
    assert.equal(page.sent('load-settings').length, 1);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
    assert.equal(page.sent('MetaTagger/Cleanup/Apply').length, 0);
});

test('the example uses draft settings and ignores a slower response from an older draft', async () => {
    const page = await readyDashboard();
    await chooseExample(page, { itemId: 'movie', name: 'Example', itemType: 'Movie' });
    const older = page.request('MetaTagger/Example');
    await page.edit('EnableGenres', false);
    await page.tick();
    const newer = page.request('MetaTagger/Example');
    assert.equal(newer.body.configuration.EnableGenres, false);
    newer.resolve({ generatedTags: ['meta:year:2024'] });
    await page.event('ExampleSearch', 'blur');
    older.resolve({ generatedTags: ['meta:genre:science-fiction'] });
    await page.event('ExampleSearch', 'blur');
    assert.match(page.element('ExampleTags').textContent, /meta:year:2024/);
    assert.doesNotMatch(page.element('ExampleTags').textContent, /science-fiction/);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});

test('item search uses its library and page, discards stale results, and starts as Not checked', async () => {
    const page = await readyDashboard();
    page.element('ItemSearch').value = 'Dune';
    page.element('ItemLibrary').value = 'library-a';
    await page.event('ItemSearch', 'keydown', { key: 'Enter' });
    const older = page.request('MetaTagger/Items');
    page.element('ItemSearch').value = 'Arrival';
    await page.event('ItemSearch', 'keydown', { key: 'Enter' });
    const newer = page.request('MetaTagger/Items');
    assert.match(newer.kind, /searchTerm=Arrival/);
    assert.match(newer.kind, /libraryId=library-a/);
    newer.resolve({ totalCount: 51, startIndex: 0, items: [{ itemId: 'arrival', name: 'Arrival', itemType: 'Movie', year: 2016 }] });
    await page.event('ItemSearch', 'blur');
    older.resolve({ totalCount: 1, items: [{ itemId: 'dune', name: 'Dune' }] });
    await page.event('ItemSearch', 'blur');
    assert.match(page.element('ItemList').textContent, /Arrival/);
    assert.doesNotMatch(page.element('ItemList').textContent, /Dune/);
    assert.match(page.element('ItemList').textContent, /Not checked/);
    assert.match(page.element('ItemBrowserFeedback').textContent, /51/);
    await page.click('NextItemsButton');
    assert.match(page.request('MetaTagger/Items').kind, /startIndex=25/);
});

const checking = runningStatus({ RunId: 'check', PreviewOnly: true });
const checked = runStatus({ RunId: 'check', PreviewOnly: true, WritesApplied: 0, Summary: { RunId: 'check', PreviewOnly: true, WritesApplied: 0 } });
const applying = runningStatus({ RunId: 'saved' });
const applied = runStatus({ RunId: 'saved', Summary: { RunId: 'saved', WritesApplied: 1 } });
// Run views for the library-wide outcomes these tests show; labels and codes are the server's.
const libraryApply = { Operation: 'Apply', OperationLabel: 'Apply tag changes', LibraryPreview: false, Summary: { PreviewOnly: false } };
// The history entry for the library Apply that `applied` finishes.
const savedRun = runView(libraryApply, { RunId: 'saved', Invocation: 'MetaTaggerApplyTags', StartedUtc: '2026-10-03T12:00:01Z',
    Summary: { RunId: 'saved', WritesApplied: 1 } });

for (const previewOnly of [true, false]) {
    test(`Check changes first always starts only a Preview when scheduled preview is ${previewOnly}`, async () => {
        const page = await readyDashboard({ PreviewOnly: previewOnly });
        await page.click('RunPreviewButton');
        await page.click('RunPreviewButton');
        assert.equal(page.sent('MetaTagger/RunHandles/Preview').length, 1);
        assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 0);
        assert.equal(page.sent('MetaTagger/Settings').length, 0);
        await page.respond('MetaTagger/RunHandles/Preview', checking);
        await page.tick();
        await page.respond('MetaTagger/RunHandles/check', checked);
        const summary = { RunId: 'check', LastRunUtc: '2026-09-13T12:00:01Z', ItemsScanned: 5 };
        await page.respond('MetaTagger/Preview', reviewView({ Status: 'NoChanges', Changes: [], Summary: summary,
            Run: { RunId: 'check', StartedUtc: '2026-09-13T12:00:01Z', Summary: summary } }));
        assert.equal(page.element('PanelReview').hidden, false);
        assert.match(page.element('TaskFeedback').textContent, /Completed/);
    });
}

test('item Apply submits no approval and prevents duplicate starts', async () => {
    const page = await readyDashboard();
    await page.event('ItemSearch', 'keydown', { key: 'Enter' });
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'movie', name: 'Dune', itemType: 'Movie' }] });
    await page.activate(page.element('ItemList').children[0]);
    await page.click('PreviewItemButton');
    assert.equal(page.element('ApplyItemButton').textContent, 'Apply tags now to this item');
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { token: 'dune-approval', addedTags: ['meta:genre:science-fiction'],
        removedTags: ['meta:year:2023'], preservedTags: ['Favorites'], manualTags: ['manual:tagger:force'],
        sources: [{ tag: 'meta:rating:pg-13', source: 'rating', values: ['PG-13'] }] });
    assert.match(page.element('InspectorDetails').textContent, /Tags to add.*meta:genre:science-fiction/);
    assert.match(page.element('InspectorDetails').textContent, /from Parental rating: PG-13/);
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.click('ApplyItemButton');
    await page.click('ApplyItemButton');
    assert.equal(page.sent('MetaTagger/RunHandles/Items/movie/Apply').length, 1);
    assert.deepEqual(page.sent('MetaTagger/RunHandles/Items/movie/Apply')[0].body, {});
    await page.respond('MetaTagger/RunHandles/Items/movie/Apply', runningStatus({ RunId: 'item-run', ItemId: 'movie', State: 'Queued' }));
    await page.tick();
    await page.respond('MetaTagger/RunHandles/item-run', runStatus({ RunId: 'item-run', ItemId: 'movie', ScopeLabel: 'One item', Summary: { RunId: 'item-run', WritesApplied: 1 } }));
    await page.click('PreviewItemButton');
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.respond('MetaTagger/Items/movie/Preview', { name: 'Dune', status: 'Up to date', ownedTags: ['meta:genre:science-fiction'] });
    assert.match(page.element('InspectorDetails').textContent, /meta:genre:science-fiction/);
    await page.click('ClearItemButton');
    assert.equal(page.element('PanelMaintenance').hidden, false);
    assert.equal(page.element('CleanupDisclosure'), undefined);
    assert.equal(page.focused(), page.element('ClearPluginTagsHeading'));
    assert.equal(page.element('CleanupScope').value, 'item');
    assert.equal(page.element('CleanupItemId').value, 'movie');
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
});

test('Activity uses persisted outcomes and historical details never authorize Apply', async () => {
    const page = await readyDashboard();
    const limited = { RunId: 'run-a', Outcome: 'Budget limited', OutcomeLabel: 'Run limit reached', OutcomeTone: 'warning', Tone: 'warning',
        Summary: { ItemsScanned: 25, ItemsChanged: 2, ItemsRemaining: 50 } };
    await page.respond('MetaTagger/Runs', [runView(limited)]);
    assert.match(page.element('OverviewOutcome').textContent, /Run limit reached/);
    assert.match(page.element('OverviewCounts').textContent, /25/);
    await page.activate(feedToggle(page, 'run-a'));
    assert.equal(page.sent('MetaTagger/Runs/run-a').length, 1);
    const olderWrite = 'Write confirmation detail is unavailable for this older item result.';
    await page.respond('MetaTagger/Runs/run-a', runView({ ...limited, Items: [
        runItem({ Name: '<img onerror=alert(1)>', AddedTags: ['<script>literal</script>'] }),
        runItem({ Name: 'Updated movie', Outcome: 'Applied', OutcomeLabel: 'Updated', OutcomeTone: 'positive', WriteLabel: olderWrite,
            TagChanges: 'Saved', AddedTags: ['meta:year:2023'] }),
        runItem({ Name: 'Uncertain movie', Outcome: 'Uncertain', OutcomeLabel: 'Update not confirmed', OutcomeTone: 'negative', WriteLabel: olderWrite,
            AddedTags: [], RemovedTags: ['meta:year:2022'] })
    ] }));
    assert.match(feedItems(page, 'run-a').textContent, /<img onerror=alert\(1\)>/);
    assert.match(feedItems(page, 'run-a').textContent, /<script>literal<\/script>/);
    assert.match(feedItems(page, 'run-a').children[0].textContent, /Tag differences.*Tags to add/);
    assert.match(feedItems(page, 'run-a').children[1].textContent, /Updated movie · Updated.*Tags added/);
    assert.match(feedItems(page, 'run-a').children[2].textContent, /Update not confirmed.*Tags to remove/);
    assert.equal(page.element('ApplyItemButton').disabled, true);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
});

// Which runs need these steps is the server's decision (RunViewTests). The page words each code it receives.
test('Activity explains how to recover an unavailable baseline', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'blocked-apply', Outcome: 'Baseline unavailable',
        OutcomeLabel: 'Baseline unavailable', OutcomeTone: 'warning', Tone: 'warning', Guidance: ['BaselineUnavailable'],
        Summary: { BaselineStatus: 'Unavailable', WritesApplied: 0 } })]);
    assert.match(page.element('OverviewOutcome').textContent, /Baseline unavailable/);
    assert.match(page.element('OverviewCounts').textContent, /Restore the matching Meta Tagger configuration and plugin data directory from the same backup/);
});

test('Activity tells administrators to retry explicit Apply after a baseline capture limit', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'limited-apply', Outcome: 'Budget limited',
        OutcomeLabel: 'Run limit reached', OutcomeTone: 'warning', Tone: 'warning', Guidance: ['RunLimitBackfill'],
        Summary: { BaselineStatus: 'NotCaptured', BudgetLimitReached: true } })]);
    assert.match(page.element('OverviewOutcome').textContent, /Run limit reached/);
    assert.match(page.element('OverviewCounts').textContent, /Retry explicit Apply to authorize backfill/);
});

test('Activity says to run Apply tags now first when a run left earlier tags unrecorded', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'next-cycle', Invocation: 'DefaultScheduled',
        Guidance: ['EarlierTagsUnverified'] })]);
    assert.match(page.element('OverviewCounts').textContent,
        /may still have unrecorded tags from an earlier installation\. Run Apply tags now first, then choose Next scheduled run again/);
});

test('Activity keeps item run-limit guidance after baseline verification', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'limited-item-apply', ScopeLabel: 'One item', Outcome: 'Budget limited',
        OutcomeLabel: 'Run limit reached', OutcomeTone: 'warning', Tone: 'warning', Guidance: ['RunLimitItem'],
        Summary: { BudgetLimitReached: true, BudgetLimitReason: 'max-run-minutes', RunLimitLabel: 'maximum run time' } })]);
    const guidance = page.element('OverviewCounts').textContent;
    assert.match(guidance, /Run limit reached\. Refresh the item preview before retrying/);
    assert.doesNotMatch(guidance, /authorize backfill/);
});

test('overview counts use the latest run and clear when history becomes unavailable', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'item-apply', ScopeLabel: 'One item', Outcome: 'Partial failure',
        OutcomeLabel: 'Some items failed', OutcomeTone: 'negative', Tone: 'error', Guidance: ['PartialFailure'], Summary: {
            ItemsScanned: 7, ItemsChanged: 3, WritesApplied: 2, ItemsSkippedLocked: 1, ItemsSkippedManual: 1, Failures: 1
        } })]);
    assert.match(page.element('OverviewCounts').textContent, /Items with tag differences: 3.*Items updated: 2.*Items skipped for protection: 2/);
    assert.match(page.element('OverviewCounts').textContent, /One item/);
    assert.match(page.element('OverviewCounts').textContent, /Items with tag differences: 3 · Items updated: 2/);
    await page.click('RefreshRunsButton');
    await page.fail('MetaTagger/Runs');
    assert.match(page.element('OverviewOutcome').textContent, /unavailable/);
    assert.equal(page.element('OverviewOutcome').getAttribute('data-feedback-tone'), undefined);
    assert.doesNotMatch(page.element('OverviewCounts').textContent, /Items updated/);
});

test('the saved configuration summary follows an older successful save while newer edits remain unsaved', async () => {
    const page = await readyDashboard();
    await page.edit('IsEnabled', false);
    await page.event('MetaTaggerConfigForm', 'submit');
    await page.edit('IsEnabled', true);
    await page.acceptSave();
    assert.equal(page.element('IsEnabled').checked, true);
    assert.match(page.element('SettingsFeedback').textContent, /unsaved/);
});

test('item rows distinguish potential stale removals from applicable removals', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView({ RunId: 'r' })]);
    await page.respond('MetaTagger/Runs/r', runView({ RunId: 'r', Items: [runItem({ ItemId: 'm', AddedTags: ['meta:genre:drama'], PreviewRemovedTags: ['meta:year:2023'] })] }));
    await page.event('ItemSearch', 'keydown', { key: 'Enter' });
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'm', name: 'Movie' }] });
    assert.match(page.element('ItemList').textContent, /1 outdated tag to keep/);
    assert.match(page.element('ItemList').textContent, /0 tags to remove/);
    assert.match(page.element('ItemList').textContent, /1 tag to add ·/);
});

test('preview counts include an item with only stale tags kept for review without claiming an update', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', reviewView({ Changes: [previewChange({ PreviewRemovedTags: ['meta:year:2023'] })] }));
    assert.match(page.element('PreviewFeedback').textContent, /1 item with tag differences/);
    assert.match(page.element('PreviewFeedback').textContent, /Tags to add: 0. Tags to remove: 0/);
    assert.match(page.element('PreviewFeedback').textContent, /1 outdated tag to keep. No tags were changed/);
});

test('settings edits during an outstanding run poll still show completion without reviving stale results', async () => {
    const page = await readyDashboard();
    await page.click('RunPreviewButton');
    await page.respond('MetaTagger/RunHandles/Preview', checking);
    await page.tick();
    const pending = page.request('MetaTagger/RunHandles/check');
    await page.edit('EnableGenres', false);
    pending.resolve(checked);
    await page.event('EnableGenres', 'blur');
    assert.match(page.element('TaskFeedback').textContent, /later edits remain unsaved/);
    assert.equal(page.element('StopPreviewButton').disabled, true);
    assert.equal(page.element('PanelReview').hidden, false);
});

test('editing settings after dispatching a run launch still starts lifecycle polling', async () => {
    const page = await readyDashboard();
    await page.click('RunPreviewButton');
    await page.edit('EnableGenres', false);
    await page.respond('MetaTagger/RunHandles/Preview', checking);
    await page.tick();
    assert.equal(page.sent('MetaTagger/RunHandles/check').length, 1);
    await page.respond('MetaTagger/RunHandles/check', checked);
    assert.match(page.element('TaskFeedback').textContent, /later edits remain unsaved/);
    assert.equal(page.element('StopPreviewButton').disabled, true);
});

test('a fresh preview after saving uses the confirmed saved configuration revision', async () => {
    const page = await readyDashboard();
    await page.edit('GeneratedTagPrefix', 'fresh');
    await page.event('MetaTaggerConfigForm', 'submit');
    await page.acceptSave({ ConfigurationRevision: 'new' });
    assert.equal(page.sent('MetaTagger/ConfigurationRevision').length, 0, 'the save answer carries the revision');
    await page.click('RefreshRunsButton');
    page.request('MetaTagger/Runs').resolve([]);
    await page.respond('MetaTagger/Runs', [runView({ RunId: 'fresh-run', ConfigurationRevision: 'new' })]);
    await page.respond('MetaTagger/Runs/fresh-run', runView({ RunId: 'fresh-run', ConfigurationRevision: 'new' }));
    assert.doesNotMatch(page.element('ItemStatusSource').textContent, /Stale/);
});

test('searching for a new example invalidates the earlier example response and tags', async () => {
    const page = await readyDashboard();
    await chooseExample(page, { itemId: 'a', name: 'Old example', itemType: 'Movie' });
    const oldExample = page.request('MetaTagger/Example');
    page.element('ExampleSearch').value = 'new example';
    await page.event('ExampleSearch', 'input');
    await page.tick();
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'b', name: 'New example' }] });
    oldExample.resolve({ generatedTags: ['old:item:tags'] });
    await page.event('ExampleSearch', 'blur');
    assert.doesNotMatch(page.element('ExampleTags').textContent, /old:item:tags/);
});

async function chooseExample(page, item) {
    await page.go('Settings');
    await page.tick();
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [item] });
    await page.activate(page.element('ExampleResults').children[0].children[0]);
    await page.tick();
}

test('example selection rejects older targets and navigation responses without saving the draft', async () => {
    const page = await readyDashboard();
    await page.edit('GeneratedTagPrefix', 'draft');
    await chooseExample(page, { itemId: 'a', name: 'First', itemType: 'Movie' });
    const first = page.request('MetaTagger/Example');
    page.element('ExampleSearch').value = 'Second';
    await page.event('ExampleSearch', 'input');
    await page.tick();
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'b', name: 'Second', itemType: 'Episode', year: 2025 }] });
    await page.activate(page.element('ExampleResults').children[0].children[0]);
    await page.tick();
    const second = page.request('MetaTagger/Example');
    assert.equal(second.body.itemId, 'b');
    assert.equal(second.body.configuration.GeneratedTagPrefix, 'draft');
    first.resolve({ generatedTags: ['obsolete:first'] });
    await page.event('ExampleSearch', 'blur');
    assert.doesNotMatch(page.element('ExampleTags').textContent, /obsolete/);
    await page.go('Settings');
    second.resolve({ generatedTags: ['obsolete:second'] });
    await page.event('ExampleSearch', 'blur');
    assert.doesNotMatch(page.element('ExampleTags').textContent, /obsolete/);
    assert.equal(page.element('GeneratedTagPrefix').value, 'draft');
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});

test('search feedback handles no matches, failure, retry, and Enter without saving', async () => {
    const page = await readyDashboard();
    await page.go('Settings');
    await page.event('ExampleSearch', 'keydown', { key: 'Enter' });
    await page.respond('MetaTagger/Items', { totalCount: 0, items: [] });
    assert.match(page.element('ExampleSearchFeedback').textContent, /No matching items/);
    await page.event('ExampleSearch', 'input');
    await page.tick();
    await page.fail('MetaTagger/Items');
    assert.equal(page.element('ExampleSearchRetry').hidden, false);
    await page.click('ExampleSearchRetry');
    await page.tick();
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'a', name: 'Retry result' }] });
    assert.match(page.element('ExampleResults').textContent, /Retry result/);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});

test('language choices save and stay selected while metadata refresh preserves the draft', async () => {
    const page = await readyDashboard();
    await page.edit('EnableAudioLanguages', true);
    await page.edit('EnableSubtitleLanguages', true);
    await page.edit('EnableExistingTagsAsKeywords', true);
    await page.edit('EnableProviderIds', true);
    await page.edit('MaxKeywordTagsPerItem', '7');
    await page.edit('ExcludedKeywordPrefixes', 'private:');
    await chooseExample(page, { itemId: 'a', name: 'Audio test', itemType: 'Video' });
    await page.respond('MetaTagger/Example', { generatedTags: ['meta:audio-language:eng'] });
    await page.click('ExampleRefresh');
    await page.tick();
    const refresh = page.request('MetaTagger/Example');
    assert.equal(refresh.body.configuration.EnableAudioLanguages, true);
    assert.equal(refresh.body.configuration.EnableSubtitleLanguages, true);
    assert.match(page.element('ExampleSelected').textContent, /Audio test/);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
    await page.event('MetaTaggerConfigForm', 'submit');
    const save = page.request('MetaTagger/Settings').body.Settings;
    assert.equal(save.EnableExistingTagsAsKeywords, true);
    assert.equal(save.EnableProviderIds, true);
    assert.equal(save.EnableAudioLanguages, true);
    assert.equal(save.EnableSubtitleLanguages, true);
    assert.equal(save.MaxKeywordTagsPerItem, 7);
    assert.equal(save.ExcludedKeywordPrefixes, 'private:');
});

test('opening Settings during configuration loading starts item choices when loading finishes', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.go('Settings');
    await page.respond('load-settings', { GeneratedTagPrefix: 'meta', ManualTagPrefix: 'manual', TagSeparator: ':', IsEnabled: true });
    await page.tick();
    assert.equal(page.sent('MetaTagger/Items').length, 1);
});

test('saving settings restarts pending item search and selected item calculation', async () => {
    const page = await readyDashboard();
    await chooseExample(page, { itemId: 'a', name: 'Keep selected', itemType: 'Movie' });
    const earlierExample = page.request('MetaTagger/Example');
    await page.go('Settings');
    await page.go('Settings');
    await page.tick();
    const earlierSearch = page.request('MetaTagger/Items');
    page.request('MetaTagger/Example');
    await page.event('MetaTaggerConfigForm', 'submit');
    earlierSearch.resolve({ totalCount: 1, items: [{ itemId: 'old', name: 'Obsolete choices' }] });
    earlierExample.resolve({ generatedTags: ['obsolete:tag'] });
    await page.acceptSave();
    await page.tick();
    assert.equal(page.sent('MetaTagger/Items').length, 3);
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'a', name: 'Keep selected', itemType: 'Movie' }] });
    await page.respond('MetaTagger/Example', { generatedTags: ['meta:genre:drama'] });
    assert.match(page.element('ExampleTags').textContent, /meta:genre:drama/);
    assert.doesNotMatch(page.element('ExampleTags').textContent, /obsolete/);
    assert.match(page.element('ExampleSelected').textContent, /Keep selected/);
});

test('the More sources count updates for both provider and keyword selections', async () => {
    const page = await readyDashboard();
    await page.edit('EnableAudioLanguages', true);
    assert.equal(page.element('AdditionalSourcesCount').textContent, '0 selected');
    page.element('EnableProviderIds').checked = true;
    await page.event('EnableProviderIds', 'change');
    assert.equal(page.element('AdditionalSourcesCount').textContent, '1 selected');
    page.element('EnableExistingTagsAsKeywords').checked = true;
    await page.event('EnableExistingTagsAsKeywords', 'change');
    assert.equal(page.element('AdditionalSourcesCount').textContent, '2 selected');
});

test('source summaries name every saved selection while later edits remain a separate draft', async () => {
    const page = await readyDashboard();
    for (const id of ['EnableGenres', 'EnableParentalRating', 'EnableStudios', 'EnableProductionCountries', 'EnableProductionYear', 'EnableAudioLanguages', 'EnableSubtitleLanguages', 'EnableExistingTagsAsKeywords', 'EnableProviderIds']) {
        await page.edit(id, true);
    }
    const names = 'Genres, Parental rating, Audio languages, Studios, Production countries, Production year, Subtitle languages, Existing tags as keywords, Metadata providers';
    assert.equal(page.element('SelectedSources').textContent, names);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
    await page.event('MetaTaggerConfigForm', 'submit');
    await page.edit('EnableAudioLanguages', false);
    await page.acceptSave();
    assert.equal(page.sent('MetaTagger/Settings').at(-1).body.Settings.EnableAudioLanguages, true);
    assert.doesNotMatch(page.element('SelectedSources').textContent, /Audio languages/);
    assert.equal(page.element('EnableSubtitleLanguages').checked, true);
    assert.match(page.element('SettingsFeedback').textContent, /unsaved/);
});


test('the Settings aside requests only while visible and rejects responses after navigation', async () => {
    const page = await readyDashboard();
    await page.go('Settings');
    await page.tick();
    assert.equal(page.sent('MetaTagger/Items').length, 1);
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'kept', name: 'Keep selected' }] });
    await page.activate(page.element('ExampleResults').children[0].children[0]);
    await page.tick();
    const older = page.request('MetaTagger/Example');
    await page.go('Activity');
    await page.edit('GeneratedTagPrefix', 'latest');
    await page.tick();
    older.resolve({ generatedTags: ['obsolete:tag'] });
    await page.event('ExampleSearch', 'blur');
    assert.equal(page.sent('MetaTagger/Example').length, 1);
    assert.doesNotMatch(page.element('ExampleTags').textContent, /obsolete/);
    await page.go('Settings');
    await page.tick();
    const reopened = page.request('MetaTagger/Example');
    assert.equal(reopened.body.itemId, 'kept');
    assert.equal(reopened.body.configuration.GeneratedTagPrefix, 'latest');
    assert.match(page.element('ExampleSelected').textContent, /Keep selected/);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});


test('card sentences follow the draft and validation opens the owning card on the Settings tab', async () => {
    const page = await readyDashboard();
    await page.edit('GeneratedTagPrefix', 'catalog');
    await page.edit('TagSeparator', '/');
    await page.edit('IncludeEpisodes', true);
    await page.edit('IncludeParentSeriesMetadataOnEpisodes', true);
    assert.match(page.element('CardTagFormatSentence').textContent, /catalog\/genre\/animation/);
    assert.equal(page.element('ItemTypesSummary').textContent, 'Movies, Episodes · Series metadata included');
    for (const card of ['Sources', 'Automation', 'TagFormat', 'Outdated', 'Limits']) {
        assert.equal(page.element('Card' + card + 'Body').hidden, true, card + ' starts closed');
    }
    await page.go('Maintenance');
    await page.edit('GeneratedTagPrefix', 'bad prefix');
    await page.event('MetaTaggerConfigForm', 'submit');
    await page.rejectSave([{ Field: 'GeneratedTagPrefix', Message: 'Generated tag prefix must be 32 characters or fewer and cannot contain spaces or invisible characters.' }]);
    assert.equal(page.element('PanelSettings').hidden, false, 'an invalid value selects the Settings tab');
    assert.equal(page.element('CardTagFormatBody').hidden, false);
    assert.equal(page.focused(), page.element('TagNamespaceErrors'));
    await page.edit('EnableExistingTagsAsKeywords', true);
    await page.event('MaxKeywordTagsPerItem', 'invalid');
    assert.equal(page.element('CardSourcesBody').hidden, false);
    assert.equal(page.element('CardTagFormatBody').hidden, false, 'revealing for validation never closes another invalid card');
    assert.equal(page.element('MoreSources').open, true);
    assert.equal(page.element('KeywordOptions').open, true);
    await page.event('MaxItemsPerRun', 'invalid');
    assert.equal(page.element('CardLimitsBody').hidden, false);
    assert.equal(page.element('CardSourcesBody').hidden, false);
    assert.equal(page.sent('MetaTagger/Settings').length, 1);
});

test('several invalid values in different cards keep every owning card open and focus the first', async () => {
    const page = await readyDashboard();
    await page.edit('MinimumMinutesBetweenAutoRuns', '-1');
    await page.edit('MaxItemsPerRun', '-2');
    await page.edit('MaxRunMinutes', '1.5');
    await page.go('Maintenance');
    await page.event('MetaTaggerConfigForm', 'submit');
    assert.equal(page.element('PanelSettings').hidden, false);
    assert.equal(page.element('CardAutomationBody').hidden, false, 'the first invalid control keeps its card open');
    assert.equal(page.element('CardLimitsBody').hidden, false);
    assert.equal(page.focused(), page.element('MinimumMinutesBetweenAutoRuns'));
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});

test('leaving Maintenance rejects a pending removal preview even after returning', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    assert.equal(page.element('PreviewCleanupButton').disabled, false);
    assert.equal(page.element('CleanupDisclosure'), undefined);
    assert.equal(page.element('CleanupScope').closest('details'), null);
    await page.click('PreviewCleanupButton');
    const pending = page.request('MetaTagger/Cleanup/Preview');
    await page.go('Activity');
    assert.equal(page.element('PreviewCleanupButton').disabled, true);
    assert.equal(page.element('ConfirmCleanup').checked, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    await page.go('Maintenance');
    pending.resolve(cleanupPreview);
    await page.event('CleanupScope', 'blur');
    assert.equal(page.element('CleanupChanges').children.length, 0);
    assert.equal(page.element('ConfirmCleanup').disabled, true);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', { ...cleanupPreview, Token: 'new-review' });
    await confirmCleanup(page);
    await page.click('ApplyCleanupButton');
    assert.deepEqual(page.sent('MetaTagger/Cleanup/Apply')[0].body, { token: 'new-review' });
});


test('invalid saved values in conditional controls can be corrected even when their option is off', async () => {
    const page = await readyDashboard();
    assert.equal(page.element('PostScanOptions').hidden, true);
    await page.event('MinimumMinutesBetweenAutoRuns', 'invalid');
    assert.equal(page.element('PostScanOptions').hidden, false);
    assert.equal(page.element('CardAutomation').tagName, 'SECTION');
    assert.equal(Boolean(page.element('RunAfterLibraryScan').checked), false);
});


test('saved run action stays explicit and editing settings or opening Scheduled Tasks never applies a draft', async () => {
    const page = await readyDashboard();
    assert.equal(page.element('PreviewOnly').checked, true);
    assert.match(page.element('OverviewAutomationText').textContent, /Post-scan/);
    assert.equal(page.element('EditAutomationButton'), undefined);
    await page.go('Settings');
    assert.equal(page.element('PanelSettings').hidden, false);
    await page.edit('PreviewOnly', false);
    await page.edit('RunAfterLibraryScan', true);
    assert.match(page.element('CardAutomationSentence').textContent, /Apply.*scan/i);
    assert.match(page.element('SettingsFeedback').textContent, /unsaved/);
    assert.match(page.element('LibraryApplyFeedback').textContent, /Save your settings before running the task/);
    assert.equal(page.element('OpenScheduledTasks').getAttribute('href'), '#/dashboard/tasks');
    await page.click('OpenScheduledTasks');
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 0);
    assert.equal(page.sent('MetaTagger/RunHandles/Items/movie/Apply').length, 0);
    await page.edit('IsEnabled', false);
    await page.event('MetaTaggerConfigForm', 'submit');
    await page.acceptSave();
    assert.match(page.element('OverviewTaggingHelp').textContent, /generation and previews are stopped/i);
    assert.equal(page.element('PreviewOnly').checked, false);
    assert.equal(page.element('RunAfterLibraryScan').checked, true);
    assert.equal(page.element('RunPreviewButton').disabled, true);
});

test('Overview describes the actual latest operation once with its time and exceptional outcome', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [
        runView({ RunId: 'cleanup', Operation: 'Cleanup apply', OperationLabel: 'Remove plugin tags', Outcome: 'Uncertain', OutcomeLabel: 'Update not confirmed',
            OutcomeTone: 'negative', Tone: 'error', ScopeLabel: 'All libraries', LibraryPreview: false, Guidance: ['RunLimitCleanup', 'Uncertain'],
            StartedUtc: '2026-09-13T12:00:00Z', Summary: { ItemsScanned: 7, ItemsChanged: 3, WritesApplied: 2, ItemsSkippedLocked: 1, Failures: 1,
                ItemsRemaining: 4, BudgetLimitReached: true, PreviewOnly: false } }),
        runView({ RunId: 'preview', Summary: { ItemsChanged: 99 } })
    ]);
    assert.match(page.element('OverviewOutcome').textContent, /Remove plugin tags.*Update not confirmed/);
    assert.match(page.element('OverviewWhen').textContent, /Sep.*13/);
    assert.match(page.element('OverviewCounts').textContent, /Items with tag differences: 3.*Items updated: 2.*protection: 1.*Failures: 1/);
    assert.match(page.element('OverviewCounts').textContent, /Run limit reached/);
    assert.match(page.element('OverviewCounts').textContent, /could not be confirmed/);
    assert.equal(page.element('OverviewStats'), undefined);
    assert.equal(page.element('RunFeed').children.length, 2);
    await page.click('RefreshRunsButton');
    await page.fail('MetaTagger/Runs');
    assert.equal(page.element('OverviewWhen').textContent, '');
    assert.doesNotMatch(page.element('OverviewCounts').textContent, /Items updated: 2/);
    assert.match(page.element('RunsFeedback').textContent, /Refresh activity/);
    assert.equal(page.element('RunFeed').children.length, 0);
});

test('Activity shows the latest differences and Review all opens Items filtered to them', async () => {
    const page = await readyDashboard();
    assert.equal(page.element('PanelReview').hidden, false);
    assert.equal(page.element('ReviewResults').hidden, false);
    assert.equal(page.element('PanelItems').hidden, true);
    assert.equal(page.sent('MetaTagger/Items').length, 0);
    assert.match(page.element('PreviewChanges').textContent, /Old preview/);
    await page.click('ReviewAllItemsButton');
    assert.equal(page.element('PanelActivity').hidden, true);
    assert.equal(page.element('PanelItems').hidden, false);
    assert.equal(page.focused(), page.element('BrowseHeading'));
    await page.respond('MetaTagger/Items', { totalCount: 0, items: [] });
    assert.equal(page.element('ItemStatus').closest('details'), null);
    assert.equal(page.element('ItemStatus').value, 'Changes');
    assert.equal(page.element('ItemStatus').getAttribute('aria-describedby'), 'ItemStatusHelp');
    assert.match(markup, /<label[^>]*for="ItemStatus">Filter<\/label>/);
    page.element('ItemStatus').value = 'Protected';
    await page.event('ItemStatus', 'change');
    assert.equal(page.element('ItemStatus').value, 'Protected');
    await page.go('Activity');
    assert.equal(page.element('ReviewResults').hidden, false);
    assert.equal(page.element('PanelItems').hidden, true);
});

test('a preview Inspect action targets its own item without borrowing history approval', async () => {
    const page = await readyDashboard();
    const article = page.element('PreviewChanges').children[0];
    const inspect = article.children.find(child => child.textContent === 'Preview this item');
    assert.ok(inspect, 'preview item offers inspection');
    await page.activate(inspect);
    assert.equal(page.focused(), page.element('InspectorHeading'));
    await page.click('PreviewItemButton');
    assert.equal(page.element('PanelItems').hidden, false);
    assert.equal(page.element('PanelActivity').hidden, true);
    assert.equal(page.element('InspectorHeading').textContent, 'Old preview');
    assert.equal(page.focused(), page.element('PreviewItemButton'));
    await page.respond('MetaTagger/Items/movie/Preview', { status: 'Unavailable', canApply: false, tone: 'error', reason: 'This item was deleted or is unavailable.' });
    assert.match(page.element('InspectorFeedback').textContent, /deleted or is unavailable/);
    assert.equal(page.element('ApplyItemButton').disabled, true);
    assert.equal(page.element('ApplyItemButton').disabled, true);
    assert.equal(page.sent('MetaTagger/Items/movie/Preview').length, 1);
});

// Choosing the recorded preview after a later Apply is the server's rule (ReviewViewTests). The page renders it
// whether activity history arrives before or after the Review.
test('Review shows the recorded generation preview the server chose after a later Apply in either response order', async () => {
    for (const previewFirst of [true, false]) {
        const page = dashboard();
        await page.open();
        const generation = { RunId: 'generation', Outcome: 'Budget limited', OutcomeLabel: 'Run limit reached', OutcomeTone: 'warning', Tone: 'warning',
            StartedUtc: '2026-09-13T12:00:00Z', Guidance: ['RunLimitContinue'],
            Summary: { RunId: 'generation', ItemsScanned: 4, ItemsChanged: 1, BudgetLimitReached: true, ItemsRemaining: 2 } };
        const respondPreview = () => page.respond('MetaTagger/Preview', reviewView({ Source: 'Recorded', Tone: 'warning',
            Summary: { RunId: 'apply', PreviewOnly: false, WritesApplied: 1 }, Run: { ...generation, DetailsTruncated: true },
            Changes: [previewChange({ ItemId: 'kept', ItemName: 'Outdated only', PreviewRemovedTags: ['meta:year:2023'] })] }));
        if (previewFirst) await respondPreview();
        await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'apply', Summary: { WritesApplied: 1 } }), runView(generation)]);
        await page.respond('MetaTagger/Runs/generation', runView({ ...generation, DetailsTruncated: true,
            Items: [runItem({ ItemId: 'kept', Name: 'Outdated only', AddedTags: [], PreviewRemovedTags: ['meta:year:2023'] })] }));
        if (!previewFirst) await respondPreview();
        assert.match(page.element('OverviewOutcome').textContent, /Apply tag changes/);
        assert.match(page.element('PreviewContext').textContent, /tag preview.*Sep.*13/i);
        assert.equal(page.element('PreviewRunId').textContent, 'Run generation');
        assert.equal(page.element('PreviewRunDetails'), undefined);
        assert.equal(page.element('PreviewRunId').hidden, false);
        assert.equal(page.element('PreviewRunId').closest('details'), null);
        assert.match(page.element('PreviewContext').textContent, /Some item details were not retained.*Run limit reached/);
        assert.match(page.element('PreviewChanges').textContent, /Outdated only.*1 outdated kept/);
        assert.equal(page.element('PreviewChanges').children.length, 1);
        assert.equal(page.element('ApplyItemButton').disabled, true);
    }
});

test('saving a new revision cannot revive cached direct preview differences', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', reviewView({ ...preview, Run: { RunId: 'direct' } }));
    await page.edit('GeneratedTagPrefix', 'fresh');
    await page.event('MetaTaggerConfigForm', 'submit');
    await page.acceptSave({ ConfigurationRevision: 'fresh-revision' });
    assert.equal(page.element('PreviewChanges').children.length, 0);
    // The save asks the server again; it now judges the direct preview against the new revision.
    assert.equal(page.sent('MetaTagger/Preview').length, 2);
    await page.respond('MetaTagger/Preview', reviewView({ Status: 'Stale', Changes: [], Run: { RunId: 'direct' } }));
    assert.equal(page.element('PreviewChanges').children.length, 0);
    assert.match(page.element('PreviewFeedback').textContent, /Settings changed after this preview/);
});

test('an interrupted preview keeps its incomplete, protection, and failure context beside empty differences', async () => {
    const page = dashboard();
    await page.open();
    const summary = { RunId: 'cancelled', Outcome: 'Cancelled', OutcomeLabel: 'Stopped', Tone: 'error', ItemsScanned: 2, ItemsSkippedLocked: 1, Failures: 1 };
    await page.respond('MetaTagger/Preview', reviewView({ Status: 'NoChanges', Tone: 'error', Changes: [], Summary: summary, Run: {
        RunId: 'cancelled', Outcome: 'Cancelled', OutcomeLabel: 'Stopped', OutcomeTone: 'warning', Tone: 'error', Incomplete: 'Stopped', Summary: summary
    } }));
    assert.match(page.element('PreviewContext').textContent, /Stopped.*incomplete/);
    assert.match(page.element('PreviewContext').textContent, /Items skipped for protection: 1.*Failures: 1/);
    assert.equal(page.element('PreviewChanges').children.length, 0);
});

test('a newer direct generation preview survives late older history without merging changes or moving focus', async () => {
    const page = dashboard();
    await page.open();
    await page.go('Settings');
    const summary = { RunId: 'newer', LastRunUtc: '2026-09-14T12:00:00Z' };
    await page.respond('MetaTagger/Preview', reviewView({ Summary: summary, Run: { RunId: 'newer', StartedUtc: '2026-09-14T12:00:00Z', Summary: summary },
        Changes: [previewChange({ ItemId: 'newer-item', ItemName: 'New generation', AddedTags: ['meta:year:2026'] })] }));
    await page.respond('MetaTagger/Runs', [runView({ RunId: 'older' })]);
    await page.respond('MetaTagger/Runs/older', runView({ RunId: 'older',
        Items: [runItem({ ItemId: 'old-item', Name: 'Old generation', AddedTags: [], RemovedTags: ['meta:year:2025'] })] }));
    assert.match(page.element('PreviewRunId').textContent, /Run newer/);
    assert.match(page.element('PreviewChanges').textContent, /New generation/);
    assert.doesNotMatch(page.element('PreviewChanges').textContent, /Old generation/);
    assert.equal(page.element('PanelSettings').hidden, false);
    assert.notEqual(page.focused(), page.element('ReviewHeading'));
});

test('cleanup previews and unavailable retained details never masquerade as an empty generation preview', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', reviewView({ Status: 'DetailsUnavailable', Source: 'Recorded', Changes: [],
        Summary: { RunId: 'cleanup', RunMode: 'ClearGeneratedTags' }, Run: { RunId: 'generation', DetailsAvailable: false, Summary: { ItemsChanged: 8 } } }));
    const cleanup = { RunId: 'cleanup', Operation: 'Cleanup preview', OperationLabel: 'Preview tag removal', ScopeLabel: 'All libraries', LibraryPreview: false };
    await page.respond('MetaTagger/Runs', [runView(cleanup), runView({ RunId: 'generation', Summary: { ItemsChanged: 8 } })]);
    await page.respond('MetaTagger/Runs/generation', runView({ RunId: 'generation', DetailsAvailable: false, Summary: { ItemsChanged: 8 } }));
    assert.match(page.element('PreviewRunId').textContent, /Run generation/);
    assert.match(page.element('PreviewFeedback').textContent, /details are unavailable/);
    assert.doesNotMatch(page.element('PreviewFeedback').textContent, /No tag differences/);
    assert.equal(page.element('PreviewChanges').children.length, 0);
});

test('all selected sources stay summarized after collapsed choices are saved and reloaded', async () => {
    const page = await readyDashboard();
    for (const id of ['EnableGenres', 'EnableParentalRating', 'EnableStudios', 'EnableProductionCountries', 'EnableProductionYear', 'EnableAudioLanguages', 'EnableSubtitleLanguages', 'EnableExistingTagsAsKeywords', 'EnableProviderIds']) await page.edit(id, true);
    await page.disclose('MoreSources');
    await page.disclose('MoreSources', false);
    await page.event('MetaTaggerConfigForm', 'submit');
    const saved = page.request('MetaTagger/Settings');
    const stored = storedSettings(saved);
    saved.resolve(stored);
    await page.event('GeneratedTagPrefix', 'blur');
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('load-settings', stored.Settings);
    assert.equal(page.element('MoreSources').open, false);
    assert.equal(page.element('SelectedSources').textContent, 'Genres, Parental rating, Audio languages, Studios, Production countries, Production year, Subtitle languages, Existing tags as keywords, Metadata providers');
    assert.match(page.element('SelectedSources').textContent, /Audio languages/);
});


test('correcting an invalid conditional value keeps its editor reachable through successive edits', async () => {
    const page = await readyDashboard();
    await page.event('MinimumMinutesBetweenAutoRuns', 'invalid');
    await page.edit('MinimumMinutesBetweenAutoRuns', '1');
    assert.equal(page.element('PostScanOptions').hidden, false);
    await page.edit('MinimumMinutesBetweenAutoRuns', '15');
    assert.equal(page.element('PostScanOptions').hidden, false);
    assert.equal(Boolean(page.element('RunAfterLibraryScan').checked), false);
    await page.edit('RunAfterLibraryScan', true);
    await page.edit('RunAfterLibraryScan', false);
    assert.equal(page.element('PostScanOptions').hidden, true);
});

test('expanding run cards keeps each response with its own card', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'a' }), runView(libraryApply, { RunId: 'b' })]);
    await page.activate(feedToggle(page, 'a'));
    const first = page.request('MetaTagger/Runs/a');
    assert.equal(feedToggle(page, 'a').getAttribute('aria-expanded'), 'true');
    assert.equal(page.focused(), feedToggle(page, 'a'));
    assert.match(feedStatus(page, 'a').textContent, /Loading/);
    await page.activate(feedToggle(page, 'b'));
    assert.equal(feedToggle(page, 'a').getAttribute('aria-expanded'), 'true');
    assert.equal(feedToggle(page, 'b').getAttribute('aria-expanded'), 'true');
    await page.respond('MetaTagger/Runs/b', runView(libraryApply, { RunId: 'b', Items: [runItem({ Name: 'Second result' })] }));
    first.resolve(runView(libraryApply, { RunId: 'a', Items: [runItem({ Name: 'First result' })] }));
    await page.event('RunFeed', 'blur');
    assert.match(feedItems(page, 'b').textContent, /Second result/);
    assert.doesNotMatch(feedItems(page, 'b').textContent, /First result/);
    assert.match(feedItems(page, 'a').textContent, /First result/);
    await page.activate(feedToggle(page, 'a'));
    await page.activate(feedToggle(page, 'a'));
    await page.activate(feedToggle(page, 'a'));
    assert.equal(page.sent('MetaTagger/Runs/a').length, 1);
    assert.equal(page.element('ApplyItemButton').disabled, true);
});

test('page removal cancels example work even when Jellyfin detaches the page before pagehide', async () => {
    const page = await readyDashboard();
    await chooseExample(page, { itemId: 'a', name: 'Detached example' });
    const pending = page.request('MetaTagger/Example');
    page.detach();
    await page.event('MetaTaggerConfigPage', 'pagehide');
    pending.resolve({ generatedTags: ['obsolete:tag'] });
    await page.tick();
    assert.doesNotMatch(page.element('ExampleTags').textContent, /obsolete/);
});

test('an explicit item check permits token-free Apply', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    assert.equal(page.element('ApplyItemButton').disabled, false);
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.respond('MetaTagger/Items/movie/Preview', { token: 'fresh-review', addedTags: ['meta:genre:drama'] });
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.click('ApplyItemButton');
    assert.deepEqual(page.sent('MetaTagger/RunHandles/Items/movie/Apply')[0].body, {});
});

test('selecting another item cannot display the previous explicit check', async () => {
    const page = await readyDashboard();
    await page.event('ItemSearch', 'keydown', { key: 'Enter' });
    await page.respond('MetaTagger/Items', { totalCount: 2, items: [
        { itemId: 'a', name: 'First' }, { itemId: 'b', name: 'Second' }
    ] });
    await page.activate(page.element('ItemList').children[0]);
    await page.click('PreviewItemButton');
    await page.activate(page.element('ItemList').children[1]);
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/a/Preview', { token: 'obsolete', addedTags: ['old'] });
    assert.equal(page.element('ApplyItemButton').disabled, false);
    assert.doesNotMatch(page.element('InspectorDetails').textContent, /old/);
    await page.respond('MetaTagger/Items/b/Preview', { token: 'current', addedTags: ['new'] });
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.edit('GeneratedTagPrefix', 'custom');
    assert.equal(page.element('ApplyItemButton').disabled, true);
});

test('an item selected with unsaved settings explains why Apply is unavailable', async () => {
    const page = await readyDashboard();
    await page.edit('GeneratedTagPrefix', 'custom');
    await page.event('ItemSearch', 'keydown', { key: 'Enter' });
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'a', name: 'First' }] });
    await page.activate(page.element('ItemList').children[0]);
    await page.click('PreviewItemButton');
    assert.match(page.element('InspectorFeedback').textContent, /Save settings/);
    assert.equal(page.element('ApplyItemButton').disabled, true);
    assert.equal(page.sent('MetaTagger/Items/a/Preview').length, 0);
});

test('Items and Activity tabs retain browsing context', async () => {
    const page = await readyDashboard();
    await page.go('Items');
    assert.equal(page.element('PanelItems').hidden, false);
    assert.equal(page.element('TabItems').getAttribute('aria-selected'), 'true');
    page.element('ItemSearch').value = 'Dune';
    await page.go('Activity');
    assert.equal(page.element('TabActivity').getAttribute('aria-selected'), 'true');
    await page.go('Items');
    assert.equal(page.element('ItemSearch').value, 'Dune');
    await page.go('Activity');
    assert.equal(page.element('PanelActivity').hidden, false);
});
test('Preview tag removal opens a dedicated destination and lists the selected item tags before confirmation', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { token: 'generation', addedTags: ['new'] });
    await page.click('ClearItemButton');
    assert.equal(page.element('PanelMaintenance').hidden, false);
    assert.equal(page.element('PanelSettings').hidden, true);
    assert.equal(page.element('ConfirmCleanup').disabled, true);
    assert.deepEqual(page.sent('MetaTagger/Cleanup/Preview')[0].body, { itemId: 'movie' });
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    assert.match(page.element('CleanupChanges').textContent, /meta:genre:drama/);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    page.element('ConfirmCleanup').checked = true;
    await page.event('ConfirmCleanup', 'change');
    await page.click('ApplyCleanupButton');
    assert.deepEqual(page.sent('MetaTagger/Cleanup/Apply')[0].body, { token: 'approved-movie' });
});

test('failed and no-change checks permit direct Apply and refresh', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    await page.fail('MetaTagger/Items/movie/Preview');
    assert.match(page.element('InspectorFeedback').textContent, /Could not preview.*Select Check changes first/);
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { addedTags: [], removedTags: [] });
    assert.match(page.element('InspectorFeedback').textContent, /No tags to add or remove/);
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.click('PreviewItemButton');
    await page.edit('GeneratedTagPrefix', 'new');
    await page.respond('MetaTagger/Items/movie/Preview', { token: 'late', addedTags: ['late'] });
    assert.match(page.element('InspectorFeedback').textContent, /Settings changed/);
    assert.equal(page.element('ApplyItemButton').disabled, true);
});

test('Maintenance opens on demand and leaving it invalidates removal approval', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    await confirmCleanup(page);
    assert.equal(page.element('ApplyCleanupButton').disabled, false);
    await page.go('Settings');
    assert.equal(page.element('PanelSettings').hidden, false);
    assert.equal(page.element('ConfirmCleanup').checked, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    assert.match(page.element('CleanupFeedback').textContent, /left Maintenance/);
});

test('a save shows the server field errors on the Tag format card and keeps the draft unsaved', async () => {
    const page = await readyDashboard();
    await page.edit('GeneratedTagPrefix', 'tags');
    await page.edit('ManualTagPrefix', 'TAGS');
    await page.go('Maintenance');
    await page.click('SaveSettingsButton');
    const conflict = 'The generated and manual prefixes must be different.';
    await page.rejectSave([{ Field: 'GeneratedTagPrefix', Message: conflict }, { Field: 'ManualTagPrefix', Message: conflict }]);
    assert.equal(page.element('TagNamespaceErrors').hidden, false);
    assert.equal(page.element('TagNamespaceErrors').textContent, conflict);
    for (const id of ['GeneratedTagPrefix', 'ManualTagPrefix']) {
        assert.equal(page.element(id).getAttribute('aria-invalid'), 'true', id);
        assert.match(page.element(id).getAttribute('aria-describedby'), /TagNamespaceErrors/, id);
    }
    assert.equal(page.element('TagSeparator').getAttribute('aria-invalid'), 'false');
    assert.equal(page.element('PanelSettings').hidden, false, 'an invalid value selects the Settings tab');
    assert.equal(page.element('CardTagFormatBody').hidden, false);
    assert.equal(page.focused(), page.element('TagNamespaceErrors'));
    assert.match(page.element('SettingsFeedback').textContent, /were not saved/);
    assert.equal(page.element('SettingsFeedback').getAttribute('data-feedback-tone'), 'error');
    assert.equal(page.element('SaveBar').hidden, false);
    assert.equal(page.element('GeneratedTagPrefix').value, 'tags');
    assert.equal(page.element('ManualTagPrefix').value, 'TAGS');
});

test('server field errors stay until a later save succeeds', async () => {
    const page = await readyDashboard();
    await page.edit('TagSeparator', '');
    await page.click('SaveSettingsButton');
    await page.rejectSave([{ Field: 'TagSeparator', Message: 'Tag separator must not be empty.' }]);
    await page.edit('TagSeparator', '/');
    assert.equal(page.element('TagNamespaceErrors').hidden, false, 'typing gives no feedback');
    assert.equal(page.element('TagSeparator').getAttribute('aria-invalid'), 'true');
    await page.click('SaveSettingsButton');
    assert.equal(page.sent('MetaTagger/Settings').at(-1).body.Settings.TagSeparator, '/');
    await page.acceptSave();
    assert.equal(page.element('TagNamespaceErrors').hidden, true);
    assert.equal(page.element('TagSeparator').getAttribute('aria-invalid'), 'false');
    assert.doesNotMatch(page.element('TagSeparator').getAttribute('aria-describedby'), /TagNamespaceErrors/);
    assert.equal(page.element('SaveBar').hidden, true);
});

test('the page leaves tag format checks to the server and sends the value as typed', async () => {
    const page = await readyDashboard();
    await page.edit('GeneratedTagPrefix', 'bad prefix');
    assert.equal(page.element('TagNamespaceErrors').hidden, true);
    assert.equal(page.element('GeneratedTagPrefix').getAttribute('aria-invalid'), 'false');
    await page.click('SaveSettingsButton');
    assert.equal(page.request('MetaTagger/Settings').body.Settings.GeneratedTagPrefix, 'bad prefix');
});

test('Inspect groups missing recorded additions inline and refresh removes the explanation', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', {
        token: 'restore', addedTags: ['meta:genre:drama', 'meta:year:2024', 'meta:studio:new'],
        missingRecordedTags: ['meta:genre:drama', 'meta:year:2024'], preservedTags: ['edited-drama']
    });
    const details = page.element('InspectorDetails');
    assert.match(details.children[0].textContent, /Previously recorded tags are missing.*Applying changes will add them again/);
    assert.equal((details.textContent.match(/Applying changes will add them again/g) || []).length, 1);
    assert.match(details.textContent, /Other tags to keep.*edited-drama/);
    assert.equal(page.sent('MetaTagger/RunHandles/Items/movie/Apply').length, 0);
    await page.click('ApplyItemButton');
    await page.respond('MetaTagger/RunHandles/Items/movie/Apply', runningStatus({ RunId: 'item-run', ItemId: 'movie', State: 'Queued' }));
    await page.tick();
    await page.respond('MetaTagger/RunHandles/item-run', runStatus({ RunId: 'item-run', ItemId: 'movie', ScopeLabel: 'One item', Summary: { RunId: 'item-run', WritesApplied: 1 } }));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { ownedTags: ['meta:genre:drama', 'meta:year:2024'] });
    assert.doesNotMatch(details.textContent, /missing|add them again/);
});

test('Inspect identifies absent tags that stay absent with source wording only when supported', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', {
        missingRecordedTags: ['meta:genre:drama', 'earlier:year:2023'], missingTagsWithSourceOff: ['meta:genre:drama']
    });
    const text = page.element('InspectorDetails').textContent;
    assert.match(text, /meta:genre:drama.*source is unchecked.*remain absent.*No action is needed/);
    assert.match(text, /earlier:year:2023.*no longer generated.*remain absent.*No action is needed/);
    assert.equal(page.element('ApplyItemButton').disabled, false);
});

test('selected-item removal explains already absent tags without enabling an empty action', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { missingRecordedTags: ['meta:genre:drama'] });
    await page.click('ClearItemButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupView({
        ItemId: 'movie', Token: null, Summary: { ItemsChanged: 0 }, Changes: [], MissingRecordedTags: ['meta:genre:drama', 'meta:year:2024']
    }));
    assert.match(page.element('CleanupChanges').textContent, /meta:genre:drama.*meta:year:2024.*already absent.*need no removal/);
    assert.equal(page.element('ConfirmCleanup').disabled, true);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
});

for (const mode of ['Remove', 'Keep', 'Preview']) {
    test(`prefix change describes actual ${mode} plan beside existing tag groups`, async () => {
        const page = await readyDashboard();
        await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
        await page.respond('MetaTagger/Items/movie/Preview', {
            token: 'prefix', addedTags: ['new:genre:drama'], generatedTags: ['new:genre:drama'],
            removedTags: mode === 'Remove' ? ['meta:genre:drama'] : [],
            ownedTags: mode === 'Remove' ? [] : ['meta:genre:drama'],
            previewRemovedTags: mode === 'Preview' ? ['meta:genre:drama'] : []
        });
        const groups = page.element('InspectorDetails').children;
        const oldGroup = groups.find(group => group.textContent.includes(mode === 'Remove' ? 'Tags to remove' : mode === 'Preview' ? 'Outdated tags to keep' : 'Plugin tags to keep'));
        assert.match(oldGroup.textContent, mode === 'Remove' ? /previously recorded tag.*Applying changes will remove it/ : /previously recorded tag.*Applying changes will keep it/);
        assert.doesNotMatch(page.element('InspectorDetails').textContent, /missing|rename|replacement/);
    });
}

test('claim warnings follow draft choices while the tag-return warning follows saved tagging state', async () => {
    const page = await readyDashboard();
    assert.equal(page.element('ClaimTagsWarning').hidden, true);
    assert.equal(page.element('TemporaryClaimTagsWarning').hidden, true);
    assert.equal(page.element('CleanupReturnWarning').hidden, false);
    await page.edit('EarlierInstallationChoice', 'Every');
    assert.equal(page.element('ClaimTagsWarning').hidden, false);
    assert.equal(page.element('TemporaryClaimTagsWarning').hidden, true);
    await page.edit('EarlierInstallationChoice', 'Next');
    assert.equal(page.element('ClaimTagsWarning').hidden, true);
    assert.equal(page.element('TemporaryClaimTagsWarning').hidden, false);
    await page.edit('IsEnabled', false);
    assert.equal(page.element('CleanupReturnWarning').hidden, false);
    await page.event('MetaTaggerConfigForm', 'submit');
    await page.acceptSave();
    assert.equal(page.element('CleanupReturnWarning').hidden, true);
    assert.match(page.element('SettingsFeedback').textContent, /Tagging is off/);
    assert.doesNotMatch(page.element('SettingsFeedback').textContent, /Select Check changes first/);
});

test('partial removal reports updated items without claiming all removals succeeded', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    await confirmCleanup(page);
    await page.click('ApplyCleanupButton');
    await page.respond('MetaTagger/Cleanup/Apply', summaryView({ PreviewOnly: false, WritesApplied: 1, Failures: 1,
        Outcome: 'Partial failure', OutcomeLabel: 'Some items failed', Tone: 'error' }));
    assert.match(page.element('CleanupFeedback').textContent, /Items updated: 1.*unfinished removals.*1 failure/);
    assert.doesNotMatch(page.element('CleanupFeedback').textContent, /Removed the previewed plugin tags/);
    assert.equal(page.element('CleanupFeedback').getAttribute('role'), 'alert');
    assert.equal(page.element('CleanupFeedback').getAttribute('data-feedback-tone'), 'error');
});

test('incomplete preview uses a warning and limits its empty-result claim to checked items', async () => {
    const page = dashboard();
    await page.open();
    const summary = { RunId: 'limited', Outcome: 'Budget limited', OutcomeLabel: 'Run limit reached', Tone: 'warning', BudgetLimitReached: true, ItemsScanned: 2 };
    await page.respond('MetaTagger/Preview', reviewView({ Status: 'NoChanges', Tone: 'warning', Changes: [], Summary: summary, Run: {
        RunId: 'limited', Outcome: 'Budget limited', OutcomeLabel: 'Run limit reached', OutcomeTone: 'warning', Tone: 'warning',
        Guidance: ['RunLimitContinue'], Summary: summary
    } }));
    assert.equal(page.element('PreviewContext').getAttribute('data-feedback-tone'), 'warning');
    assert.match(page.element('PreviewContext').textContent, /same settings to continue/);
    assert.match(page.element('PreviewFeedback').textContent, /in the items checked/);
});

test('example distinguishes no selected sources from missing metadata', async () => {
    const page = await readyDashboard();
    await chooseExample(page, { itemId: 'a', name: 'Example', itemType: 'Movie' });
    await page.respond('MetaTagger/Example', { generatedTags: [] });
    assert.match(page.element('ExampleFeedback').textContent, /No metadata sources are selected/);
    await page.edit('EnableGenres', true);
    await page.tick();
    await page.respond('MetaTagger/Example', { generatedTags: [] });
    assert.match(page.element('ExampleFeedback').textContent, /selected sources have no values/);
});

test('item feedback distinguishes blocked settings from protection and clears an error during retry', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { status: 'InvalidSettings', canApply: false, tone: 'error', reason: 'The generated and manual prefixes must be different.' });
    assert.equal(page.element('InspectorFeedback').getAttribute('role'), 'alert');
    assert.equal(page.element('InspectorFeedback').getAttribute('data-feedback-tone'), 'error');
    assert.equal(page.element('ApplyItemButton').disabled, true);
    assert.equal(page.element('ItemApplyHelp').hidden, true);
    await page.click('PreviewItemButton');
    assert.equal(page.element('InspectorFeedback').getAttribute('role'), 'status');
    assert.equal(page.element('InspectorFeedback').getAttribute('data-feedback-tone'), 'neutral');
    assert.match(page.element('InspectorFeedback').textContent, /Checking/);
    await page.respond('MetaTagger/Items/movie/Preview', { status: 'Protected', canApply: false, tone: 'neutral', reason: 'Jellyfin metadata lock protects this item.' });
    assert.equal(page.element('InspectorFeedback').getAttribute('data-feedback-tone'), 'neutral');
    assert.equal(page.element('ApplyItemButton').disabled, true);
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { status: 'Changes', canApply: true, tone: 'neutral', token: 'fresh', addedTags: ['meta:year:2026'] });
    assert.equal(page.element('ItemApplyHelp').hidden, false);
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.edit('EnableGenres', true);
    assert.equal(page.element('ItemApplyHelp').hidden, true);
    assert.equal(page.element('InspectorFeedback').getAttribute('data-feedback-tone'), 'warning');
});

test('run card failures clear on retry and incomplete retained results receive a warning', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'history' })]);
    await page.activate(feedToggle(page, 'history'));
    await page.fail('MetaTagger/Runs/history');
    assert.equal(feedStatus(page, 'history').getAttribute('role'), 'alert');
    assert.equal(feedStatus(page, 'history').getAttribute('data-feedback-tone'), 'error');
    await page.activate(feedRetry(page, 'history'));
    assert.equal(feedStatus(page, 'history').getAttribute('role'), 'status');
    assert.equal(feedStatus(page, 'history').getAttribute('data-feedback-tone'), 'neutral');
    await page.respond('MetaTagger/Runs/history', runView(libraryApply, { RunId: 'history', DetailsTruncated: true }));
    assert.equal(feedStatus(page, 'history').getAttribute('data-feedback-tone'), 'warning');
    assert.match(feedStatus(page, 'history').textContent, /Some item details were not retained/);
    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'history' }), runView(libraryApply, { RunId: 'complete' })]);
    await page.activate(feedToggle(page, 'complete'));
    await page.respond('MetaTagger/Runs/complete', runView(libraryApply, { RunId: 'complete' }));
    assert.equal(feedStatus(page, 'complete').getAttribute('data-feedback-tone'), 'neutral');
});
test('history continuation guidance requires a new approval for cleanup and single-item runs', async () => {
    for (const [operation, label, scope, code, expected] of [
        ['Cleanup apply', 'Remove plugin tags', 'All libraries', 'RunLimitCleanup', /Preview tag removal again, then confirm/],
        ['Apply', 'Apply tag changes', 'One item', 'RunLimitItem', /Refresh the item preview/],
        ['Preview', 'Preview tag changes', 'Selected item types across all libraries', 'RunLimitContinue', /same action with the same settings/]
    ]) {
        const page = await readyDashboard();
        await page.respond('MetaTagger/Runs', [runView({ RunId: 'limited', Operation: operation, OperationLabel: label, ScopeLabel: scope, LibraryPreview: false,
            Outcome: 'Budget limited', OutcomeLabel: 'Run limit reached', OutcomeTone: 'warning', Tone: 'warning', Guidance: [code],
            Summary: { BudgetLimitReached: true } })]);
        assert.match(page.element('OverviewCounts').textContent, expected);
    }
});

test('outdated tags kept by policy stay neutral in Proposed changes, Items, and Earlier activity', async () => {
    const page = dashboard();
    await page.open();
    const outdated = ['meta:year:2025'];
    await page.respond('MetaTagger/Preview', reviewView({ Changes: [previewChange({ PreviewRemovedTags: outdated })] }));
    const review = page.element('PreviewChanges').children[0];
    assert.equal(review.children[1].children.find(child => child.textContent.includes('outdated kept')).getAttribute('data-feedback-tone'), undefined);
    await page.activate(review.children.at(-1));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { status: 'Changes', canApply: true, tone: 'neutral', previewRemovedTags: outdated });
    const inspector = page.element('InspectorDetails').children[0];
    assert.equal(inspector.getAttribute('data-feedback-tone'), undefined);
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'kept' })]);
    await page.go('Activity');
    await page.activate(feedToggle(page, 'kept'));
    await page.respond('MetaTagger/Runs/kept', runView(libraryApply, { RunId: 'kept',
        Items: [runItem({ ItemId: 'movie', Name: 'Movie', AddedTags: [], KeptTags: [], PreviewRemovedTags: outdated })] }));
    const history = feedItems(page, 'kept').children[0].children.find(child => child.textContent.includes('Outdated tags to keep'));
    assert.equal(history.getAttribute('data-feedback-tone'), undefined);
});

test('a failed save stays an error with unsaved settings, then becomes plain loading during retry', async () => {
    const page = await readyDashboard();
    await page.edit('EnableGenres', true);
    assert.equal(page.element('SettingsFeedback').getAttribute('data-feedback-tone'), 'warning');
    assert.match(page.element('SettingsFeedback').textContent, /example uses your unsaved changes/);
    await page.event('MetaTaggerConfigForm', 'submit');
    await page.fail('MetaTagger/Settings');
    assert.equal(page.element('SettingsFeedback').getAttribute('data-feedback-tone'), 'error');
    assert.equal(page.element('SettingsFeedback').getAttribute('role'), 'alert');
    assert.equal(page.element('RunPreviewButton').disabled, true);
    await page.event('MetaTaggerConfigForm', 'submit');
    assert.match(page.element('SettingsFeedback').textContent, /Saving settings/);
    assert.equal(page.element('SettingsFeedback').getAttribute('data-feedback-tone'), 'neutral');
    await page.acceptSave();
    assert.equal(page.element('TaskFeedback').getAttribute('data-feedback-tone'), 'neutral');
});

test('cleanup search errors appear beside search and clear when searching again', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    page.element('CleanupScope').value = 'item';
    await page.event('CleanupScope', 'change');
    page.element('CleanupSearchTerm').value = 'Movie';
    await page.click('CleanupSearchButton');
    await page.fail('MetaTagger/Cleanup/Items');
    assert.equal(page.element('CleanupSearchFeedback').getAttribute('role'), 'alert');
    assert.equal(page.element('CleanupFeedback').getAttribute('data-feedback-tone'), 'neutral');
    await page.click('CleanupSearchButton');
    assert.equal(page.element('CleanupSearchFeedback').getAttribute('data-feedback-tone'), 'neutral');
    await page.respond('MetaTagger/Cleanup/Items', []);
    assert.match(page.element('CleanupSearchFeedback').textContent, /No matching items/);
    assert.equal(page.element('ConfirmCleanup').disabled, true);
});

test('settings example uses error treatment for invalid settings and clears it for recalculation', async () => {
    const page = await readyDashboard();
    await chooseExample(page, { itemId: 'a', name: 'Example', itemType: 'Movie' });
    await page.respond('MetaTagger/Example', { status: 'InvalidSettings', canApply: false, tone: 'error', reason: 'The generated and manual prefixes must be different.' });
    assert.equal(page.element('ExampleFeedback').getAttribute('role'), 'alert');
    await page.edit('EnableGenres', true);
    assert.equal(page.element('ExampleFeedback').getAttribute('data-feedback-tone'), 'neutral');
    await page.tick();
    await page.respond('MetaTagger/Example', { status: 'Changes', canApply: true, tone: 'neutral', generatedTags: ['meta:genre:drama'] });
    assert.equal(page.element('ExampleFeedback').getAttribute('role'), 'status');
    assert.match(page.element('ExampleFeedback').textContent, /including unsaved changes.*Nothing was saved/);
});

test('artwork loads without a stored image flag and falls back from episode to season to series', async () => {
    const page = await readyDashboard();
    await page.event('ItemSearch', 'keydown', { key: 'Enter' });
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'episode', name: 'Pilot', itemType: 'Episode', artworkItemIds: ['episode', 'season', 'series'] }] });
    const artwork = page.element('ItemList').children[0].children[0];
    const [fallback, image] = artwork.children;
    assert.match(artwork.className, /ArtworkEpisode/);
    assert.match(image.src, /Items\/episode\/Images\/Primary/);
    assert.equal(image.hidden, false, 'lazy image stays in layout so the browser requests it');
    image.dispatch('error');
    assert.match(image.src, /Items\/season\/Images\/Primary/);
    image.dispatch('error');
    assert.match(image.src, /Items\/series\/Images\/Primary/);
    image.dispatch('load');
    assert.equal(fallback.hidden, true);
    assert.equal(image.hidden, false);
    image.dispatch('error');
    assert.equal(image.hidden, true);
    assert.equal(fallback.hidden, false);
});

test('preview-result inspection requests artwork immediately and adds parent fallback from inspection', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', reviewView({ Changes: [previewChange({ ItemId: 'episode', ItemName: 'Pilot', ItemType: 'Episode', AddedTags: ['meta:genre:drama'] })] }));
    await page.go('Activity');
    const article = page.element('PreviewChanges').children[0];
    await page.activate(article.children.find(child => child.textContent === 'Preview this item'));
    assert.match(page.element('InspectorArtwork').children[0].children[1].src, /Items\/episode\/Images\/Primary/);
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/episode/Preview', { itemId: 'episode', name: 'Pilot', itemType: 'Episode', artworkItemIds: ['episode', 'season', 'series'], status: 'Up to date' });
    const image = page.element('InspectorArtwork').children[0].children[1];
    image.dispatch('error');
    assert.match(image.src, /Items\/season\/Images\/Primary/);
});

test('series and season navigation restores search and page through breadcrumbs and preserves inspection', async () => {
    const page = await readyDashboard();
    page.element('ItemLibrary').value = 'shows';
    page.element('ItemSearch').value = 'Robin';
    await page.event('ItemSearch', 'keydown', { key: 'Enter' });
    await page.respond('MetaTagger/Items', { totalCount: 30, items: [] });
    await page.click('NextItemsButton');
    const series = { itemId: 'series', name: 'Robin Hood', itemType: 'Series' };
    await page.respond('MetaTagger/Items', { totalCount: 30, items: [series] });
    const entry = page.element('ItemList').children[0];
    await page.activate(entry.children[0]);
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/series/Preview', { status: 'Up to date' });
    await page.activate(entry.children[1]);
    let request = page.request('MetaTagger/Items');
    assert.match(request.kind, /parentId=series/);
    assert.match(request.kind, /libraryId=shows/);
    assert.match(request.kind, /searchTerm=&/);
    assert.match(request.kind, /startIndex=0/);
    request.resolve({ totalCount: 1, items: [{ itemId: 'season', name: 'Season 1', itemType: 'Season' }] });
    await page.event('ItemSearch', 'blur');
    await page.activate(page.element('ItemList').children[0]);
    await page.click('PreviewItemButton');
    request = page.request('MetaTagger/Items');
    assert.match(request.kind, /parentId=season/);
    request.resolve({ totalCount: 1, items: [{ itemId: 'episode', name: 'Pilot', itemType: 'Episode' }] });
    await page.event('ItemSearch', 'blur');
    assert.match(page.element('ItemBreadcrumbs').textContent, /Robin Hood.*Season 1/);
    assert.equal(page.element('InspectorHeading').textContent, 'Robin Hood');
    await page.activate(page.element('ItemBreadcrumbs').children[0]);
    request = page.request('MetaTagger/Items');
    assert.match(request.kind, /searchTerm=Robin/);
    assert.match(request.kind, /startIndex=25/);
    assert.doesNotMatch(request.kind, /parentId=/);
    request.resolve({ totalCount: 30, items: [series] });
    await page.event('ItemSearch', 'blur');
    assert.equal(page.element('ItemList').children[0].children[0].getAttribute('aria-pressed'), 'true');
    await page.event('ItemLibrary', 'change');
    assert.doesNotMatch(page.request('MetaTagger/Items').kind, /parentId=/);
});


test('live item filters search without a button and retry preserves the failed page', async () => {
    const page = await readyDashboard();
    assert.equal(page.element('SearchItemsButton'), undefined);
    assert.equal(page.element('RetryItemsButton').hidden, true);
    page.element('ItemSearch').value = 'Arrival';
    await page.event('ItemSearch', 'input');
    assert.equal(page.sent('MetaTagger/Items').length, 0);
    await page.tick();
    const search = page.request('MetaTagger/Items');
    assert.match(search.kind, /searchTerm=Arrival/);
    search.resolve({ totalCount: 51, items: [{ itemId: 'arrival', name: 'Arrival' }] });
    await page.event('ItemSearch', 'blur');
    await page.click('NextItemsButton');
    const failed = page.request('MetaTagger/Items');
    failed.reject(new Error('Unavailable'));
    await page.event('ItemSearch', 'blur');
    assert.equal(page.element('RetryItemsButton').hidden, false);
    assert.match(page.element('ItemBrowserFeedback').textContent, /could not be loaded/);
    await page.click('RetryItemsButton');
    assert.equal(page.element('RetryItemsButton').hidden, true);
    const retry = page.request('MetaTagger/Items');
    assert.equal(retry.kind, failed.kind);
    retry.resolve({ totalCount: 51, items: [{ itemId: 'arrival', name: 'Arrival' }] });
    await page.event('ItemSearch', 'blur');
    assert.equal(page.element('RetryItemsButton').hidden, true);
    page.element('ItemLibrary').value = 'library-a';
    await page.event('ItemLibrary', 'change');
    const library = page.request('MetaTagger/Items');
    assert.match(library.kind, /libraryId=library-a/);
    assert.match(library.kind, /startIndex=0/);
    library.resolve({ totalCount: 1, items: [{ itemId: 'arrival', name: 'Arrival' }] });
    await page.event('ItemSearch', 'blur');
    page.element('ItemStatus').value = 'Failed';
    await page.event('ItemStatus', 'change');
    assert.equal(page.element('ItemList').children.length, 0);
});


test('proposed tag counts expose feedback tones while the overview heading stays unstyled', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', reviewView({ Changes: [previewChange({ AddedTags: ['meta:year:2026'], RemovedTags: ['meta:year:2025'] })] }));
    const deltas = page.element('PreviewChanges').children[0].children[1].children;
    assert.equal(deltas.find(child => child.textContent === '+1').getAttribute('data-feedback-tone'), 'positive');
    assert.equal(deltas.find(child => child.textContent === '\u22121').getAttribute('data-feedback-tone'), 'negative');
    await page.respond('MetaTagger/Runs', [runView({ RunId: 'finished' })]);
    assert.equal(page.element('OverviewOutcome').getAttribute('data-feedback-tone'), undefined);
    assert.doesNotMatch(markup, /data-tone/);
});

test('cleanup uses the danger variant while remaining disabled until approved', async () => {
    assert.match(markup, /id="ApplyCleanupButton"[^>]*class="[^"]*button-danger[^"]*"[^>]*disabled/);
    const page = await readyDashboard();
    await page.go('Maintenance');
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    await confirmCleanup(page);
    assert.equal(page.element('ApplyCleanupButton').disabled, false);
});

test('proposed and earlier-activity thumbnails share lazy loading and missing-artwork fallback', async () => {
    const page = await readyDashboard();
    const reviewArtwork = page.element('PreviewChanges').children[0].children[0].children[0];
    assert.match(reviewArtwork.children[1].src, /Items\/movie\/Images\/Primary/);
    assert.equal(reviewArtwork.children[1].loading, 'lazy');
    assert.equal(reviewArtwork.children[1].alt, '');
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'recorded' })]);
    await page.activate(feedToggle(page, 'recorded'));
    await page.respond('MetaTagger/Runs/recorded', runView(libraryApply, { RunId: 'recorded', ScopeLabel: 'One item',
        Summary: { ItemsScanned: 1, ItemsChanged: 1, WritesApplied: 0, ItemsSkippedLocked: 2, ItemsSkippedManual: 1, Failures: 0, ItemsRemaining: 4 },
        Items: [runItem({ ItemId: 'movie', Name: 'Movie', ItemType: 'Movie' })] }));
    const artwork = feedItems(page, 'recorded').children[0].children[0].children[0];
    assert.match(artwork.children[1].src, /Items\/movie\/Images\/Primary/);
    artwork.children[1].dispatch('error');
    assert.equal(artwork.children[1].hidden, true);
    assert.equal(artwork.children[0].hidden, false);
    assert.doesNotMatch(feedStatus(page, 'recorded').textContent, /Items checked|Items updated/);
    assert.match(feedStatus(page, 'recorded').textContent, /Preview an item again/);
    assert.deepEqual(feedCounts(page, 'recorded').children.map(pair => pair.children.map(child => child.textContent)),
        [['Scope', 'One item'], ['Items checked', '1'], ['With tag differences', '1'], ['Updated', '0'], ['Skipped for protection', '3'], ['Failures', '0'], ['Remaining', '4']]);
});

test('initial settings expose three sources and keep optional sources collapsed', async () => {
    const primary = markup.slice(markup.indexOf('<legend>Metadata sources</legend>'), markup.indexOf('<details id="MoreSources"'));
    assert.deepEqual([...primary.matchAll(/<input id="(Enable[^\"]+)"/g)].map(match => match[1]),
        ['EnableGenres', 'EnableParentalRating', 'EnableAudioLanguages']);
    const page = await readyDashboard({ EnableGenres: true, EnableParentalRating: true, EnableAudioLanguages: true,
        IncludeMovies: true, IncludeSeries: true, PreviewOnly: true });
    assert.equal(page.element('MoreSources').open, false);
    assert.equal(page.element('AdditionalSourcesCount').textContent, '0 selected');
    assert.equal(page.element('SelectedSources').textContent, 'Genres, Parental rating, Audio languages');
    assert.equal(page.element('ItemTypesSummary').textContent, 'Movies, Series');
});

test('Inspect displays missing source reasons and lookup failures', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', {
        status: 'Failed', canApply: true, tone: 'error', reason: 'Jellyfin could not read this item\'s tracks. No tags changed.',
        sourceExplanations: [
            { source: 'audio-language', status: 'LookupFailed', reason: 'Track lookup failed. Check the server log.' },
            { source: 'subtitle-language', status: 'Disabled', reason: 'This source is off in these settings.' },
            { source: 'genre', status: 'NotChecked', reason: '<b>Not checked</b>' }
        ]
    });
    assert.match(page.element('InspectorDetails').textContent, /Audio languages.*Track lookup failed/);
    assert.match(page.element('InspectorDetails').textContent, /Subtitle languages.*source is off/);
    assert.match(page.element('InspectorDetails').textContent, /<b>Not checked<\/b>/);
    assert.equal(page.element('InspectorFeedback').getAttribute('data-feedback-tone'), 'error');
    assert.equal(page.element('ApplyItemButton').disabled, false);
});

test('Settings example shows recorded mappings and reasons for sources without tags', async () => {
    const page = await readyDashboard();
    await chooseExample(page, { itemId: 'a', name: 'Example', itemType: 'Movie' });
    await page.respond('MetaTagger/Example', { generatedTags: ['meta:audio-language:eng', 'meta:audio-language:spa'],
        sources: [{ tag: 'meta:audio-language:eng', source: 'audio-language', values: ['eng', ' ENG '] }],
        sourceExplanations: [
            { source: 'audio-language', status: 'Generated', reason: 'Generated tags from recorded tracks.', tags: ['meta:audio-language:eng', 'meta:audio-language:spa'] },
            { source: 'subtitle-language', status: 'NoRecordedLanguage', reason: 'Blank and undetermined codes do not produce tags.' },
            { source: 'genre', status: 'MissingData', reason: 'No usable values are recorded for this source.' }
        ] });
    assert.match(page.element('ExampleTags').textContent, /meta:audio-language:eng.*meta:audio-language:spa/);
    assert.match(page.element('ExampleTags').textContent, /Subtitle languages.*Blank and undetermined/);
    assert.match(page.element('ExampleTags').textContent, /Genres.*No usable values/);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});

test('Earlier activity displays source explanations from the recorded run', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView({ RunId: 'sources', LibraryPreview: false })]);
    await page.activate(feedToggle(page, 'sources'));
    await page.respond('MetaTagger/Runs/sources', runView({ RunId: 'sources', LibraryPreview: false, Items: [
        runItem({ Name: 'Series', ItemType: 'Series', Outcome: 'Up to date', OutcomeLabel: 'No tag differences', OutcomeTone: 'positive', AddedTags: [],
            SourceExplanations: [{ Source: 'audio-language', Status: 'NoItemTracks',
                Reason: 'This series has no tracks of its own. Episode languages are not combined onto the series.' }] })
    ] }));
    assert.match(feedItems(page, 'sources').textContent, /Audio languages.*series has no tracks.*Episode languages are not combined/);
    assert.equal(page.sent('MetaTagger/RunHandles/Items/movie/Apply').length, 0);
});
test('direct library Apply starts once without a check or save', async () => {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    await page.click('RunApplyButton');
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 1);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
    assert.equal(page.sent('MetaTagger/Items/movie/Preview').length, 0);
});

test('save and Apply submits its draft first and preserves later edits', async () => {
    const page = await readyDashboard();
    await page.edit('GeneratedTagPrefix', 'submitted');
    await page.click('SaveApplyButton');
    await page.click('SaveApplyButton');
    assert.equal(page.sent('MetaTagger/Settings')[0].body.Settings.GeneratedTagPrefix, 'submitted');
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 0);
    await page.edit('GeneratedTagPrefix', 'later');
    await page.acceptSave();
    assert.equal(page.element('GeneratedTagPrefix').value, 'later');
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 1);
    assert.equal(page.sent('MetaTagger/Settings').length, 1);
});

for (const invalidBudget of ['-1', '1.5']) {
    test('save and Apply rejects invalid write budget ' + invalidBudget + ' and accepts its correction', async () => {
        const page = await readyDashboard();
        await page.edit('MaxWritesPerRun', invalidBudget);
        await page.click('SaveApplyButton');
        assert.equal(page.sent('MetaTagger/Settings').length, 0, 'invalid settings must not start a save');
        assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 0);
        assert.equal(page.element('MaxWritesPerRun').value, invalidBudget);
        assert.equal(page.element('CardLimitsBody').hidden, false);
        assert.equal(page.focused(), page.element('MaxWritesPerRun'));

        await page.edit('MaxWritesPerRun', '25');
        await page.click('SaveApplyButton');
        assert.equal(page.sent('MetaTagger/Settings')[0].body.Settings.MaxWritesPerRun, 25);
        await page.acceptSave();
        assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 1);
    });
}

test('a failed save prevents save-and-Apply from launching generation', async () => {
    const page = await readyDashboard();
    await page.click('SaveApplyButton');
    await page.fail('MetaTagger/Settings');
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 0);
    assert.match(page.element('SettingsFeedback').textContent, /could not be saved/);
});


test('token-free item checks describe proposed changes without claiming no changes', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    await page.respond('MetaTagger/Items/movie/Preview', { status: 'Changes', addedTags: ['meta:genre:drama'] });
    assert.match(page.element('InspectorFeedback').textContent, /Proposed tag changes/);
    assert.doesNotMatch(page.element('InspectorFeedback').textContent, /No tags to add or remove/);
    assert.equal(page.element('ItemApplyHelp').hidden, false);
});


test('direct item Apply needs no check and can cancel its queued run', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    assert.equal(page.sent('MetaTagger/Items/movie/Preview').length, 0);
    assert.equal(page.element('ApplyItemButton').disabled, false);
    await page.click('ApplyItemButton');
    await page.click('ApplyItemButton');
    assert.equal(page.sent('MetaTagger/RunHandles/Items/movie/Apply').length, 1);
    await page.respond('MetaTagger/RunHandles/Items/movie/Apply', runningStatus({ RunId: 'queued', ItemId: 'movie', State: 'Queued' }));
    assert.match(page.element('ItemRunFeedback').textContent, /Waiting for another run/);
    await page.click('StopItemButton');
    await page.respond('MetaTagger/RunHandles/queued', undefined);
    await page.tick();
    await page.respond('MetaTagger/RunHandles/queued', runStatus({ RunId: 'queued', ItemId: 'movie', State: 'Cancelled', ScopeLabel: 'One item', WritesApplied: 0,
        Summary: { RunId: 'queued', Outcome: 'Cancelled', OutcomeLabel: 'Stopped', Tone: 'warning', WritesApplied: 0 } }));
    assert.match(page.element('ItemRunFeedback').textContent, /Stopped.*Items updated: 0/);
    assert.equal(page.element('StopItemButton').disabled, true);
    assert.equal(page.element('ApplyItemButton').disabled, false);
});

test('Apply ignores an obsolete check and keeps its lifecycle through draft edits', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('PreviewItemButton');
    const oldCheck = page.request('MetaTagger/Items/movie/Preview');
    await page.click('ApplyItemButton');
    await page.edit('GeneratedTagPrefix', 'draft');
    await page.respond('MetaTagger/RunHandles/Items/movie/Apply', runningStatus({ RunId: 'current', ItemId: 'movie' }));
    oldCheck.resolve({ status: 'Changes', addedTags: ['obsolete'] });
    await page.tick();
    assert.doesNotMatch(page.element('InspectorDetails').textContent, /obsolete/);
    await page.respond('MetaTagger/RunHandles/current', runStatus({ RunId: 'current', ItemId: 'movie', ScopeLabel: 'One item', Summary: { RunId: 'current', WritesApplied: 1 } }));
    assert.match(page.element('ItemRunFeedback').textContent, /Items updated: 1/);
    assert.equal(page.element('GeneratedTagPrefix').value, 'draft');
    assert.equal(page.element('ApplyItemButton').disabled, true);
});


test('reopening recovers a queued item run and obsolete start responses cannot replace it', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('ApplyItemButton');
    const obsoleteStart = page.request('MetaTagger/RunHandles/Items/movie/Apply');
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', runningStatus({ RunId: 'recovered', ItemId: 'movie', State: 'Queued' }));
    await page.respond('load-settings', { IsEnabled: true, GeneratedTagPrefix: 'meta', ManualTagPrefix: 'manual', TagSeparator: ':' });
    obsoleteStart.resolve(runningStatus({ RunId: 'obsolete', ItemId: 'movie' }));
    await page.tick();
    assert.equal(page.sent('MetaTagger/RunHandles/recovered').length, 1);
    assert.equal(page.sent('MetaTagger/RunHandles/obsolete').length, 0);
    assert.equal(page.element('StopItemButton').disabled, false);
});

test('an uncertain item start recovers server status before allowing retry', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('ApplyItemButton');
    await page.fail('MetaTagger/RunHandles/Items/movie/Apply');
    assert.equal(page.element('ApplyItemButton').disabled, true);
    await page.respond('MetaTagger/RunHandles/Current', null);
    assert.match(page.element('ItemRunFeedback').textContent, /retry Apply/);
    assert.equal(page.element('ApplyItemButton').disabled, false);
});


test('save and Apply survives draft edits during post-save launch', async () => {
    const page = await readyDashboard();
    await page.click('SaveApplyButton');
    await page.acceptSave();
    await page.edit('GeneratedTagPrefix', 'later');
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 1);
    assert.equal(page.element('GeneratedTagPrefix').value, 'later');
});

test('library Apply renders uncertain writes from the handle after checkpoint failure', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', []);
    await page.click('RunApplyButton');
    await page.respond('MetaTagger/RunHandles/Apply', applying);
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', runStatus({ RunId: 'saved', State: 'Uncertain', Guidance: ['Uncertain'],
        Summary: { RunId: 'saved', Outcome: 'Uncertain', OutcomeLabel: 'Update not confirmed', Tone: 'error', WritesApplied: 1 } }));
    assert.match(page.element('TaskFeedback').textContent, /Items updated: 1/);
    assert.match(page.element('TaskFeedback').textContent, /could not be confirmed/);
    assert.equal(page.element('TaskFeedback').getAttribute('data-feedback-tone'), 'error');
});

test('Save and Apply cannot silently save during a pending or running library check', async () => {
    const page = await readyDashboard();
    await page.click('RunPreviewButton');
    assert.equal(page.element('SaveApplyButton').disabled, true);
    await page.click('SaveApplyButton');
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
    await page.respond('MetaTagger/RunHandles/Preview', checking);
    await page.tick();
    assert.equal(page.element('SaveApplyButton').disabled, true);
    assert.match(page.element('SaveApplyFeedback').textContent, /Wait for the current run/);
});

test('Save and Apply waits for the current run while an item run starts and runs', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('ApplyItemButton');
    assert.equal(page.element('SaveApplyButton').disabled, true);
    assert.match(page.element('SaveApplyFeedback').textContent, /current run/i);
    assert.doesNotMatch(page.element('SaveApplyFeedback').textContent, /library/i);
    await page.respond('MetaTagger/RunHandles/Items/movie/Apply', runningStatus({ RunId: 'run', ItemId: 'movie' }));
    assert.equal(page.element('SaveApplyButton').disabled, true);
    assert.match(page.element('SaveApplyFeedback').textContent, /current run/i);
    assert.doesNotMatch(page.element('SaveApplyFeedback').textContent, /library/i);
    await page.tick();
    await page.respond('MetaTagger/RunHandles/run', runStatus({ RunId: 'run', ItemId: 'movie', ScopeLabel: 'One item', Summary: { RunId: 'run', WritesApplied: 1 } }));
    assert.equal(page.element('SaveApplyButton').disabled, false);
    assert.equal(page.element('SaveApplyFeedback').textContent, '');
});

test('a late Stop failure cannot overwrite confirmed item writes', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('ApplyItemButton');
    await page.respond('MetaTagger/RunHandles/Items/movie/Apply', runningStatus({ RunId: 'run', ItemId: 'movie' }));
    await page.click('StopItemButton');
    const stop = page.request('MetaTagger/RunHandles/run');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/run', runStatus({ RunId: 'run', ItemId: 'movie', ScopeLabel: 'One item', Summary: { RunId: 'run', WritesApplied: 1 } }));
    stop.reject(new Error('delayed stop failure'));
    await page.event('StopItemButton', 'blur');
    assert.match(page.element('ItemRunFeedback').textContent, /Items updated: 1/);
    assert.equal(page.element('ItemRunFeedback').getAttribute('data-feedback-tone'), 'neutral');
});

test('a late library Stop failure cannot overwrite confirmed Apply writes', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', []);
    await page.click('RunApplyButton');
    await page.respond('MetaTagger/RunHandles/Apply', applying);
    await page.click('StopPreviewButton');
    const stop = page.request('MetaTagger/RunHandles/saved');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', applied);
    await page.respond('MetaTagger/Runs', [savedRun]);
    stop.reject(new Error('delayed stop failure'));
    await page.event('StopPreviewButton', 'blur');
    assert.match(page.element('TaskFeedback').textContent, /Items updated: 1/);
    assert.equal(page.element('TaskFeedback').getAttribute('data-feedback-tone'), 'neutral');
});

test('an obsolete library result failure cannot mark a newer run as failed', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', []);
    await page.click('RunApplyButton');
    await page.respond('MetaTagger/RunHandles/Apply', applying);
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', applied);
    const result = page.request('MetaTagger/Runs');
    await page.click('RunApplyButton');
    result.reject(new Error('obsolete result failure'));
    await page.event('RunApplyButton', 'blur');
    assert.match(page.element('TaskFeedback').textContent, /Starting Apply/);
    assert.notEqual(page.element('TaskFeedback').getAttribute('data-feedback-tone'), 'error');
});

test('cooldown skips show no generation and explain eligibility in the latest run and Earlier activity', async () => {
    const page = await readyDashboard();
    const skip = runView({ RunId: 'cooldown', Operation: 'Automatic run', OperationLabel: 'Automatic run', Outcome: 'Skipped: cooldown',
        OutcomeLabel: 'Skipped: cooldown', OutcomeTone: 'neutral', Tone: 'neutral', Invocation: 'PostScan', LibraryPreview: false,
        Guidance: ['CooldownSkipped'], Summary: { ItemsScanned: 0, WritesApplied: 0 } });
    await page.respond('MetaTagger/Runs', [skip]);
    assert.match(page.element('OverviewOutcome').textContent, /Automatic run.*Skipped: cooldown/);
    assert.match(page.element('OverviewCounts').textContent, /No items checked or tags changed/);
    assert.match(page.element('OverviewCounts').textContent, /next library scan/);
    await page.activate(feedToggle(page, 'cooldown'));
    await page.respond('MetaTagger/Runs/cooldown', skip);
    assert.match(feedStatus(page, 'cooldown').textContent, /No items checked or tags changed/);
});
test('lost library Apply response recovers the current run without allowing duplicate starts', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', []);
    await page.click('RunApplyButton');
    await page.fail('MetaTagger/RunHandles/Apply');
    assert.equal(page.element('RunApplyButton').disabled, true);
    await page.click('RunApplyButton');
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 1);
    await page.respond('MetaTagger/RunHandles/Current', { ...applying, ItemsScanned: 25 });
    assert.match(page.element('TaskFeedback').textContent, /Applying tags.*25/);
    assert.equal(page.element('StopPreviewButton').disabled, false);
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', applied);
    await page.respond('MetaTagger/Runs', [savedRun]);
    assert.match(page.element('TaskFeedback').textContent, /Items updated: 1/);
});

test('unconfirmed library launch permits deliberate retry after finding no current run', async () => {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    await page.fail('MetaTagger/RunHandles/Apply');
    await page.respond('MetaTagger/RunHandles/Current', null);
    assert.match(page.element('TaskFeedback').textContent, /Check Earlier activity/);
    assert.equal(page.element('RunApplyButton').disabled, false);
    await page.click('RunApplyButton');
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 2);
});

for (const staleResult of ['success', 'failure']) {
    test('a stale Check ' + staleResult + ' cannot replace a newer Apply lifecycle', async () => {
        const page = await readyDashboard();
        await page.click('RunPreviewButton');
        await page.respond('MetaTagger/RunHandles/Preview', checking);
        await page.tick();
        await page.respond('MetaTagger/RunHandles/check', checked);
        const oldCheck = page.request('MetaTagger/Preview');
        await page.click('RunApplyButton');
        await page.respond('MetaTagger/RunHandles/Apply', applying);
        const currentFeedback = page.element('TaskFeedback').textContent;
        assert.match(currentFeedback, /Applying tags/);
        if (staleResult === 'success') {
            const summary = { RunId: 'check', LastRunUtc: '2026-10-03T12:00:01Z' };
            oldCheck.resolve(reviewView({ Status: 'NoChanges', Changes: [], Summary: summary, Run: { RunId: 'check', Summary: summary } }));
        } else {
            oldCheck.reject(new Error('Delayed Check failure'));
        }
        await page.event('RunApplyButton', 'blur');
        assert.equal(page.element('TaskFeedback').textContent, currentFeedback);
        assert.equal(page.element('TaskFeedback').getAttribute('data-feedback-tone'), 'neutral');
        assert.equal(page.element('PanelReview').hidden, false);
        assert.equal(page.element('RunApplyButton').disabled, true);
        assert.equal(page.element('StopPreviewButton').disabled, false);
        await page.tick();
        await page.respond('MetaTagger/RunHandles/saved', { ...applying, ItemsScanned: 25 });
        assert.match(page.element('TaskFeedback').textContent, /Applying tags.*25/);
    });
}

test('Earlier activity shows recorded rules and coverage and separates confirmed writes from proposals and unconfirmed attempts', async () => {
    const page = await readyDashboard();
    const stopped = { RunId: 'immutable', Outcome: 'Cancelled', OutcomeLabel: 'Stopped', OutcomeTone: 'warning', Tone: 'error',
        Incomplete: 'Stopped', Summary: { Failures: 1 } };
    await page.respond('MetaTagger/Runs', [runView(libraryApply, stopped)]);
    await page.activate(feedToggle(page, 'immutable'));
    await page.respond('MetaTagger/Runs/immutable', runView(libraryApply, stopped, { Invocation: 'ApplyTask', ItemTypes: ['Movie'],
        StartedUtc: '2026-10-04T01:00:00Z', EndedUtc: '2026-10-04T01:01:00Z', ConfigurationRevision: 'recorded-revision',
        RecordedRules: { 'Generated tag prefix': 'recorded', 'Genres': 'On', 'Item limit': '2' },
        Summary: { PreviewOnly: false, BackfillAuthorization: 'SelectedTypes', AuthorizedItemTypes: ['Movie'],
            ItemsScanned: 2, ItemsProcessed: 2, ItemsRemaining: 8, WritesApplied: 1, Failures: 1 },
        Items: [
            runItem({ Name: 'Confirmed', Outcome: 'Applied', OutcomeLabel: 'Updated', OutcomeTone: 'positive',
                WriteLabel: 'Tag update confirmed. Plugin tag records confirmed.', TagChanges: 'Saved',
                AddedTags: ['recorded:genre:drama'], RemovedTags: ['recorded:year:2023'], KeptTags: ['Favorites'], SourceExplanations: [] }),
            runItem({ Name: 'Failed attempt', Outcome: 'Failed', OutcomeLabel: 'Failed', OutcomeTone: 'negative',
                WriteLabel: 'Tag update attempted; completion unconfirmed. Inspect the item before retrying.', TagChanges: 'Attempted',
                AddedTags: ['recorded:genre:comedy'], KeptTags: ['manual:keep'], SourceExplanations: [] })
        ] }));
    const [metadata, rules] = feedRunDetails(page, 'immutable');
    assert.match(metadata.textContent, /ApplyTask.*Movie.*recorded-revision/);
    assert.match(metadata.textContent, /SelectedTypes.*Movie.*permission.*completed processing/);
    assert.match(rules.textContent, /Generated tag prefixrecordedGenresOnItem limit2/);
    assert.match(feedItems(page, 'immutable').children[0].textContent, /Tag update confirmed.*tag records confirmed.*Tags added.*Tags removed.*Tags kept.*Favorites/);
    assert.match(feedItems(page, 'immutable').children[1].textContent, /completion unconfirmed.*Attempted tags to add.*recorded:genre:comedy.*Tags kept in the plan.*manual:keep/);
    await page.go('Settings');
    await page.edit('GeneratedTagPrefix', 'later');
    assert.match(feedRunDetails(page, 'immutable')[1].textContent, /Generated tag prefixrecorded/);
    assert.equal(page.element('ApplyItemButton').disabled, true);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
});
test('Earlier activity details remain independent of edits while loading and disclose older and failed publication details', async () => {
    const page = await readyDashboard();
    const older = { RunId: 'old', LibraryPreview: false };
    await page.respond('MetaTagger/Runs', [runView(older)]);
    await page.activate(feedToggle(page, 'old'));
    await page.go('Settings');
    await page.edit('EnableGenres', false);
    await page.go('Activity');
    page.request('MetaTagger/Runs/old'); // The read started before leaving Activity was abandoned.
    await page.respond('MetaTagger/Runs/old', runView({ ...older, DetailVersion: 0, RecordedRules: undefined,
        Items: [runItem({ Name: 'Older proposal', WriteLabel: 'Write confirmation detail is unavailable for this older item result.' })] }));
    assert.match(feedStatus(page, 'old').textContent, /older run lacks recorded rules/);
    assert.match(feedRunDetails(page, 'old')[1].textContent, /Current settings cannot explain historical results/);
    assert.match(feedItems(page, 'old').textContent, /Older proposal.*confirmation detail is unavailable/);
    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [runView(older), runView({ RunId: 'failed-publish', LibraryPreview: false })]);
    await page.activate(feedToggle(page, 'failed-publish'));
    assert.equal(feedRunDetails(page, 'failed-publish'), undefined);
    await page.respond('MetaTagger/Runs/failed-publish', runView({ RunId: 'failed-publish', LibraryPreview: false, DetailsAvailable: false,
        DetailsUnavailableReason: 'Item details could not be published.', Items: [runItem({ Name: 'Stale success' })] }));
    assert.match(feedStatus(page, 'failed-publish').textContent, /unavailable.*could not be published/);
    assert.equal(feedItems(page, 'failed-publish').textContent, '');
    assert.equal(page.sent('MetaTagger/RunHandles/Items/old/Apply').length, 0);
});
test('a finished Apply opens its retained saved outcomes and artwork in Earlier activity with recoverable detail loading', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', []);
    await page.click('RunApplyButton');
    await page.respond('MetaTagger/RunHandles/Apply', applying);
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', applied);
    const run = runView(savedRun, { Outcome: 'Partial failure', OutcomeLabel: 'Some items failed', OutcomeTone: 'negative', Tone: 'error',
        Incomplete: 'Incomplete', Guidance: ['PartialFailure'], Summary: { Failures: 1 } });
    await page.respond('MetaTagger/Runs', [run]);
    assert.equal(feedToggle(page, 'saved').getAttribute('aria-expanded'), 'true');
    await page.fail('MetaTagger/Runs/saved');
    assert.match(feedStatus(page, 'saved').textContent, /unavailable/);
    await page.activate(feedRetry(page, 'saved'));
    await page.respond('MetaTagger/Runs/saved', runView({ ...run, DetailsTruncated: true, Items: [
        runItem({ ItemId: 'episode', Name: 'Saved episode', ItemType: 'Episode', Outcome: 'Applied', OutcomeLabel: 'Updated', OutcomeTone: 'positive',
            WriteLabel: 'Tag update confirmed.', TagChanges: 'Saved', AddedTags: ['meta:genre:drama'] }),
        runItem({ ItemId: 'failed', Name: 'Failed movie', Outcome: 'Failed', OutcomeLabel: 'Failed', OutcomeTone: 'negative',
            WriteLabel: 'Tag update attempted; completion unconfirmed. Inspect the item before retrying.', TagChanges: 'Attempted', AddedTags: ['meta:genre:comedy'] })
    ] }));
    assert.equal(page.element('PanelActivity').hidden, false);
    assert.match(feedCard(page, 'saved').textContent, /Some items failed.*Items updated: 1.*Some item details were not retained/);
    assert.match(feedItems(page, 'saved').textContent, /Saved episode.*Tag update confirmed.*Tags added.*Failed movie.*completion unconfirmed.*Attempted tags to add/);
    // Run item views carry no parent artwork, so a missing episode image falls back to the type label.
    const image = feedItems(page, 'saved').children[0].children[0].children[0].children[1];
    assert.equal(image.loading, 'lazy');
    assert.match(image.src, /Items\/episode\/Images\/Primary/);
    image.dispatch('error');
    assert.equal(image.hidden, true);
    assert.match(feedItems(page, 'saved').textContent, /Saved episode/);
});
test('leaving Settings rejects a pending example response and returning recalculates', async () => {
    const page = await readyDashboard();
    await chooseExample(page, { itemId: 'movie', name: 'Example', itemType: 'Movie' });
    const old = page.request('MetaTagger/Example');
    await page.go('Activity');
    old.resolve({ generatedTags: ['obsolete'] });
    await page.event('ExampleSearch', 'blur');
    assert.doesNotMatch(page.element('ExampleTags').textContent, /obsolete/);
    await page.go('Settings');
    await page.tick();
    assert.equal(page.request('MetaTagger/Example').body.itemId, 'movie');
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});

for (const obsoleteOutcome of ['success', 'failure']) {
    for (const obsoleteArrival of ['closed', 'loading', 'results']) {
        test('reopening the page retries pending Apply details and rejects old session ' + obsoleteOutcome + ' during ' + obsoleteArrival, async () => {
            const page = await readyDashboard();
            await page.respond('MetaTagger/Runs', []);
            await page.click('RunApplyButton');
            await page.respond('MetaTagger/RunHandles/Apply', applying);
            await page.tick();
            await page.respond('MetaTagger/RunHandles/saved', applied);
            const run = savedRun;
            await page.respond('MetaTagger/Runs', [run]);
            const old = page.request('MetaTagger/Runs/saved');
            const reopen = async () => {
                await page.open();
                await page.respond('MetaTagger/Preview', noReview);
                await page.respond('MetaTagger/Runs', [run]);
            };
            await page.event('MetaTaggerConfigPage', 'pagehide');
            if (obsoleteArrival !== 'closed') await reopen();
            const confirmed = { WriteLabel: 'Tag update confirmed.', TagChanges: 'Saved' };
            const current = runView({ ...run, Items: [runItem({ ...confirmed, Name: 'Saved result' })] });
            if (obsoleteArrival === 'results') await page.respond('MetaTagger/Runs/saved', current);
            if (obsoleteOutcome === 'success') old.resolve(runView({ ...run, Items: [runItem({ ...confirmed, Name: 'Obsolete response' })] }));
            else old.reject(new Error('Obsolete detail failure'));
            await page.event('RunFeed', 'blur');
            if (obsoleteArrival === 'closed') await reopen();
            assert.doesNotMatch(feedBody(page, 'saved').textContent, /Obsolete/);
            if (obsoleteArrival === 'results') assert.match(feedItems(page, 'saved').textContent, /Saved result.*Tag update confirmed/);
            else assert.match(feedStatus(page, 'saved').textContent, /Loading recorded details/);
            assert.equal(feedRetry(page, 'saved'), undefined);
            assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 1);
            assert.equal(page.sent('MetaTagger/Runs/saved').length, 2);
            if (obsoleteArrival !== 'results') await page.respond('MetaTagger/Runs/saved', current);
            assert.match(feedItems(page, 'saved').textContent, /Saved result.*Tag update confirmed/);
            assert.equal(page.sent('MetaTagger/RunHandles/Items/movie/Apply').length, 0);
            assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 1);
        });
    }
}

test('an Earlier activity card opens its retained snapshot with lazy artwork and never starts removal', async () => {
    const page = await readyDashboard();
    const failure = { ...libraryApply, RunId: 'past-failure', Outcome: 'Failed', OutcomeLabel: 'Failed', OutcomeTone: 'negative', Tone: 'error',
        Incomplete: 'Incomplete', Guidance: ['Failed'] };
    await page.respond('MetaTagger/Runs', [runView(failure)]);
    await page.activate(feedToggle(page, 'past-failure'));
    assert.equal(page.focused(), feedToggle(page, 'past-failure'));
    await page.respond('MetaTagger/Runs/past-failure', runView({ ...failure, Items: [runItem({ ItemId: 'movie', Name: 'Past failure',
        Outcome: 'Failed', OutcomeLabel: 'Failed', OutcomeTone: 'negative', Reason: 'Metadata unavailable', AddedTags: [] })] }));
    assert.match(feedItems(page, 'past-failure').textContent, /Past failure.*Metadata unavailable/);
    assert.equal(feedItems(page, 'past-failure').children[0].children[0].children[0].children[1].loading, 'lazy');
    assert.equal(page.focused(), feedToggle(page, 'past-failure'));
    assert.equal(page.sent('MetaTagger/Cleanup/Preview').length, 0);
});
const readLifecycleViews = {
    async preview() {
        const page = dashboard();
        await page.open();
        let history = page.request('MetaTagger/Runs');
        return {
            request: () => page.request('MetaTagger/Preview'),
            close: () => page.event('MetaTaggerConfigPage', 'pagehide'),
            async reopen() { await page.open(); history = page.request('MetaTagger/Runs'); },
            retry: () => page.click('RefreshPreviewButton'),
            flush: () => page.event('PreviewFeedback', 'blur'),
            obsoleteResponse: { ...preview, Changes: [{ ...preview.Changes[0], ItemName: 'Obsolete result', AddedTags: ['old'] }] },
            currentResponse: reviewView({ Status: 'NoChanges', Changes: [] }),
            assertClosed() {
                assert.equal(page.element('RefreshPreviewButton').disabled, true);
                assert.equal(page.element('PreviewChanges').children.length, 0);
                assert.doesNotMatch(page.element('PreviewFeedback').textContent, /could not/);
            },
            assertLoading() {
                assert.match(page.element('PreviewFeedback').textContent, /Loading latest preview/);
                assert.equal(page.element('RefreshPreviewButton').disabled, true);
                assert.equal(page.element('PreviewChanges').children.length, 0);
            },
            async assertFailure() {
                history.resolve([]);
                await page.event('PreviewFeedback', 'blur');
                assert.match(page.element('PreviewFeedback').textContent, /could not be loaded/);
                assert.equal(page.element('RefreshPreviewButton').disabled, false);
            },
            assertResults() {
                assert.match(page.element('PreviewFeedback').textContent, /No tag differences found/);
                assert.equal(page.element('PreviewChanges').children.length, 0);
                assert.equal(page.element('RefreshPreviewButton').disabled, false);
            },
            assertWrites: () => assertNoReadWrites(page)
        };
    },
    async example() {
        const page = await readyDashboard();
        await chooseExample(page, { itemId: 'movie', name: 'Example', itemType: 'Movie' });
        return {
            request: () => page.request('MetaTagger/Example'),
            async replace() { await page.edit('GeneratedTagPrefix', 'current'); await page.tick(); },
            close: () => page.go('Activity'),
            async reopen() { await page.go('Settings'); await page.tick(); },
            async retry() { await page.click('ExampleRefresh'); await page.tick(); },
            flush: () => page.event('ExampleTags', 'blur'),
            obsoleteResponse: { generatedTags: ['Obsolete result'] },
            currentResponse: { generatedTags: ['Current result'] },
            assertClosed() {
                assert.equal(page.element('PanelSettings').hidden, true);
                assert.doesNotMatch(page.element('ExampleTags').textContent, /Obsolete/);
                assert.doesNotMatch(page.element('ExampleFeedback').textContent, /Could not/);
            },
            assertLoading() {
                assert.match(page.element('ExampleFeedback').textContent, /Calculating tags/);
                assert.doesNotMatch(page.element('ExampleTags').textContent, /Obsolete/);
            },
            assertFailure() {
                assert.match(page.element('ExampleFeedback').textContent, /Could not read/);
                assert.equal(page.element('ExampleRefresh').disabled, false);
            },
            assertResults() {
                assert.match(page.element('ExampleTags').textContent, /Current result/);
                assert.doesNotMatch(page.element('ExampleTags').textContent, /Obsolete/);
                assert.match(page.element('ExampleFeedback').textContent, /Nothing was saved/);
            },
            assertWrites: () => assertNoReadWrites(page)
        };
    },
    async maintenance() {
        const page = await readyDashboard();
        await page.go('Maintenance');
        await page.click('PreviewCleanupButton');
        await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
        await confirmCleanup(page);
        await page.click('PreviewCleanupButton'); // A new read consumes the earlier confirmation.
        return {
            request: () => page.request('MetaTagger/Cleanup/Preview'),
            close: () => page.go('Activity'),
            async reopen() { await page.go('Maintenance'); await page.click('PreviewCleanupButton'); },
            retry: () => page.click('PreviewCleanupButton'),
            flush: () => page.event('CleanupFeedback', 'blur'),
            obsoleteResponse: { ...cleanupPreview, Changes: [{ ...cleanupPreview.Changes[0], ItemName: 'Obsolete result', RemovedTags: ['old'] }] },
            currentResponse: { ...cleanupPreview, Token: 'current-token', Changes: [{ ...cleanupPreview.Changes[0], ItemName: 'Current result', RemovedTags: ['current'] }] },
            assertClosed() {
                assert.equal(page.element('PanelMaintenance').hidden, true);
                assert.equal(page.element('CleanupChanges').children.length, 0);
                assert.equal(page.element('ConfirmCleanup').disabled, true);
                assert.equal(page.element('ApplyCleanupButton').disabled, true);
                assert.match(page.element('CleanupFeedback').textContent, /You left Maintenance/);
            },
            assertLoading() {
                assert.match(page.element('CleanupFeedback').textContent, /Finding plugin tags/);
                assert.equal(page.element('PreviewCleanupButton').disabled, true);
                assert.equal(page.element('ConfirmCleanup').disabled, true);
                assert.equal(page.element('ApplyCleanupButton').disabled, true);
                assert.equal(page.element('ConfirmCleanup').checked, false);
                assert.equal(page.element('CleanupChanges').children.length, 0);
            },
            assertFailure() {
                assert.match(page.element('CleanupFeedback').textContent, /Tag removal preview failed/);
                assert.equal(page.element('PreviewCleanupButton').disabled, false);
                assert.equal(page.element('ConfirmCleanup').disabled, true);
            },
            assertResults() {
                assert.match(page.element('CleanupChanges').textContent, /Current result/);
                assert.doesNotMatch(page.element('CleanupChanges').textContent, /Obsolete/);
                assert.match(page.element('CleanupFeedback').textContent, /No tags were changed/);
                assert.equal(page.element('PreviewCleanupButton').disabled, false);
                assert.equal(page.element('ConfirmCleanup').disabled, false);
                assert.equal(page.element('ConfirmCleanup').checked, false);
                assert.equal(page.element('ApplyCleanupButton').disabled, true);
            },
            assertWrites: () => assertNoReadWrites(page)
        };
    },
    async browsing() {
        const page = await readyDashboard();
        await page.go('Items');
        await page.respond('MetaTagger/Items', { items: [{ itemId: 'original', name: 'Original' }], totalCount: 40 });
        await page.click('NextItemsButton');
        return {
            request: () => page.request('MetaTagger/Items'),
            async replace() {
                page.element('ItemSearch').value = 'Current';
                await page.event('ItemSearch', 'input');
                await page.tick();
            },
            close: () => page.go('Activity'),
            async reopen() {
                await page.go('Items');
                assert.match(page.sent('MetaTagger/Items').at(-1).kind, /startIndex=25/);
            },
            retry: () => page.click('RetryItemsButton'),
            flush: () => page.event('ItemList', 'blur'),
            obsoleteResponse: { items: [{ itemId: 'old', name: 'Obsolete result' }], totalCount: 40 },
            currentResponse: { items: [{ itemId: 'current', name: 'Current result' }], totalCount: 40 },
            assertClosed() {
                assert.equal(page.element('PanelItems').hidden, true);
                assert.doesNotMatch(page.element('ItemList').textContent, /Obsolete/);
                assert.doesNotMatch(page.element('ItemBrowserFeedback').textContent, /could not be loaded/);
            },
            assertLoading() {
                assert.match(page.element('ItemBrowserFeedback').textContent, /Finding items/);
                assert.equal(page.element('RetryItemsButton').hidden, true);
                assert.doesNotMatch(page.element('ItemList').textContent, /Obsolete/);
            },
            assertFailure() {
                assert.match(page.element('ItemBrowserFeedback').textContent, /could not be loaded/);
                assert.equal(page.element('RetryItemsButton').hidden, false);
                assert.equal(page.element('ItemSearch').disabled, false);
            },
            assertResults() {
                assert.match(page.element('ItemList').textContent, /Current result/);
                assert.doesNotMatch(page.element('ItemList').textContent, /Obsolete/);
                assert.doesNotMatch(page.element('ItemBrowserFeedback').textContent, /Loading|failure|could not/);
                assert.equal(page.element('RetryItemsButton').hidden, true);
            },
            assertWrites: () => assertNoReadWrites(page)
        };
    },
    async feed() {
        const page = await readyDashboard();
        const past = { ...libraryApply, RunId: 'past' };
        const confirmed = { WriteLabel: 'Tag update confirmed.', TagChanges: 'Saved' };
        await page.respond('MetaTagger/Runs', [runView(past)]);
        await page.activate(feedToggle(page, 'past'));
        return {
            request: () => page.request('MetaTagger/Runs/past'),
            close: () => page.go('Items'),
            reopen: () => page.go('Activity'),
            retry: () => page.activate(feedRetry(page, 'past')),
            flush: () => page.event('RunFeed', 'blur'),
            obsoleteResponse: runView({ ...past, Items: [runItem({ ...confirmed, Name: 'Obsolete result' })] }),
            currentResponse: runView({ ...past, Items: [runItem({ ...confirmed, Name: 'Current result' })] }),
            assertClosed() {
                assert.equal(page.element('PanelActivity').hidden, true);
                assert.doesNotMatch(feedBody(page, 'past').textContent, /Obsolete/);
                assert.doesNotMatch(feedStatus(page, 'past').textContent, /unavailable|expired/);
            },
            assertLoading() {
                assert.match(feedStatus(page, 'past').textContent, /Loading/);
                assert.doesNotMatch(feedBody(page, 'past').textContent, /Obsolete/);
            },
            assertFailure() {
                assert.match(feedStatus(page, 'past').textContent, /unavailable/);
                assert.equal(page.element('RefreshRunsButton').disabled, false);
            },
            assertResults() {
                assert.match(feedItems(page, 'past').textContent, /Current result.*Tag update confirmed/);
                assert.doesNotMatch(feedBody(page, 'past').textContent, /Obsolete/);
                assert.match(feedStatus(page, 'past').textContent, /Recorded results/);
            },
            assertWrites: () => assertNoReadWrites(page)
        };
    }
};

for (const [name, open] of Object.entries(readLifecycleViews)) {
    // Preview stays active during navigation. Removal target controls cannot
    // replace a pending read because they remain disabled until it finishes.
    const transitions = ['preview', 'maintenance', 'feed'].includes(name) ? ['close', 'reopen'] : ['replacement', 'close', 'reopen'];
    for (const transition of transitions) {
        for (const outcome of ['success', 'failure']) {
            for (const arrival of transition === 'close' ? ['loading'] : ['loading', 'results']) {
                test(`${name} ignores obsolete ${outcome} after ${transition} during ${arrival}`, async () => {
                    await exerciseObsoleteRead(await open(), { transition, outcome, arrival });
                });
            }
        }
    }
}

test('a left Activity tab ignores obsolete run detail success and failure and retries the open card', async () => {
    const page = await readyDashboard();
    const past = { ...libraryApply, RunId: 'past' };
    await page.respond('MetaTagger/Runs', [runView(past)]);
    await page.activate(feedToggle(page, 'past'));
    const first = page.request('MetaTagger/Runs/past');
    await page.go('Items');
    await page.go('Activity');
    const retry = page.request('MetaTagger/Runs/past');
    first.resolve(runView({ ...past, Items: [runItem({ Name: 'Obsolete detail' })] }));
    retry.reject(new Error('Unavailable'));
    await page.event('RunFeed', 'blur');
    assert.doesNotMatch(feedBody(page, 'past').textContent, /Obsolete/);
    assert.match(feedStatus(page, 'past').textContent, /unavailable/);
    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [runView(past)]);
    const refresh = page.request('MetaTagger/Runs/past');
    await page.go('Items');
    refresh.reject(new Error('Late failure'));
    await page.go('Activity');
    await page.respond('MetaTagger/Runs/past', runView({ ...past, Items: [runItem({ Name: 'Retained detail' })] }));
    assert.match(feedItems(page, 'past').textContent, /Retained detail/);
    assert.doesNotMatch(feedBody(page, 'past').textContent, /Late failure/);
});
for (const obsoleteOutcome of ['success', 'failure']) {
    test('leaving Items discards pending check ' + obsoleteOutcome + ' and allows a fresh check after returning from maintenance', async () => {
        const page = await readyDashboard();
        await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
        await page.click('PreviewItemButton');
        const obsolete = page.request('MetaTagger/Items/movie/Preview');
        await page.click('ClearItemButton');
        const removal = page.request('MetaTagger/Cleanup/Preview');
        assert.equal(page.element('BackToItemsButton').hidden, false);
        await page.click('BackToItemsButton');
        assert.equal(page.element('PanelItems').hidden, false);
        assert.equal(page.focused(), page.element('ClearItemButton'));
        assert.equal(page.element('PreviewItemButton').disabled, false);
        if (obsoleteOutcome === 'success') obsolete.resolve({ addedTags: ['obsolete'], removedTags: [] });
        else obsolete.reject(new Error('Obsolete inspection failure'));
        removal.resolve(cleanupPreview);
        await page.event('InspectorDetails', 'blur');
        assert.doesNotMatch(page.element('InspectorDetails').textContent, /obsolete/);
        assert.doesNotMatch(page.element('InspectorFeedback').textContent, /failed|could not/);
        assert.equal(page.element('ConfirmCleanup').disabled, true);
        await page.click('PreviewItemButton');
        await page.respond('MetaTagger/Items/movie/Preview', { addedTags: ['current'], removedTags: [] });
        assert.match(page.element('InspectorDetails').textContent, /current/);
        assert.equal(page.sent('MetaTagger/RunHandles/Items/movie/Apply').length, 0);
        assert.equal(page.sent('MetaTagger/Cleanup/Apply').length, 0);
    });
}

test('leaving Maintenance for Items drops late removal searches so they cannot replace a new target', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    page.element('CleanupScope').value = 'item';
    await page.event('CleanupScope', 'change');
    page.element('CleanupSearchTerm').value = 'older';
    await page.click('CleanupSearchButton');
    const older = page.request('MetaTagger/Cleanup/Items');
    await page.go('Items');
    await page.go('Maintenance');
    page.element('CleanupSearchTerm').value = 'current';
    await page.click('CleanupSearchButton');
    await page.respond('MetaTagger/Cleanup/Items', [{ itemId: 'current', name: 'Current movie' }]);
    older.resolve([{ itemId: 'older', name: 'Obsolete movie' }]);
    await page.event('CleanupItemId', 'blur');
    assert.match(page.element('CleanupItemId').textContent, /Current movie/);
    assert.doesNotMatch(page.element('CleanupItemId').textContent, /Obsolete movie/);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    await page.edit('RebuildTrackingLedgerOnNextRun', true);
    await page.edit('EarlierInstallationChoice', 'Next');
    await page.go('Items');
    await page.go('Maintenance');
    await page.go('Items');
    assert.equal(page.element('RebuildTrackingLedgerOnNextRun').checked, true);
    assert.equal(page.element('EarlierInstallationChoice').value, 'Next');
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
    assert.equal(page.sent('MetaTagger/Cleanup/Apply').length, 0);
    assert.equal(page.sent('MetaTagger/RunHandles/Items/current/Apply').length, 0);
});

test('a completed background check keeps the current tab and focus', async () => {
    const page = await readyDashboard();
    await page.click('RunPreviewButton');
    await page.respond('MetaTagger/RunHandles/Preview', checking);
    await page.tick();
    await page.go('Maintenance');
    await page.respond('MetaTagger/RunHandles/check', checked);
    const summary = { RunId: 'check', LastRunUtc: '2026-09-13T12:00:01Z' };
    await page.respond('MetaTagger/Preview', reviewView({ Status: 'NoChanges', Changes: [], Summary: summary, Run: { RunId: 'check', Summary: summary } }));
    assert.equal(page.element('PanelMaintenance').hidden, false);
    assert.equal(page.focused(), page.element('TabMaintenance'));
});

test('a cancelled search debounce cannot reset nested pagination when leaving the Items tab', async () => {
    const page = await readyDashboard();
    await page.go('Items');
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'series', name: 'Series', itemType: 'Series' }] });
    page.element('ItemSearch').value = 'pending';
    await page.event('ItemSearch', 'input');
    await page.activate(page.element('ItemList').children[0].children[1]);
    await page.respond('MetaTagger/Items', { totalCount: 30, items: [{ itemId: 'season1', name: 'Season 1', itemType: 'Season' }] });
    await page.click('NextItemsButton');
    await page.respond('MetaTagger/Items', { totalCount: 30, items: [{ itemId: 'season26', name: 'Season 26', itemType: 'Season' }] });
    await page.go('Activity');
    await page.go('Items');
    assert.match(page.element('ItemBrowserFeedback').textContent, /Showing 26/);
    assert.match(page.element('ItemList').textContent, /Season 26/);
    await page.tick();
    assert.equal(page.sent('MetaTagger/Items').length, 3);
});

// Four-tab shell. Tab state lives in memory only; Jellyfin's router owns the hash.
const tabNames = ['Activity', 'Items', 'Settings', 'Maintenance'];

function assertSelectedTab(page, name) {
    for (const tab of tabNames) {
        const selected = tab === name;
        assert.equal(page.element('Tab' + tab).getAttribute('role'), 'tab');
        assert.equal(page.element('Tab' + tab).getAttribute('aria-selected'), String(selected), tab + ' selected state');
        assert.equal(page.element('Tab' + tab).getAttribute('tabindex'), selected ? '0' : '-1', tab + ' roving tabindex');
        assert.equal(page.element('Panel' + tab).hidden, !selected, tab + ' panel visibility');
        assert.equal(page.element('Panel' + tab).getAttribute('role'), 'tabpanel');
        assert.equal(page.element('Panel' + tab).getAttribute('aria-labelledby'), 'Tab' + tab);
        assert.equal(page.element('Tab' + tab).getAttribute('aria-controls'), 'Panel' + tab);
    }
}

test('the dashboard offers Activity, Items, Settings and Maintenance tabs that open on Activity', async () => {
    const page = await readyDashboard();
    assert.equal(page.element('MetaTaggerTabs').getAttribute('role'), 'tablist');
    assert.deepEqual(markup.match(/id="Tab(?:Activity|Items|Settings|Maintenance)"/g),
        ['id="TabActivity"', 'id="TabItems"', 'id="TabSettings"', 'id="TabMaintenance"']);
    assertSelectedTab(page, 'Activity');
    await page.click('TabSettings');
    assertSelectedTab(page, 'Settings');
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.event('MetaTaggerConfigPage', 'pageshow');
    assertSelectedTab(page, 'Activity');
    assert.doesNotMatch(script, /location\.hash|history\.(?:pushState|replaceState)|hashchange/);
});

test('tabs follow arrow, Home and End keys with a roving tabindex', async () => {
    const page = await readyDashboard();
    await page.event('TabActivity', 'keydown', { key: 'ArrowRight' });
    assertSelectedTab(page, 'Items');
    assert.equal(page.focused(), page.element('TabItems'));
    await page.event('TabItems', 'keydown', { key: 'End' });
    assertSelectedTab(page, 'Maintenance');
    assert.equal(page.focused(), page.element('TabMaintenance'));
    await page.event('TabMaintenance', 'keydown', { key: 'ArrowRight' });
    assertSelectedTab(page, 'Activity');
    await page.event('TabActivity', 'keydown', { key: 'ArrowLeft' });
    assertSelectedTab(page, 'Maintenance');
    await page.event('TabMaintenance', 'keydown', { key: 'Home' });
    assertSelectedTab(page, 'Activity');
    assert.equal(page.focused(), page.element('TabActivity'));
    await page.event('TabActivity', 'keydown', { key: 'Escape' });
    assertSelectedTab(page, 'Activity');
});

test('settings drafts, item selection, search and pagination survive tab switches', async () => {
    const page = await readyDashboard();
    await page.click('TabItems');
    await page.respond('MetaTagger/Items', { totalCount: 60, items: [{ itemId: 'movie', name: 'Movie', itemType: 'Movie' }] });
    await page.edit('ItemSearch', 'mov');
    await page.tick();
    await page.respond('MetaTagger/Items', { totalCount: 60, items: [{ itemId: 'movie', name: 'Movie', itemType: 'Movie' }] });
    await page.click('NextItemsButton');
    await page.respond('MetaTagger/Items', { totalCount: 60, items: [{ itemId: 'second', name: 'Second', itemType: 'Movie' }] });
    await page.activate(page.element('ItemList').children[0]);
    assert.equal(page.element('InspectorHeading').textContent, 'Second');
    await page.click('TabSettings');
    await page.edit('GeneratedTagPrefix', 'draft');
    await page.click('TabActivity');
    await page.click('TabItems');
    assert.equal(page.element('ItemSearch').value, 'mov');
    assert.equal(page.element('InspectorHeading').textContent, 'Second');
    assert.equal(page.element('PreviousItemsButton').disabled, false);
    await page.click('TabSettings');
    assert.equal(page.element('GeneratedTagPrefix').value, 'draft');
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});

test('leaving Maintenance clears the removal preview and confirmation', async () => {
    const page = await readyDashboard();
    await page.click('TabMaintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    await confirmCleanup(page);
    assert.equal(page.element('ApplyCleanupButton').disabled, false);
    await page.click('TabActivity');
    await page.click('TabMaintenance');
    assert.equal(page.element('CleanupChanges').children.length, 0);
    assert.equal(page.element('ConfirmCleanup').checked, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    assert.match(page.element('CleanupFeedback').textContent, /left Maintenance/);
});

test('run controls sit in Activity while every settings input stays inside the one form', async () => {
    const form = markup.slice(markup.indexOf('id="MetaTaggerConfigForm"'), markup.indexOf('</form>'));
    for (const id of ['RunApplyButton', 'RunPreviewButton', 'StopPreviewButton', 'RunScope']) {
        assert.ok(!form.includes('id="' + id + '"'), id + ' belongs outside the settings form');
    }
    for (const id of ['IsEnabled', 'GeneratedTagPrefix', 'DefaultRunMode', 'MaxItemsPerRun', 'QuietLogging', 'EarlierInstallationChoice', 'ForceFullScanOnNextRun', 'RebuildTrackingLedgerOnNextRun']) {
        assert.ok(form.includes('id="' + id + '"'), id + ' stays in the settings form');
    }
    const activity = markup.slice(markup.indexOf('id="PanelActivity"'), markup.indexOf('id="PanelItems"'));
    for (const id of ['RunApplyButton', 'RunPreviewButton', 'StopPreviewButton', 'RunScope', 'EditRulesButton']) {
        assert.ok(activity.includes('id="' + id + '"'), id + ' belongs to Activity');
    }
    assert.ok(markup.lastIndexOf('id="CleanupControls"') > markup.lastIndexOf('id="PanelMaintenance"'));
    assert.doesNotMatch(markup.slice(markup.indexOf('id="CleanupControls"'), markup.indexOf('<script')), /<section|<h2/);
});

const apply = runView(libraryApply, { RunId: 'apply', StartedUtc: '2026-09-14T12:00:00Z', Summary: { ItemsScanned: 9, ItemsChanged: 3, WritesApplied: 3 } });
const failed = runView(libraryApply, { RunId: 'failed', Outcome: 'Failed', OutcomeLabel: 'Failed', OutcomeTone: 'negative', Tone: 'error',
    Incomplete: 'Incomplete', Guidance: ['Failed'], StartedUtc: '2026-09-13T12:00:00Z', Summary: { ItemsScanned: 1, Failures: 1 } });
const stopped = runView({ RunId: 'stopped', Outcome: 'Cancelled', OutcomeLabel: 'Stopped', OutcomeTone: 'warning', Tone: 'warning',
    Incomplete: 'Stopped', ScopeLabel: 'All libraries', LibraryPreview: false, StartedUtc: '2026-09-12T12:00:00Z', Summary: { ItemsScanned: 2 } });
const cooldown = runView({ RunId: 'cooldown', Operation: 'Automatic run', OperationLabel: 'Automatic run', Outcome: 'Skipped: cooldown',
    OutcomeLabel: 'Skipped: cooldown', OutcomeTone: 'neutral', Tone: 'neutral', Invocation: 'PostScan', LibraryPreview: false,
    Guidance: ['CooldownSkipped'], StartedUtc: '2026-09-11T12:00:00Z', Summary: { ItemsScanned: 0 } });
const running = runView(libraryApply, { RunId: 'running', Outcome: 'Running', OutcomeLabel: 'Running', OutcomeTone: 'neutral', Tone: 'neutral',
    Incomplete: 'Running', StartedUtc: '2026-09-15T12:00:00Z', EndedUtc: undefined });

function feedCard(page, id) {
    return page.element('RunFeed').children.find(card => card.getAttribute('data-run-id') === id);
}
function feedToggle(page, id) { return feedCard(page, id).children[0].children[0]; }
function feedBody(page, id) { return feedCard(page, id).children[1]; }
function feedStatus(page, id) { return feedBody(page, id).children[1]; }
function feedCounts(page, id) { return feedBody(page, id).children.find(child => child.className === 'metadataTaggerRunCounts'); }
function feedRetry(page, id) { return feedBody(page, id).children.find(child => child.getAttribute?.('data-retry')); }
function feedRunDetails(page, id) {
    const more = feedBody(page, id).children.find(child => child.tagName === undefined && child.children.some(node => node.textContent === 'Run details'));
    return more && more.children.filter(child => child.className === 'metadataTaggerRunCounts');
}
function feedItems(page, id) { return feedBody(page, id).children.find(child => child.className === 'metadataTaggerFeedItems'); }

function feedChecked(page, id) {
    return feedCounts(page, id)?.children.find(pair => pair.children[0].textContent === 'Items checked')?.children[1].textContent;
}

test('refreshing a Running publication updates the expanded Activity card from 1 to 40 checked', async () => {
    const page = await readyDashboard();
    const first = runView(running, { PublicationRevision: 1, Summary: { ItemsScanned: 1 } });
    const latest = runView(running, { PublicationRevision: 2, Summary: { ItemsScanned: 40 } });
    await page.respond('MetaTagger/Runs', [first]);
    await page.activate(feedToggle(page, 'running'));
    await page.respond('MetaTagger/Runs/running', runView(first, { Items: [runItem({ Name: 'First item' })] }));
    assert.match(page.element('OverviewCounts').textContent, /Items checked: 1 ·/);
    assert.equal(feedChecked(page, 'running'), '1');
    assert.match(feedItems(page, 'running').textContent, /First item/);
    assert.equal(page.sent('MetaTagger/Runs/running').length, 1);

    await page.click('RefreshRunsButton');
    feedToggle(page, 'running').focus();
    await page.respond('MetaTagger/Runs', [latest]);
    assert.match(page.element('OverviewCounts').textContent, /Items checked: 40 ·/);
    assert.equal(feedChecked(page, 'running'), undefined);
    assert.doesNotMatch(feedBody(page, 'running').textContent, /Items checked|First item/);
    assert.equal(feedStatus(page, 'running').textContent, 'Updating details…');
    assert.equal(feedStatus(page, 'running').getAttribute('role'), 'status');
    assert.equal(feedToggle(page, 'running').getAttribute('aria-expanded'), 'true');
    assert.equal(feedToggle(page, 'running').getAttribute('aria-describedby'), feedStatus(page, 'running').id);
    assert.equal(page.focused(), feedToggle(page, 'running'));
    assert.equal(page.sent('MetaTagger/Runs/running').length, 2);

    await page.respond('MetaTagger/Runs/running', runView(latest, { Items: [runItem({ Name: 'Fortieth item' })] }));
    assert.equal(feedChecked(page, 'running'), '40');
    assert.match(feedItems(page, 'running').textContent, /Fortieth item/);
    assert.equal(page.focused(), feedToggle(page, 'running'));
    assert.equal(page.sent('MetaTagger/Runs/running').length, 2);
});

const completedPreview = runView({ RunId: 'recorded', PublicationRevision: 3, StartedUtc: '2026-09-14T12:00:00Z',
    EndedUtc: '2026-09-14T12:01:00Z', Summary: { ItemsScanned: 9, ItemsChanged: 1 } });
const retainedPreviewItem = runItem({ ItemId: 'movie', Name: 'Recorded movie', ItemType: 'Movie', AddedTags: ['meta:genre:drama'] });
function recordedDetail(run, items = [retainedPreviewItem]) { return runView(run, { Items: items }); }

// The Review is the server's. The recorded preview's details still give Items its statuses,
// so these tests list one item there and read its status.
async function openRecordedPreview(run) {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', noReview);
    await page.respond('MetaTagger/Runs', [run]);
    await page.go('Items');
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'movie', name: 'Listed movie', itemType: 'Movie' }] });
    await page.go('Activity');
    return page;
}
function recordedStatus(page) { return page.element('ItemList').textContent; }

test('Activity and recorded Preview share and reuse one detail read for a completed publication', async () => {
    const page = await openRecordedPreview(completedPreview);
    await page.activate(feedToggle(page, 'recorded'));
    assert.equal(page.sent('MetaTagger/Runs/recorded').length, 1);
    await page.respond('MetaTagger/Runs/recorded', recordedDetail(completedPreview));
    assert.match(feedItems(page, 'recorded').textContent, /Recorded movie/);
    assert.match(recordedStatus(page), /Tag differences/);

    await page.activate(feedToggle(page, 'recorded'));
    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [completedPreview]);
    assert.equal(page.sent('MetaTagger/Runs/recorded').length, 1);
    await page.activate(feedToggle(page, 'recorded'));
    assert.equal(page.sent('MetaTagger/Runs/recorded').length, 1);
    assert.match(feedItems(page, 'recorded').textContent, /Recorded movie/);
    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [completedPreview]);
    assert.equal(page.sent('MetaTagger/Runs/recorded').length, 1);
    assert.match(recordedStatus(page), /Tag differences/);
});

test('a newer detail publication advances the overview, Activity and recorded Preview together', async () => {
    const listed = runView(completedPreview, { PublicationRevision: 1, Outcome: 'Running', OutcomeLabel: 'Running', OutcomeTone: 'neutral',
        Incomplete: 'Running', EndedUtc: null, Summary: { ItemsScanned: 1 } });
    const page = await openRecordedPreview(listed);
    assert.match(page.element('OverviewCounts').textContent, /Items checked: 1 ·/);
    await page.respond('MetaTagger/Runs/recorded', recordedDetail(completedPreview));
    assert.match(page.element('OverviewCounts').textContent, /Items checked: 9 ·/);
    assert.match(page.element('OverviewOutcome').textContent, /Completed/);
    assert.match(recordedStatus(page), /Tag differences/);

    await page.activate(feedToggle(page, 'recorded'));
    assert.equal(feedChecked(page, 'recorded'), '9');
    assert.match(feedToggle(page, 'recorded').textContent, /Completed/);
    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [listed]);
    assert.match(page.element('OverviewCounts').textContent, /Items checked: 9 ·/);
    assert.equal(feedChecked(page, 'recorded'), '9');
    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [completedPreview]);
    assert.match(recordedStatus(page), /Tag differences/);
    assert.equal(feedChecked(page, 'recorded'), '9');
    assert.equal(page.sent('MetaTagger/Runs/recorded').length, 1);
});

test('legacy Running entries reread details and reuse the completed result without a revision', async () => {
    const page = await readyDashboard();
    const first = runView(running, { PublicationRevision: 0, Summary: { ItemsScanned: 1 } });
    const progress = runView(running, { PublicationRevision: 0, Summary: { ItemsScanned: 40 } });
    const completed = runView(progress, { Outcome: 'Completed', OutcomeLabel: 'Completed', OutcomeTone: 'positive', Incomplete: undefined,
        EndedUtc: '2026-09-15T12:01:00Z' });
    await page.respond('MetaTagger/Runs', [first]);
    await page.activate(feedToggle(page, 'running'));
    await page.respond('MetaTagger/Runs/running', runView(first, { Items: [runItem({ Name: 'First item' })] }));
    assert.equal(feedChecked(page, 'running'), '1');

    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [progress]);
    assert.equal(feedChecked(page, 'running'), undefined);
    assert.equal(feedStatus(page, 'running').textContent, 'Updating details…');
    await page.respond('MetaTagger/Runs/running', runView(progress, { Items: [runItem({ Name: 'Later item' })] }));
    assert.equal(feedChecked(page, 'running'), '40');
    assert.match(feedItems(page, 'running').textContent, /Later item/);

    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [completed]);
    await page.respond('MetaTagger/Runs/running', runView(completed, { Items: [runItem({ Name: 'Completed item' })] }));
    await page.click('RefreshRunsButton');
    await page.respond('MetaTagger/Runs', [completed]);
    assert.equal(page.sent('MetaTagger/Runs/running').length, 3);
    assert.match(feedItems(page, 'running').textContent, /Completed item/);
});

for (const [outcome, settle] of [
    ['success', (request, detail) => request.resolve(detail)],
    ['failure', request => request.reject(new Error('Obsolete detail read failed'))]
]) {
    test('a superseded publication detail ' + outcome + ' leaves the current card intact', async () => {
        const page = await readyDashboard();
        const first = runView(running, { PublicationRevision: 1, Summary: { ItemsScanned: 1 } });
        const latest = runView(running, { PublicationRevision: 2, Summary: { ItemsScanned: 40 } });
        await page.respond('MetaTagger/Runs', [first]);
        await page.activate(feedToggle(page, 'running'));
        const obsolete = page.request('MetaTagger/Runs/running');
        await page.click('RefreshRunsButton');
        await page.respond('MetaTagger/Runs', [first]);
        assert.equal(page.sent('MetaTagger/Runs/running').length, 1);

        await page.click('RefreshRunsButton');
        await page.respond('MetaTagger/Runs', [latest]);
        assert.equal(page.sent('MetaTagger/Runs/running').length, 2);
        await page.respond('MetaTagger/Runs/running', runView(latest, { Items: [runItem({ Name: 'Current item' })] }));
        settle(obsolete, runView(latest, { PublicationRevision: 3, Summary: { ItemsScanned: 41 }, Items: [runItem({ Name: 'Obsolete item' })] }));
        await page.event('RunFeed', 'blur');
        assert.equal(feedChecked(page, 'running'), '40');
        assert.match(feedItems(page, 'running').textContent, /Current item/);
        assert.doesNotMatch(feedItems(page, 'running').textContent, /Obsolete item/);
        assert.equal(feedStatus(page, 'running').getAttribute('role'), 'status');
        assert.equal(feedRetry(page, 'running'), undefined);
    });
}

test('recorded Preview keeps the shared read across tabs and a current failure can be retried', async () => {
    const page = await openRecordedPreview(completedPreview);
    await page.activate(feedToggle(page, 'recorded'));
    await page.go('Items');
    await page.fail('MetaTagger/Runs/recorded');
    await page.go('Activity');
    assert.equal(feedToggle(page, 'recorded').getAttribute('aria-expanded'), 'true');
    assert.equal(feedStatus(page, 'recorded').getAttribute('role'), 'alert');
    assert.match(recordedStatus(page), /Not checked/);
    assert.equal(page.sent('MetaTagger/Runs/recorded').length, 1);

    await page.activate(feedRetry(page, 'recorded'));
    assert.equal(feedStatus(page, 'recorded').getAttribute('role'), 'status');
    await page.respond('MetaTagger/Runs/recorded', recordedDetail(completedPreview));
    assert.match(feedItems(page, 'recorded').textContent, /Recorded movie/);
    assert.match(recordedStatus(page), /Tag differences/);
    assert.equal(page.sent('MetaTagger/Runs/recorded').length, 2);
});

test('a detail older than the listed revision stays unavailable until retry succeeds', async () => {
    const page = await openRecordedPreview(completedPreview);
    await page.activate(feedToggle(page, 'recorded'));
    await page.respond('MetaTagger/Runs/recorded', recordedDetail(runView(completedPreview, { PublicationRevision: 2, Summary: { ItemsScanned: 1 } }),
        [{ ...retainedPreviewItem, Name: 'Older item' }]));
    assert.equal(feedStatus(page, 'recorded').getAttribute('role'), 'alert');
    assert.equal(feedChecked(page, 'recorded'), undefined);
    assert.match(recordedStatus(page), /Not checked/);
    assert.match(page.element('OverviewCounts').textContent, /Items checked: 9 ·/);

    await page.activate(feedRetry(page, 'recorded'));
    await page.respond('MetaTagger/Runs/recorded', recordedDetail(completedPreview));
    assert.equal(feedChecked(page, 'recorded'), '9');
    assert.match(recordedStatus(page), /Tag differences/);
    assert.equal(page.sent('MetaTagger/Runs/recorded').length, 2);
});

test('a reopened page reads held run details by revision and reuses them when the server answers Unchanged', async () => {
    const page = await openRecordedPreview(completedPreview);
    await page.respond('MetaTagger/Runs/recorded', recordedDetail(completedPreview));
    assert.deepEqual(page.sent('MetaTagger/Runs/recorded').map(request => request.kind), ['MetaTagger/Runs/recorded']);
    assert.match(recordedStatus(page), /Tag differences/);

    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.open();
    await page.respond('MetaTagger/Preview', noReview);
    await page.respond('MetaTagger/Runs', [completedPreview]);
    const reread = page.request('MetaTagger/Runs/recorded');
    assert.equal(reread.kind, 'MetaTagger/Runs/recorded?publicationRevision=3');
    // The server's index still holds publication 3, so it answers without item details.
    reread.resolve(runView(completedPreview, { Unchanged: true, Items: [] }));
    await page.event('RunFeed', 'blur');
    await page.go('Items');
    for (const pending of page.sent('MetaTagger/Items').filter(request => !request.done)) {
        pending.done = true;
        pending.resolve({ totalCount: 1, items: [{ itemId: 'movie', name: 'Listed movie', itemType: 'Movie' }] });
    }
    await page.event('ItemList', 'blur');
    assert.match(recordedStatus(page), /Tag differences/);
    await page.go('Activity');
    await page.activate(feedToggle(page, 'recorded'));
    assert.match(feedItems(page, 'recorded').textContent, /Recorded movie/);
    assert.match(feedStatus(page, 'recorded').textContent, /Recorded results/);
    assert.deepEqual(page.sent('MetaTagger/Runs/recorded').map(request => request.kind),
        ['MetaTagger/Runs/recorded', 'MetaTagger/Runs/recorded?publicationRevision=3']);
});

test('Earlier activity lists runs with outcome wording, next steps and a Running chip', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [running, apply, failed, stopped, cooldown]);
    assert.equal(page.element('RunFeed').children.length, 5);
    assert.match(feedToggle(page, 'running').textContent, /Apply tag changes.*Running/);
    assert.match(feedToggle(page, 'apply').textContent, /Completed/);
    assert.match(feedToggle(page, 'failed').textContent, /Failed/);
    assert.match(feedToggle(page, 'stopped').textContent, /Stopped/);
    assert.match(feedToggle(page, 'cooldown').textContent, /Skipped: cooldown/);
    assert.match(feedBody(page, 'failed').textContent, /Check the Jellyfin server log before retrying/);
    assert.match(feedBody(page, 'cooldown').textContent, /No items checked or tags changed.*next library scan after the cooldown/);
    assert.match(page.element('OverviewOutcome').textContent, /Apply tag changes · Running/);
});

test('feed filters narrow runs to changed tags or problems', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [apply, failed, stopped, cooldown]);
    const visible = () => page.element('RunFeed').children.map(card => card.getAttribute('data-run-id'));
    assert.equal(page.element('FeedFilterAll').getAttribute('aria-pressed'), 'true');
    await page.click('FeedFilterChanged');
    assert.deepEqual(visible(), ['apply']);
    assert.equal(page.element('FeedFilterChanged').getAttribute('aria-pressed'), 'true');
    assert.equal(page.element('FeedFilterAll').getAttribute('aria-pressed'), 'false');
    await page.click('FeedFilterProblems');
    assert.deepEqual(visible(), ['failed', 'stopped']);
    await page.click('FeedFilterAll');
    assert.deepEqual(visible(), ['apply', 'failed', 'stopped', 'cooldown']);
});

test('Baseline unavailable runs show under the Problems filter', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'blocked-apply', Outcome: 'Baseline unavailable', OutcomeLabel: 'Baseline unavailable',
        OutcomeTone: 'warning', Tone: 'warning', Guidance: ['BaselineUnavailable'], Summary: { BaselineStatus: 'Unavailable', WritesApplied: 0 } }), apply]);
    await page.click('FeedFilterProblems');
    assert.deepEqual(page.element('RunFeed').children.map(card => card.getAttribute('data-run-id')), ['blocked-apply']);
});

test('run cards load details lazily, once, and retry a failed read', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [apply, failed]);
    assert.equal(page.sent('MetaTagger/Runs/apply').length, 0);
    assert.equal(feedToggle(page, 'apply').getAttribute('aria-expanded'), 'false');
    assert.equal(feedBody(page, 'apply').hidden, true);
    await page.activate(feedToggle(page, 'apply'));
    assert.equal(feedToggle(page, 'apply').getAttribute('aria-expanded'), 'true');
    assert.equal(feedBody(page, 'apply').hidden, false);
    assert.match(feedBody(page, 'apply').textContent, /Loading/);
    await page.respond('MetaTagger/Runs/apply', runView(apply, { Items: [runItem({ Name: 'Updated movie', Outcome: 'Applied', OutcomeLabel: 'Updated',
        OutcomeTone: 'positive', WriteLabel: 'Tag update confirmed.', TagChanges: 'Saved' })] }));
    assert.match(feedBody(page, 'apply').textContent, /Updated movie.*Tag update confirmed/);
    await page.activate(feedToggle(page, 'apply'));
    assert.equal(feedBody(page, 'apply').hidden, true);
    await page.activate(feedToggle(page, 'apply'));
    assert.equal(page.sent('MetaTagger/Runs/apply').length, 1, 'details are cached after the first read');
    assert.match(feedBody(page, 'apply').textContent, /Updated movie/);
    await page.activate(feedToggle(page, 'failed'));
    await page.fail('MetaTagger/Runs/failed');
    assert.match(feedBody(page, 'failed').textContent, /unavailable/);
    const retry = feedBody(page, 'failed').children.find(child => child.id === 'RetryRunDetails' || child.getAttribute?.('data-retry'))
        || (function find(node) { return node.children.map(find).find(Boolean) || (node.getAttribute('data-retry') ? node : null); })(feedBody(page, 'failed'));
    assert.ok(retry, 'a failed detail read offers a retry');
    await page.activate(retry);
    await page.respond('MetaTagger/Runs/failed', runView(failed, { Items: [runItem({ Name: 'Broken movie', Outcome: 'Failed', OutcomeLabel: 'Failed', OutcomeTone: 'negative' })] }));
    assert.match(feedBody(page, 'failed').textContent, /Broken movie/);
});

test('leaving Activity cancels an in-flight run detail read and reloads it on return', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [apply]);
    await page.activate(feedToggle(page, 'apply'));
    const obsolete = page.request('MetaTagger/Runs/apply');
    await page.click('TabItems');
    obsolete.resolve(runView(apply, { Items: [runItem({ Name: 'Obsolete result' })] }));
    await page.event('RunFeed', 'blur');
    await page.click('TabActivity');
    await page.respond('MetaTagger/Runs/apply', runView(apply, { Items: [runItem({ Name: 'Current result' })] }));
    assert.match(feedBody(page, 'apply').textContent, /Current result/);
    assert.doesNotMatch(feedBody(page, 'apply').textContent, /Obsolete/);
});

test('View run details opens the latest run in the feed', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [apply, failed]);
    assert.equal(page.element('LatestRunDetailsButton').hidden, false);
    await page.click('LatestRunDetailsButton');
    assert.equal(feedToggle(page, 'apply').getAttribute('aria-expanded'), 'true');
    await page.respond('MetaTagger/Runs/apply', runView(apply, { Items: [runItem({ Name: 'Latest result' })] }));
    assert.match(feedBody(page, 'apply').textContent, /Latest result/);
    assert.equal(page.focused(), feedToggle(page, 'apply'));
});

test('Activity shows the scope, saved rules and the Scheduled Tasks link in the automation status', async () => {
    const page = await readyDashboard({ EnableGenres: true, IncludeSeries: true, RunAfterLibraryScan: true });
    assert.match(page.element('RunScope').textContent, /Movies, Series across all libraries/);
    assert.match(page.element('RulesInEffectText').textContent, /Rules in effect: Genres.*meta:genre:/);
    assert.match(page.element('OverviewAutomationText').textContent, /Post-scan/);
    assert.ok(markup.slice(markup.indexOf('id="OverviewAutomationHelp"')).split('</p>')[0].includes('id="OpenScheduledTasks"'));
    await page.click('EditRulesButton');
    assert.equal(page.element('TabSettings').getAttribute('aria-selected'), 'true');
    assert.equal(page.focused(), page.element('PluginStatusHeading'));
});

// The server judged this direct preview against settings saved after it.
const outdatedReview = reviewView({ Status: 'Stale', Changes: [], Summary: { RunId: 'old', ConfigurationRevision: 'older' },
    Run: { RunId: 'old', ConfigurationRevision: 'older', Summary: { RunId: 'old', ConfigurationRevision: 'older', LastRunUtc: '2026-09-14T12:00:00Z' } } });

test('unsaved edits and outdated checks explain themselves in Activity and keep runs on saved settings', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', outdatedReview);
    await page.respond('MetaTagger/Runs', []);
    assert.equal(page.element('OutdatedCheckNotice').hidden, false);
    assert.equal(page.element('ReviewOutdatedChip').hidden, false);
    assert.equal(page.element('PreviewChanges').children.length, 0, 'outdated differences are not shown as current');
    assert.equal(page.element('UnsavedEditsNotice').hidden, true);
    await page.edit('GeneratedTagPrefix', 'draft');
    assert.equal(page.element('UnsavedEditsNotice').hidden, false);
    assert.equal(page.element('RunApplyButton').disabled, true);
    assert.equal(page.element('CheckAgainButton').disabled, true);
    await page.click('ReviewEditsButton');
    assert.equal(page.element('TabSettings').getAttribute('aria-selected'), 'true');
});

test('Check again starts a saved-settings check from the outdated notice', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/Preview', outdatedReview);
    await page.respond('MetaTagger/Runs', []);
    await page.click('CheckAgainButton');
    assert.equal(page.sent('MetaTagger/RunHandles/Preview').length, 1);
    await page.respond('MetaTagger/RunHandles/Preview', checking);
    assert.equal(page.element('StopPreviewButton').disabled, false);
});

test('Proposed tag changes show the top rows with counts and open the rest in Items', async () => {
    const page = dashboard();
    await page.open();
    const changes = ['a', 'b', 'c', 'd'].map(id => previewChange({ ItemId: id, ItemName: 'Item ' + id,
        AddedTags: ['meta:genre:' + id, 'meta:year:2020'], RemovedTags: id === 'a' ? ['meta:genre:old'] : [] }));
    await page.respond('MetaTagger/Preview', reviewView({ Changes: changes }));
    assert.equal(page.element('PreviewChanges').children.length, 3);
    assert.match(page.element('PreviewChanges').children[0].textContent, /Item a.*\+2.*−1/);
    assert.equal(page.element('ReviewOutdatedChip').hidden, true);
    assert.match(page.element('ReviewAllItemsButton').textContent, /Review all 4 in Items/);
    await page.click('ReviewAllItemsButton');
    assert.equal(page.element('TabItems').getAttribute('aria-selected'), 'true');
    assert.equal(page.element('ItemStatus').value, 'Changes');
});

test('an item can open its tag removal preview in Maintenance and return to Items', async () => {
    const page = await readyDashboard();
    await page.click('TabItems');
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'movie', name: 'Movie', itemType: 'Movie' }] });
    await page.activate(page.element('ItemList').children[0]);
    assert.equal(page.element('BackToItemsButton').hidden, true);
    await page.click('ClearItemButton');
    assert.equal(page.element('TabMaintenance').getAttribute('aria-selected'), 'true');
    assert.equal(page.element('CleanupScope').value, 'item');
    assert.equal(page.element('CleanupItemId').value, 'movie');
    assert.equal(page.element('BackToItemsButton').hidden, false);
    await page.click('BackToItemsButton');
    assert.equal(page.element('TabItems').getAttribute('aria-selected'), 'true');
    assert.equal(page.element('InspectorHeading').textContent, 'Movie');
    assert.equal(page.element('BackToItemsButton').hidden, true);
});

// ---- Settings cards, save bar and Maintenance (issue #49) ----

const claimStates = [
    // [persistent cleanup claim, temporary next-run claim, choice shown]
    [false, false, 'Off'],
    [false, true, 'Next'],
    [true, false, 'Every'],
    [true, true, 'Every']
];

for (const [cleanup, next, choice] of claimStates) {
    test(`earlier-installation choice reads cleanup=${cleanup} next-run=${next} as ${choice}`, async () => {
        const page = await readyDashboard({ ClaimExistingGeneratedTagsForCleanup: cleanup, ClaimExistingGeneratedTagsOnNextRun: next });
        assert.equal(page.element('EarlierInstallationChoice').value, choice);
        assert.equal(page.element('SaveBar').hidden, true, 'loading never raises the save bar');
    });
}

for (const [savedCleanup, savedNext] of claimStates) {
    for (const choice of ['Off', 'Next', 'Every']) {
        const expected = { Off: [false, false], Next: [false, true], Every: [true, false] }[choice];
        test(`choosing ${choice} saves cleanup=${expected[0]} next-run=${expected[1]} over stored cleanup=${savedCleanup} next-run=${savedNext}`, async () => {
            const page = await readyDashboard({ ClaimExistingGeneratedTagsForCleanup: savedCleanup, ClaimExistingGeneratedTagsOnNextRun: savedNext });
            await page.go('Maintenance');
            await page.edit('EarlierInstallationChoice', choice);
            await page.click('SaveSettingsButton');
            const save = page.request('MetaTagger/Settings').body;
            assert.strictEqual(save.Settings.ClaimExistingGeneratedTagsForCleanup, expected[0]);
            // The server keeps its next-run claim unless the save requests a change.
            const stored = { ClaimExistingGeneratedTagsOnNextRun: savedNext, ...save.NextRunActions };
            assert.strictEqual(stored.ClaimExistingGeneratedTagsOnNextRun, expected[1]);
            assert.ok(!('EarlierInstallationChoice' in save.Settings), 'the choice is a view of two existing booleans, not a new setting');
        });
    }
}

test('saving other settings normalizes a legacy configuration that has both claim flags on', async () => {
    const page = await readyDashboard({ ClaimExistingGeneratedTagsForCleanup: true, ClaimExistingGeneratedTagsOnNextRun: true });
    await page.edit('MaxItemsPerRun', '5');
    await page.click('SaveSettingsButton');
    const save = page.request('MetaTagger/Settings').body;
    assert.strictEqual(save.Settings.ClaimExistingGeneratedTagsForCleanup, true);
    assert.deepEqual(save.NextRunActions, { ClaimExistingGeneratedTagsOnNextRun: false });
});

for (const [choice, cleanup, next] of [['Off', false, false], ['Next', false, true], ['Every', true, false]]) {
    test(`the draft example payload keeps boolean claim flags for ${choice}`, async () => {
        const page = await readyDashboard();
        await page.edit('EarlierInstallationChoice', choice);
        await chooseExample(page, { itemId: 'movie', name: 'Example', itemType: 'Movie' });
        const draft = page.request('MetaTagger/Example').body.configuration;
        assert.strictEqual(draft.ClaimExistingGeneratedTagsForCleanup, cleanup);
        assert.strictEqual(draft.ClaimExistingGeneratedTagsOnNextRun, next);
        assert.ok(!('EarlierInstallationChoice' in draft));
    });
}

const everyField = {
    IsEnabled: false, GeneratedTagPrefix: 'tags', TagSeparator: '/', ManualTagPrefix: 'mine',
    EnableGenres: false, EnableParentalRating: true, EnableExistingTagsAsKeywords: true,
    MaxKeywordTagsPerItem: 4, ExcludedKeywordPrefixes: 'private:', EnableStudios: true,
    EnableProductionCountries: true, EnableProviderIds: true, EnableProductionYear: true,
    EnableAudioLanguages: true, EnableSubtitleLanguages: true, IncludeParentSeriesMetadataOnEpisodes: true,
    IncludeMovies: false, IncludeSeries: true, IncludeEpisodes: true, IncludeVideos: true,
    StaleTagMode: 'Remove', ClaimExistingGeneratedTagsForCleanup: true, PreviewOnly: false,
    QuietLogging: true, DefaultRunMode: 'FullScan', RunAfterLibraryScan: true,
    MinimumMinutesBetweenAutoRuns: 7, MaxItemsPerRun: 11, MaxWritesPerRun: 12, MaxRunMinutes: 13,
    WriteDelayMilliseconds: 14, ForceFullScanOnNextRun: true, RebuildTrackingLedgerOnNextRun: true,
    ClaimExistingGeneratedTagsOnNextRun: false
};

test('all 34 settings fields load into the cards and Maintenance and save unchanged', async () => {
    assert.equal(Object.keys(everyField).length, 34);
    const page = await readyDashboard(everyField);
    for (const [id, value] of Object.entries(everyField)) {
        if (id.startsWith('ClaimExisting')) continue;
        const element = page.element(id);
        assert.equal(element.type === 'checkbox' ? Boolean(element.checked) : String(element.value), element.type === 'checkbox' ? value : String(value), id);
    }
    assert.equal(page.element('EarlierInstallationChoice').value, 'Every');
    await page.edit('GeneratedTagPrefix', 'edited');
    await page.click('SaveSettingsButton');
    const save = page.request('MetaTagger/Settings').body;
    // One-time actions the page did not change are not requested, so the server keeps its values.
    const { ForceFullScanOnNextRun, RebuildTrackingLedgerOnNextRun, ClaimExistingGeneratedTagsOnNextRun, ...settings } = everyField;
    assert.deepEqual(save.Settings, { ...settings, GeneratedTagPrefix: 'edited' });
    assert.deepEqual(save.NextRunActions, {});
});

test('every settings control lives in one of the five cards, the status row or Maintenance', () => {
    const settings = markup.slice(markup.indexOf('id="PanelSettings"'), markup.indexOf('id="PanelMaintenance"'));
    const cardIds = ['CardSources', 'CardAutomation', 'CardTagFormat', 'CardOutdated', 'CardLimits'];
    assert.deepEqual([...settings.matchAll(/<section id="(Card\w+)"/g)].map(match => match[1]), cardIds);
    const heading = id => settings.match(new RegExp(`id="${id}Head"[\\s\\S]*?</button>`))[0];
    assert.match(heading('CardSources'), /Sources &amp; item types/);
    assert.match(heading('CardAutomation'), /Automation/);
    assert.match(heading('CardTagFormat'), /Tag format/);
    assert.match(heading('CardOutdated'), /Outdated tags/);
    assert.match(heading('CardLimits'), /Limits &amp; privacy/);
    const owner = id => cardIds.find(card => {
        const start = settings.indexOf(`<section id="${card}"`);
        const end = settings.indexOf('<section id="Card', start + 1);
        return settings.slice(start, end < 0 ? undefined : end).includes(`id="${id}"`);
    });
    const expected = {
        CardSources: ['EnableGenres', 'EnableParentalRating', 'EnableAudioLanguages', 'EnableStudios', 'EnableProductionCountries', 'EnableProductionYear',
            'EnableSubtitleLanguages', 'EnableExistingTagsAsKeywords', 'MaxKeywordTagsPerItem', 'ExcludedKeywordPrefixes', 'EnableProviderIds',
            'IncludeMovies', 'IncludeSeries', 'IncludeEpisodes', 'IncludeParentSeriesMetadataOnEpisodes', 'IncludeVideos'],
        CardAutomation: ['DefaultRunMode', 'PreviewOnly', 'RunAfterLibraryScan', 'MinimumMinutesBetweenAutoRuns'],
        CardTagFormat: ['GeneratedTagPrefix', 'TagSeparator', 'ManualTagPrefix'],
        CardOutdated: ['StaleTagMode'],
        CardLimits: ['MaxItemsPerRun', 'MaxWritesPerRun', 'MaxRunMinutes', 'WriteDelayMilliseconds', 'QuietLogging']
    };
    for (const [card, ids] of Object.entries(expected)) for (const id of ids) assert.equal(owner(id), card, id);
    assert.match(settings.slice(settings.indexOf('id="CardTagFormat"')), /manual:tagger:skip[\s\S]*manual:tagger:force/);
    assert.ok(settings.includes('id="IsEnabled"'));
    assert.ok(!markup.includes('AdvancedOptions') && !markup.includes('Advanced behavior'));
    assert.ok(!markup.includes('MaintenanceSettingsButton') && !markup.includes('Tracking and legacy tag settings'));
    assert.ok(!/id="ClaimExistingGeneratedTags(ForCleanup|OnNextRun)"/.test(markup.slice(0, markup.indexOf('<script'))), 'the old claim checkboxes are gone');
    const maintenance = markup.slice(markup.indexOf('id="PanelMaintenance"'), markup.indexOf('<script'));
    for (const id of ['ForceFullScanOnNextRun', 'RebuildTrackingLedgerOnNextRun', 'EarlierInstallationChoice', 'CleanupControls']) {
        assert.ok(maintenance.includes('id="' + id + '"'), id + ' belongs to Maintenance');
    }
});

test('cards show the saved value as a sentence and open one at a time', async () => {
    const page = await readyDashboard({ EnableGenres: true, IncludeMovies: true, IncludeSeries: true, StaleTagMode: 'Preview', MaxItemsPerRun: 50, QuietLogging: true });
    assert.match(page.element('CardSourcesSentence').textContent, /Genres.*Movies, Series/);
    assert.match(page.element('CardAutomationSentence').textContent, /Preview only/);
    assert.match(page.element('CardTagFormatSentence').textContent, /meta:genre:animation/);
    assert.match(page.element('CardOutdatedSentence').textContent, /kept.*listed/i);
    assert.match(page.element('CardLimitsSentence').textContent, /50 items.*hidden/i);
    await page.go('Settings');
    await page.click('CardSourcesHead');
    assert.equal(page.element('CardSourcesBody').hidden, false);
    assert.equal(page.element('CardSourcesHead').getAttribute('aria-expanded'), 'true');
    await page.click('CardLimitsHead');
    assert.equal(page.element('CardLimitsBody').hidden, false);
    assert.equal(page.element('CardSourcesBody').hidden, true);
    assert.equal(page.element('CardSourcesHead').getAttribute('aria-expanded'), 'false');
    await page.click('CardLimitsHead');
    assert.equal(page.element('CardLimitsBody').hidden, true);
    await page.edit('MaxItemsPerRun', '0');
    await page.edit('QuietLogging', false);
    assert.match(page.element('CardLimitsSentence').textContent, /No run limits.*shown/i);
    assert.equal(page.element('SaveBar').hidden, false);
});

test('Outdated tags card sends earlier-installation tags to Maintenance', async () => {
    const page = await readyDashboard();
    await page.go('Settings');
    await page.click('CardOutdatedHead');
    await page.click('OutdatedMaintenanceLink');
    assert.equal(page.element('PanelMaintenance').hidden, false);
    assert.equal(page.focused(), page.element('EarlierInstallationChoice'));
});

test('an invalid number found by Save from another tab reveals its card and focuses the control', async () => {
    const page = await readyDashboard();
    await page.edit('MaxRunMinutes', '-3');
    await page.go('Items');
    await page.click('SaveSettingsButton');
    assert.equal(page.element('PanelSettings').hidden, false);
    assert.equal(page.element('CardLimitsBody').hidden, false);
    assert.equal(page.focused(), page.element('MaxRunMinutes'));
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
});

test('the save bar appears on every tab only while edits are unsaved', async () => {
    const page = dashboard();
    await page.open();
    const direct = { RunId: 'recorded', Summary: { RunId: 'recorded', LastRunUtc: '2026-09-14T12:00:00Z' } };
    await page.respond('MetaTagger/Preview', reviewView({ Run: direct, Changes: [previewChange({ AddedTags: ['meta:genre:drama'] })] }));
    await page.respond('MetaTagger/Runs', []);
    assert.equal(page.element('OutdatedCheckNotice').hidden, true);
    assert.equal(page.element('SaveBar').hidden, true);
    await page.edit('MaxItemsPerRun', '3');
    for (const tab of ['Settings', 'Activity', 'Items', 'Maintenance']) {
        await page.go(tab);
        assert.equal(page.element('SaveBar').hidden, false, 'unsaved edits stay visible on ' + tab);
    }
    for (const id of ['DiscardSettingsButton', 'SaveApplyButton', 'SaveSettingsButton']) assert.equal(page.element(id).disabled, false, id);
    assert.match(page.element('SaveBarMessage').textContent, /unsaved/i);
    assert.equal(page.element('UnsavedEditsNotice').hidden, false);
    await page.click('SaveSettingsButton');
    assert.equal(page.element('SaveBar').hidden, false, 'the bar stays until the save succeeds');
    await page.acceptSave({ ConfigurationRevision: 'revision-2' });
    assert.equal(page.element('SaveBar').hidden, true);
    await page.respond('MetaTagger/Preview', reviewView({ Status: 'Stale', Run: direct, Changes: [] }));
    assert.equal(page.element('OutdatedCheckNotice').hidden, false, 'saving marks the earlier check outdated');
});

test('a failed save keeps the bar and the draft', async () => {
    const page = await readyDashboard();
    await page.edit('MaxItemsPerRun', '3');
    await page.click('SaveSettingsButton');
    await page.fail('MetaTagger/Settings');
    assert.equal(page.element('SaveBar').hidden, false);
    assert.equal(page.element('MaxItemsPerRun').value, '3');
    assert.match(page.element('SaveBarMessage').textContent, /could not be saved/);
});

test('Discard restores saved values, including the earlier-installation choice, and closes the bar', async () => {
    const page = await readyDashboard({ MaxItemsPerRun: 9, ClaimExistingGeneratedTagsOnNextRun: true, GeneratedTagPrefix: 'meta' });
    await page.edit('MaxItemsPerRun', '40');
    await page.edit('GeneratedTagPrefix', 'changed');
    await page.edit('EarlierInstallationChoice', 'Every');
    await page.edit('ForceFullScanOnNextRun', true);
    assert.equal(page.element('SaveBar').hidden, false);
    await page.click('DiscardSettingsButton');
    assert.equal(String(page.element('MaxItemsPerRun').value), '9');
    assert.equal(page.element('GeneratedTagPrefix').value, 'meta');
    assert.equal(page.element('EarlierInstallationChoice').value, 'Next');
    assert.equal(Boolean(page.element('ForceFullScanOnNextRun').checked), false);
    assert.equal(page.element('SaveBar').hidden, true);
    assert.equal(page.element('TemporaryClaimTagsWarning').hidden, false);
    assert.match(page.element('CardTagFormatSentence').textContent, /meta:genre:animation/);
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
    assert.equal(page.element('RunPreviewButton').disabled, false, 'saved settings are runnable again');
});

for (const flag of ['ForceFullScanOnNextRun', 'RebuildTrackingLedgerOnNextRun', 'ClaimExistingGeneratedTagsOnNextRun']) {
    test(`saving other settings keeps ${flag} that a run already used, instead of turning it back on`, async () => {
        const page = await readyDashboard({ [flag]: true });
        await page.edit('MaxItemsPerRun', '5');
        await page.click('SaveSettingsButton');
        const save = page.sent('MetaTagger/Settings')[0].body;
        assert.deepEqual(save.NextRunActions, {}, 'an unchanged action is not requested');
        assert.strictEqual(save.Settings.MaxItemsPerRun, 5);
        // A run used the action after the page loaded it.
        await page.acceptSave({ [flag]: false });
        if (flag === 'ClaimExistingGeneratedTagsOnNextRun') {
            assert.equal(page.element('EarlierInstallationChoice').value, 'Off');
        } else {
            assert.equal(Boolean(page.element(flag).checked), false);
        }
    });
}

test('turning a used one-time action on again still saves it', async () => {
    const page = await readyDashboard({ ForceFullScanOnNextRun: false });
    await page.go('Maintenance');
    await page.edit('ForceFullScanOnNextRun', true);
    await page.click('SaveSettingsButton');
    assert.deepEqual(page.request('MetaTagger/Settings').body.NextRunActions, { ForceFullScanOnNextRun: true });
});

for (const [id, value] of [['ForceFullScanOnNextRun', true], ['RebuildTrackingLedgerOnNextRun', true], ['EarlierInstallationChoice', 'Every']]) {
    test(`${id} changed during a save stays an unsaved edit when the save finishes`, async () => {
        const page = await readyDashboard({});
        await page.go('Maintenance');
        await page.edit('MaxItemsPerRun', '5');
        await page.click('SaveSettingsButton');
        const save = page.request('MetaTagger/Settings');
        await page.edit(id, value);
        save.resolve(storedSettings(save));
        await page.tick();
        const control = page.element(id);
        assert.deepEqual(id === 'EarlierInstallationChoice' ? control.value : Boolean(control.checked), value);
        assert.match(page.element('SettingsFeedback').textContent, /unsaved/);
    });
}

test('Discard after a save restores the saved values, not the loaded ones', async () => {
    const page = await readyDashboard({ MaxItemsPerRun: 9 });
    await page.edit('MaxItemsPerRun', '20');
    await page.click('SaveSettingsButton');
    await page.acceptSave();
    await page.edit('MaxItemsPerRun', '30');
    await page.click('DiscardSettingsButton');
    assert.equal(String(page.element('MaxItemsPerRun').value), '20');
});

test('Check changes first and Apply tags now stay unavailable until draft edits are saved or discarded', async () => {
    const page = await readyDashboard();
    await page.edit('MaxItemsPerRun', '3');
    assert.equal(page.element('RunPreviewButton').disabled, true);
    assert.equal(page.element('RunApplyButton').disabled, true);
    await page.click('RunPreviewButton');
    await page.click('RunApplyButton');
    assert.equal(page.sent('MetaTagger/Settings').length, 0);
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 0);
});

test('Save & apply saves first, then selects Activity so progress is visible', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.edit('ForceFullScanOnNextRun', true);
    await page.click('SaveApplyButton');
    assert.equal(page.element('PanelMaintenance').hidden, false, 'a pending save stays where the edit was');
    await page.acceptSave();
    assert.equal(page.element('PanelActivity').hidden, false);
    assert.equal(page.element('TabActivity').getAttribute('aria-selected'), 'true');
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 1);
});

test('a failed Save & apply stays on its tab and never launches Apply', async () => {
    const page = await readyDashboard();
    await page.go('Settings');
    await page.edit('MaxItemsPerRun', '3');
    await page.click('SaveApplyButton');
    await page.fail('MetaTagger/Settings');
    assert.equal(page.element('PanelSettings').hidden, false);
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 0);
});

test('Try unsaved settings is always visible beside the cards while Settings is selected', async () => {
    assert.doesNotMatch(markup, /<details id="ExampleAside"/);
    const page = await readyDashboard();
    await page.go('Settings');
    await page.tick();
    assert.ok(page.sent('MetaTagger/Items').length, 'opening Settings searches without disclosing the panel');
    await page.respond('MetaTagger/Items', { totalCount: 1, items: [{ itemId: 'movie', name: 'Example', itemType: 'Movie' }] });
    assert.equal(page.element('ExampleResults').children.length, 1);
    await page.go('Maintenance');
    await page.edit('MaxItemsPerRun', '1');
    assert.equal(page.sent('MetaTagger/Example').length, 0, 'the example is not recalculated while hidden');
});

test('editing a Maintenance flag raises the bar and clears a removal preview and its confirmation', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    await confirmCleanup(page);
    assert.equal(page.element('ApplyCleanupButton').disabled, false);
    await page.edit('RebuildTrackingLedgerOnNextRun', true);
    assert.equal(page.element('SaveBar').hidden, false);
    assert.equal(page.element('ConfirmCleanup').checked, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    assert.equal(page.element('PreviewCleanupButton').disabled, true, 'a fresh preview needs saved settings');
    assert.equal(page.element('CleanupChanges').children.length, 0);
    await page.click('DiscardSettingsButton');
    assert.equal(page.element('PreviewCleanupButton').disabled, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
});

test('changing the earlier-installation choice invalidates the removal preview', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    await confirmCleanup(page);
    await page.edit('EarlierInstallationChoice', 'Every');
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    assert.equal(page.element('CleanupChanges').children.length, 0);
    assert.equal(page.sent('MetaTagger/Cleanup/Apply').length, 0);
});

test('changing the removal scope clears the preview and confirmation without raising the bar', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    await page.click('PreviewCleanupButton');
    await page.respond('MetaTagger/Cleanup/Preview', cleanupPreview);
    await confirmCleanup(page);
    page.element('CleanupScope').value = 'item';
    await page.event('CleanupScope', 'change');
    await page.event('MetaTaggerConfigForm', 'change', { target: page.element('CleanupScope') });
    assert.equal(page.element('ConfirmCleanup').checked, false);
    assert.equal(page.element('ApplyCleanupButton').disabled, true);
    assert.equal(page.element('SaveBar').hidden, true, 'removal controls are not settings');
});

test('earlier-installation copy names the tasks it applies to and keeps both warnings', async () => {
    const page = await readyDashboard();
    const help = () => page.element('EarlierInstallationHelp').textContent;
    await page.go('Maintenance');
    await page.edit('EarlierInstallationChoice', 'Next');
    assert.match(help(), /daily Generate metadata tags task and post-scan runs/);
    assert.match(help(), /not Apply tags now or Check changes first/);
    assert.match(help(), /clears when the daily task completes its cycle, even if some items fail/i);
    assert.match(help(), /Run Apply tags now first\. This choice skips existing items that still wait for it/);
    assert.equal(page.element('TemporaryClaimTagsWarning').hidden, false);
    assert.equal(page.element('ClaimTagsWarning').hidden, true);
    await page.edit('EarlierInstallationChoice', 'Every');
    assert.match(help(), /every library run/i);
    assert.equal(page.element('ClaimTagsWarning').hidden, false);
    assert.equal(page.element('TemporaryClaimTagsWarning').hidden, true);
    await page.edit('EarlierInstallationChoice', 'Off');
    assert.equal(page.element('ClaimTagsWarning').hidden, true);
    assert.equal(page.element('TemporaryClaimTagsWarning').hidden, true);
    for (const choice of ['Next', 'Every']) {
        await page.edit('EarlierInstallationChoice', choice);
        assert.match(help(), /records? unrecorded tags/i, choice);
    }
});

test('the removal flow warns that tagging can return and offers a way to turn it off', async () => {
    const page = await readyDashboard();
    await page.go('Maintenance');
    assert.equal(page.element('CleanupReturnWarning').hidden, false);
    assert.equal(page.element('TurnTaggingOffButton').hidden, false);
    await page.click('TurnTaggingOffButton');
    assert.equal(page.element('IsEnabled').checked, false);
    assert.equal(page.element('SaveBar').hidden, false);
    assert.equal(page.element('PreviewCleanupButton').disabled, true);
});

test('every button inside the settings form is type=button except the hidden Enter-to-save submit', () => {
    const form = markup.slice(markup.indexOf('id="MetaTaggerConfigForm"'), markup.indexOf('</form>'));
    const buttons = [...form.matchAll(/<button\b[^>]*>/g)].map(match => match[0]);
    assert.ok(buttons.length > 10);
    const submits = buttons.filter(tag => !/\btype="button"/.test(tag));
    assert.equal(submits.length, 1);
    assert.match(submits[0], /type="submit"[^>]*aria-hidden="true"/);
    for (const id of ['PreviewCleanupButton', 'ApplyCleanupButton', 'CleanupSearchButton', 'TurnTaggingOffButton']) {
        assert.match(form.match(new RegExp('<button id="' + id + '"[^>]*>'))[0], /type="button"/, id);
    }
});

test('Maintenance copy matches when next-run flags take effect and clear', () => {
    const maintenance = markup.slice(markup.indexOf('id="PanelMaintenance"'), markup.indexOf('id="SaveBar"'));
    assert.doesNotMatch(maintenance, /Nothing here runs automatically/);
    assert.match(maintenance, /take effect on the next scheduled run/);
    const nextRun = maintenance.slice(maintenance.indexOf('id="NextRunActions"'), maintenance.indexOf('id="EarlierInstallationCard"'));
    assert.match(nextRun, /only to the daily Generate metadata tags task/);
    assert.match(nextRun, /Post-scan runs use the saved default/);
    assert.match(nextRun, /clears when the cycle finishes, even if some items fail/);
    assert.match(nextRun, /run limit or falls back to preview/i);
});

test('an unconfirmed installation is surfaced with a recovery action', async () => {
    const page = dashboard();
    await page.open();
    assert.equal(page.element('InstallationRecoveryNotice').hidden, true);

    await page.respond('MetaTagger/GenerationStatus', { status: 'InstallationUnavailable', baselineStatus: 'Unavailable' });

    assert.equal(page.element('InstallationRecoveryNotice').hidden, false);
    const notice = markup.slice(markup.indexOf('id="InstallationRecoveryNotice"'), markup.indexOf('id="PanelActivity"'));
    assert.match(notice, /authorizes nothing by itself/);
    assert.match(notice, /previews only and never writes tags/);
    // Confirming restores no saved settings, so it cannot promise automatic tagging on its own.
    assert.match(notice, /review Settings afterwards before eligible later additions can receive tags automatically/);

    await page.click('ConfirmInstallationButton');
    assert.equal(page.element('ConfirmInstallationButton').disabled, true);
    await page.respond('MetaTagger/Installation/Confirm', { status: 'Ready' });

    assert.equal(page.element('InstallationRecoveryNotice').hidden, true);
    assert.equal(page.element('InstallationRecoveryFeedback').textContent, '');
});

test('a confirmed installation shows no recovery action', async () => {
    const page = dashboard();
    await page.open();

    await page.respond('MetaTagger/GenerationStatus', { status: 'Ready', baselineStatus: 'Complete' });

    assert.equal(page.element('InstallationRecoveryNotice').hidden, true);
    assert.equal(page.sent('MetaTagger/Installation/Confirm').length, 0);
});

test('a failed installation confirmation keeps the notice and allows another attempt', async () => {
    const page = dashboard();
    await page.open();
    await page.respond('MetaTagger/GenerationStatus', { status: 'InstallationUnavailable' });

    await page.click('ConfirmInstallationButton');
    await page.fail('MetaTagger/Installation/Confirm');

    assert.equal(page.element('InstallationRecoveryNotice').hidden, false);
    assert.equal(page.element('ConfirmInstallationButton').disabled, false);
    assert.match(page.element('InstallationRecoveryFeedback').textContent, /try again/);
    assert.equal(page.element('InstallationRecoveryFeedback').getAttribute('data-feedback-tone'), 'error');
});

test('library Apply follows the returned run handle and reads history only after completion', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', []);
    await page.click('RunApplyButton');
    await page.respond('MetaTagger/RunHandles/Apply', runningStatus({ RunId: 'library', State: 'Queued' }));
    await page.tick();
    await page.respond('MetaTagger/RunHandles/library', runningStatus({ RunId: 'library', ItemsScanned: 7, WritesApplied: 2 }));
    assert.match(page.element('TaskFeedback').textContent, /Items checked: 7.*Items updated: 2/);
    await page.click('RefreshRunsButton');
    assert.equal(page.sent('MetaTagger/Runs').length, 1);
    await page.tick();
    await page.respond('MetaTagger/RunHandles/library', runStatus({ RunId: 'library', WritesApplied: 3, Summary: { RunId: 'library', WritesApplied: 3 } }));
    assert.match(page.element('TaskFeedback').textContent, /Completed.*Items updated: 3/);
    assert.equal(page.sent('MetaTagger/Runs').length, 2);
});

test('reload recovers a library run handle before settings arrive without loading history', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', { ...applying, ItemsScanned: 6 });
    await page.respond('load-settings', { IsEnabled: true });
    assert.match(page.element('TaskFeedback').textContent, /Items checked: 6/);
    assert.equal(page.sent('MetaTagger/Runs').length, 0);
    await page.tick();
    assert.equal(page.sent('MetaTagger/RunHandles/saved').length, 1);
});

test('reload during a library run says Earlier activity and Latest run load when the run ends', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', { ...applying, ItemsScanned: 6 });
    await page.respond('load-settings', { IsEnabled: true });
    assert.equal(page.element('RunsFeedback').textContent, 'Earlier activity loads when the current run ends.');
    assert.equal(page.element('OverviewOutcome').textContent, 'Run in progress');
    assert.equal(page.element('OverviewCounts').textContent, 'Results show when the current run ends.');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', applied);
    await page.respond('MetaTagger/Runs', []);
    assert.equal(page.element('RunsFeedback').textContent, 'No runs yet. Select Check changes first.');
    assert.equal(page.element('OverviewOutcome').textContent, 'No runs recorded');
});

test('returning to the dashboard during a run replaces the latest run shown on the earlier visit', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'earlier', StartedUtc: '2026-10-03T12:00:01Z' })]);
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', applying);
    await page.respond('load-settings', { IsEnabled: true });
    assert.equal(page.element('OverviewOutcome').textContent, 'Run in progress');
    assert.equal(page.element('OverviewWhen').textContent, '');
    assert.equal(page.element('LatestRunDetailsButton').hidden, true);
});

test('returning to the dashboard after a run ended while the page was hidden shows the Latest run loading', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', applying);
    await page.respond('load-settings', { IsEnabled: true });
    assert.equal(page.element('OverviewOutcome').textContent, 'Run in progress');
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', null);
    assert.equal(page.element('OverviewOutcome').textContent, 'Loading latest run…');
    await page.respond('load-settings', { IsEnabled: true });
    assert.equal(page.sent('MetaTagger/Runs').length, 1);
    assert.equal(page.element('OverviewOutcome').textContent, 'Loading latest run…');
    assert.equal(page.element('OverviewCounts').textContent, '');
});

test('reload that finds an item Apply after settings load says Earlier activity loads when the run ends', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('load-settings', { IsEnabled: true });
    await page.respond('MetaTagger/RunHandles/Current', runningStatus({ RunId: 'single', ItemId: 'movie' }));
    assert.equal(page.element('RunsFeedback').textContent, 'Earlier activity loads when the current run ends.');
    assert.equal(page.element('OverviewOutcome').textContent, 'Run in progress');
    assert.equal(page.sent('MetaTagger/Runs').length, 0);
});

// The server's Review already names the recorded preview, so the Review does not wait for Earlier activity.
test('reload during a run shows the recorded preview Review while Earlier activity waits for the run', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('load-settings', { IsEnabled: true });
    await page.respond('MetaTagger/Preview', reviewView({ Source: 'Recorded', Run: { RunId: 'recorded', StartedUtc: '2026-09-14T12:00:00Z' },
        Changes: [previewChange({ ItemName: 'Recorded movie', AddedTags: ['meta:genre:drama'] })] }));
    await page.respond('MetaTagger/RunHandles/Current', applying);
    assert.equal(page.element('RunsFeedback').textContent, 'Earlier activity loads when the current run ends.');
    assert.equal(page.element('PreviewRunId').textContent, 'Run recorded');
    assert.match(page.element('PreviewContext').textContent, /^Recorded tag preview/);
    assert.match(page.element('PreviewChanges').textContent, /Recorded movie/);
    assert.equal(page.sent('MetaTagger/Runs').length, 0);
});

test('Reload preview results during a run keeps the Earlier activity and Latest run already loaded', async () => {
    const page = await readyDashboard();
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'earlier', Summary: { WritesApplied: 1 } })]);
    await page.click('RunApplyButton');
    await page.respond('MetaTagger/RunHandles/Apply', applying);
    await page.click('RefreshPreviewButton');
    assert.equal(page.sent('MetaTagger/Preview').length, 2);
    assert.equal(page.element('RunsFeedback').textContent, 'Latest 1 runs. Up to 20 runs are retained.');
    assert.equal(page.element('OverviewOutcome').textContent, 'Apply tag changes · Completed');
    assert.equal(page.sent('MetaTagger/Runs').length, 1);
});

test('starting Apply after Earlier activity failed replaces the error with the waiting status', async () => {
    const page = await readyDashboard();
    await page.fail('MetaTagger/Runs');
    await page.click('RunApplyButton');
    await page.respond('MetaTagger/RunHandles/Apply', applying);
    assert.equal(page.element('RunsFeedback').textContent, 'Earlier activity loads when the current run ends.');
    assert.equal(page.element('RunsFeedback').getAttribute('role'), 'status');
    assert.equal(page.element('RunsFeedback').getAttribute('data-feedback-tone'), 'neutral');
});

test('starting Apply while Earlier activity loads says it loads when the run ends', async () => {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    await page.respond('MetaTagger/RunHandles/Apply', applying);
    await page.respond('MetaTagger/Runs', []);
    assert.equal(page.element('RunsFeedback').textContent, 'Earlier activity loads when the current run ends.');
    assert.equal(page.element('OverviewOutcome').textContent, 'Run in progress');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', applied);
    await page.respond('MetaTagger/Runs', []);
    assert.equal(page.element('RunsFeedback').textContent, 'No runs yet. Select Check changes first.');
});

test('an Apply that finishes before its start response loads the Earlier activity it interrupted', async () => {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    await page.respond('MetaTagger/RunHandles/Apply', applied);
    assert.equal(page.sent('MetaTagger/Runs').length, 2);
    await page.respond('MetaTagger/Runs', []);
    await page.respond('MetaTagger/Runs', [savedRun]);
    assert.equal(page.element('RunsFeedback').textContent, 'Latest 1 runs. Up to 20 runs are retained.');
    assert.equal(page.element('OverviewOutcome').textContent, 'Apply tag changes · Completed');
});

test('an unconfirmed Apply with no current run reloads the Earlier activity it interrupted', async () => {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    await page.fail('MetaTagger/RunHandles/Apply');
    await page.respond('MetaTagger/RunHandles/Current', null);
    assert.equal(page.sent('MetaTagger/Runs').length, 2);
    await page.respond('MetaTagger/Runs', []);
    await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'earlier' })]);
    assert.equal(page.element('RunsFeedback').textContent, 'Latest 1 runs. Up to 20 runs are retained.');
    assert.equal(page.element('OverviewOutcome').textContent, 'Apply tag changes · Completed');
});

for (const [scope, itemId, feedbackId] of [['library', undefined, 'TaskFeedback'], ['item', 'movie', 'ItemRunFeedback']]) {
    async function followedRun() {
        const page = dashboard();
        await page.event('MetaTaggerConfigPage', 'pageshow');
        await page.respond('MetaTagger/RunHandles/Current', runningStatus({ RunId: 'followed', ItemId: itemId }));
        await page.respond('load-settings', { IsEnabled: true });
        assert.equal(page.element('RunsFeedback').textContent, 'Earlier activity loads when the current run ends.');
        await page.tick();
        return page;
    }

    test('a followed ' + scope + ' run that ends shows the Latest run loading until Earlier activity answers', async () => {
        const page = await followedRun();
        assert.equal(page.element('OverviewOutcome').textContent, 'Run in progress');
        await page.respond('MetaTagger/RunHandles/followed', runStatus({ RunId: 'followed', ItemId: itemId, Summary: { RunId: 'followed' } }));
        assert.equal(page.sent('MetaTagger/Runs').length, 1);
        assert.equal(page.element('OverviewOutcome').textContent, 'Loading latest run…');
        assert.equal(page.element('OverviewCounts').textContent, '');
        await page.respond('MetaTagger/Runs', [runView(libraryApply, { RunId: 'followed' })]);
        assert.equal(page.element('OverviewOutcome').textContent, 'Apply tag changes · Completed');
    });

    test('a followed ' + scope + ' run that ends shows the Latest run unavailable when Earlier activity fails', async () => {
        const page = await followedRun();
        await page.respond('MetaTagger/RunHandles/followed', runStatus({ RunId: 'followed', ItemId: itemId, Summary: { RunId: 'followed' } }));
        await page.fail('MetaTagger/Runs');
        assert.equal(page.element('OverviewOutcome').textContent, 'Earlier activity unavailable');
        assert.equal(page.element('OverviewCounts').textContent, 'Select Refresh activity to try again.');
    });

    test('a followed ' + scope + ' run that is gone with no current run reloads Earlier activity', async () => {
        const page = await followedRun();
        await page.fail('MetaTagger/RunHandles/followed', { status: 404 });
        assert.equal(page.sent('MetaTagger/Runs').length, 0);
        await page.respond('MetaTagger/RunHandles/Current', null);
        assert.equal(page.element(feedbackId).textContent, 'No active run was found. Check Earlier activity before you retry Apply.');
        assert.equal(page.sent('MetaTagger/Runs').length, 1);
        await page.respond('MetaTagger/Runs', [runView({ RunId: 'followed' })]);
        assert.equal(page.element('RunsFeedback').textContent, 'Latest 1 runs. Up to 20 runs are retained.');
        assert.equal(page.element('RunFeed').children.length, 1);
        assert.match(feedToggle(page, 'followed').textContent, /Completed/);
    });

    test('a followed ' + scope + ' run whose status is unavailable keeps following without reading Earlier activity', async () => {
        const page = await followedRun();
        await page.fail('MetaTagger/RunHandles/followed', { status: 500 });
        assert.equal(page.element(feedbackId).textContent, 'Run status unavailable. Retrying…');
        assert.equal(page.sent('MetaTagger/RunHandles/Current').length, 1);
        assert.equal(page.sent('MetaTagger/Runs').length, 0);
        await page.tick();
        assert.equal(page.sent('MetaTagger/RunHandles/followed').length, 2);
    });

    test('a followed ' + scope + ' run that is gone while another runs reads Earlier activity only when that run ends', async () => {
        const page = await followedRun();
        await page.fail('MetaTagger/RunHandles/followed', { status: 404 });
        await page.respond('MetaTagger/RunHandles/Current', runningStatus({ RunId: 'next', ItemId: itemId }));
        assert.equal(page.sent('MetaTagger/Runs').length, 0);
        assert.equal(page.element('RunsFeedback').textContent, 'Earlier activity loads when the current run ends.');
        await page.tick();
        await page.respond('MetaTagger/RunHandles/next', runStatus({ RunId: 'next', ItemId: itemId, Summary: { RunId: 'next', WritesApplied: 1 } }));
        assert.match(page.element(feedbackId).textContent, /Items updated: 1/);
        assert.equal(page.sent('MetaTagger/Runs').length, 1);
    });
}

test('stop targets the scheduled run handle returned by Current', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('load-settings', { IsEnabled: true });
    assert.equal(page.sent('MetaTagger/Runs').length, 0);
    await page.respond('MetaTagger/RunHandles/Current', runningStatus({ RunId: 'scheduled', Invocation: 'DefaultScheduled' }));
    await page.click('StopPreviewButton');
    assert.equal(page.request('MetaTagger/RunHandles/scheduled').method, 'DELETE');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/scheduled', runStatus({ RunId: 'scheduled', Invocation: 'DefaultScheduled', State: 'Cancelled', WritesApplied: 2,
        Summary: { RunId: 'scheduled', Invocation: 'DefaultScheduled', Outcome: 'Cancelled', OutcomeLabel: 'Stopped', Tone: 'warning', WritesApplied: 2 } }));
    assert.match(page.element('TaskFeedback').textContent, /Stopped.*Items updated: 2/);
});

test('a 409 follows the busy run handle without issuing another Apply', async () => {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    page.request('MetaTagger/RunHandles/Apply').reject({ status: 409, json: async () => runningStatus({ RunId: 'busy', ItemsScanned: 11 }) });
    await page.tick();
    assert.match(page.element('TaskFeedback').textContent, /Items checked: 11/);
    await page.click('RunApplyButton');
    assert.equal(page.sent('MetaTagger/RunHandles/Apply').length, 1);
    await page.tick();
    assert.equal(page.sent('MetaTagger/RunHandles/busy').length, 1);
});

const busy = run => ({ status: 409, json: async () => run });
const itemRunning = runningStatus({ RunId: 'single', ItemId: 'movie' });
const itemFinished = runStatus({ RunId: 'single', ItemId: 'movie', ScopeLabel: 'One item', Summary: { RunId: 'single', WritesApplied: 1 } });

test('a library start that meets an item run points to Items until that run ends', async () => {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    await page.fail('MetaTagger/RunHandles/Apply', busy(itemRunning));
    await page.tick();
    await page.respond('MetaTagger/RunHandles/single', itemRunning);
    assert.equal(page.element('TaskFeedback').textContent, 'An item run is active. Follow it in Items.');
    assert.equal(page.element('ItemRunFeedback').textContent, 'Item movie. Applying current tags…');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/single', itemFinished);
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
    assert.equal(page.element('ItemRunFeedback').textContent, 'Item movie. Completed. Items updated: 1. Failures: 0.');
});

test('an item start that meets a library run points to Activity until that run ends', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('ApplyItemButton');
    await page.fail('MetaTagger/RunHandles/Items/movie/Apply', busy(applying));
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', { ...applying, ItemsScanned: 25 });
    assert.equal(page.element('ItemRunFeedback').textContent, 'A library run is active. Follow it in Activity.');
    assert.equal(page.element('TaskFeedback').textContent, 'Applying tags. Items checked: 25 · Items updated: 0');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', applied);
    assert.equal(page.element('ItemRunFeedback').textContent, '');
    assert.match(page.element('TaskFeedback').textContent, /^Completed\. .*Items updated: 1/);
});

test('a failed library start that finds an item run points to Items until that run ends', async () => {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    await page.fail('MetaTagger/RunHandles/Apply');
    assert.equal(page.element('TaskFeedback').textContent, 'Checking for an existing run…');
    await page.respond('MetaTagger/RunHandles/Current', itemRunning);
    assert.equal(page.element('TaskFeedback').textContent, 'An item run is active. Follow it in Items.');
    assert.equal(page.element('TaskFeedback').getAttribute('data-feedback-tone'), 'neutral');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/single', itemFinished);
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
    assert.equal(page.element('ItemRunFeedback').textContent, 'Item movie. Completed. Items updated: 1. Failures: 0.');
});

test('a failed item start that finds a library run points to Activity until that run ends', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('ApplyItemButton');
    await page.fail('MetaTagger/RunHandles/Items/movie/Apply');
    assert.equal(page.element('ItemRunFeedback').textContent, 'Checking for an existing run…');
    await page.respond('MetaTagger/RunHandles/Current', applying);
    assert.equal(page.element('ItemRunFeedback').textContent, 'A library run is active. Follow it in Activity.');
    assert.equal(page.element('ItemRunFeedback').getAttribute('data-feedback-tone'), 'neutral');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', applied);
    assert.equal(page.element('ItemRunFeedback').textContent, '');
    assert.match(page.element('TaskFeedback').textContent, /^Completed\. .*Items updated: 1/);
});

// Each start leaves a pointer on its own panel while the page follows a run shown on the other panel.
async function libraryStartPointingToItems() {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    await page.fail('MetaTagger/RunHandles/Apply', busy(itemRunning));
    await page.tick();
    return page;
}
async function itemStartPointingToActivity() {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('ApplyItemButton');
    await page.fail('MetaTagger/RunHandles/Items/movie/Apply', busy(applying));
    await page.tick();
    return page;
}

test('the pointer to Items clears when the item run is gone and no run is current', async () => {
    const page = await libraryStartPointingToItems();
    await page.fail('MetaTagger/RunHandles/single', { status: 404 });
    await page.respond('MetaTagger/RunHandles/Current', null);
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
    assert.equal(page.element('ItemRunFeedback').textContent, 'No active run was found. Check Earlier activity before you retry Apply.');
});

test('the pointer to Activity clears when the library run is gone and no run is current', async () => {
    const page = await itemStartPointingToActivity();
    await page.fail('MetaTagger/RunHandles/saved', { status: 404 });
    await page.respond('MetaTagger/RunHandles/Current', null);
    assert.equal(page.element('ItemRunFeedback').textContent, '');
    assert.equal(page.element('TaskFeedback').textContent, 'No active run was found. Check Earlier activity before you retry Apply.');
});

test('the pointer to Items clears when the item run is gone and the current run is unavailable', async () => {
    const page = await libraryStartPointingToItems();
    await page.fail('MetaTagger/RunHandles/single', { status: 404 });
    await page.fail('MetaTagger/RunHandles/Current');
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
    assert.equal(page.element('ItemRunFeedback').textContent, 'Current run unavailable. Reload to check again.');
});

test('the pointer to Items stays when another item run replaces the one that is gone', async () => {
    const page = await libraryStartPointingToItems();
    await page.fail('MetaTagger/RunHandles/single', { status: 404 });
    await page.respond('MetaTagger/RunHandles/Current', runningStatus({ RunId: 'next', ItemId: 'episode' }));
    assert.equal(page.element('TaskFeedback').textContent, 'An item run is active. Follow it in Items.');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/next', runStatus({ RunId: 'next', ItemId: 'episode', Summary: { RunId: 'next', WritesApplied: 1 } }));
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
});

test('the pointer moves to the item panel when a library run replaces the item run that is gone', async () => {
    const page = await libraryStartPointingToItems();
    await page.fail('MetaTagger/RunHandles/single', { status: 404 });
    await page.respond('MetaTagger/RunHandles/Current', { ...applying, ItemsScanned: 25 });
    assert.equal(page.element('TaskFeedback').textContent, 'Applying tags. Items checked: 25 · Items updated: 0');
    assert.equal(page.element('ItemRunFeedback').textContent, 'A library run is active. Follow it in Activity.');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/saved', applied);
    assert.match(page.element('TaskFeedback').textContent, /^Completed\. .*Items updated: 1/);
    assert.equal(page.element('ItemRunFeedback').textContent, '');
});

test('the pointer to Items stays during an unsaved edit and gives way to the settings warning when the item run ends', async () => {
    const page = await libraryStartPointingToItems();
    await page.edit('IsEnabled', false);
    assert.equal(page.element('TaskFeedback').textContent, 'An item run is active. Follow it in Items.');
    assert.equal(page.element('TaskFeedback').getAttribute('data-feedback-tone'), 'neutral');
    await page.respond('MetaTagger/RunHandles/single', itemFinished);
    assert.equal(page.element('TaskFeedback').textContent, 'Save settings before running a preview.');
    assert.equal(page.element('TaskFeedback').getAttribute('data-feedback-tone'), 'warning');
});

test('the pointer to Items stays after Discard until the item run ends', async () => {
    const page = await libraryStartPointingToItems();
    await page.edit('IsEnabled', false);
    await page.click('DiscardSettingsButton');
    await page.respond('MetaTagger/RunHandles/single', itemRunning);
    assert.equal(page.element('TaskFeedback').textContent, 'An item run is active. Follow it in Items.');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/single', itemFinished);
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
});

test('the pointer to Items stays after Save until the item run ends', async () => {
    const page = await libraryStartPointingToItems();
    await page.edit('IsEnabled', false);
    await page.click('SaveSettingsButton');
    await page.acceptSave();
    await page.respond('MetaTagger/RunHandles/single', itemRunning);
    assert.equal(page.element('TaskFeedback').textContent, 'An item run is active. Follow it in Items.');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/single', itemFinished);
    assert.equal(page.element('TaskFeedback').textContent, 'Tagging is off. Turn it on in Settings and save to run a preview.');
});

test('the pointer to Items stays after Discard while recovery looks for the run that is gone', async () => {
    const page = await libraryStartPointingToItems();
    await page.fail('MetaTagger/RunHandles/single', { status: 404 });
    await page.edit('IsEnabled', false);
    await page.click('DiscardSettingsButton');
    assert.equal(page.element('TaskFeedback').textContent, 'An item run is active. Follow it in Items.');
    await page.respond('MetaTagger/RunHandles/Current', null);
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
});

test('the pointer a failed library start leaves is forgotten when the page reopens', async () => {
    const page = await readyDashboard();
    await page.click('RunApplyButton');
    await page.fail('MetaTagger/RunHandles/Apply');
    await page.respond('MetaTagger/RunHandles/Current', itemRunning);
    assert.equal(page.element('TaskFeedback').textContent, 'An item run is active. Follow it in Items.');
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', null);
    assert.equal(page.element('TaskFeedback').textContent, 'Loading settings…');
});

test('reopening after item Apply finishes replaces the old running message with confirmed writes', async () => {
    const page = await readyDashboard();
    await page.activate(page.element('PreviewChanges').children[0].children.at(-1));
    await page.click('ApplyItemButton');
    await page.respond('MetaTagger/RunHandles/Items/movie/Apply', runningStatus({ RunId: 'single', ItemId: 'movie' }));
    await page.event('MetaTaggerConfigPage', 'pagehide');
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', runStatus({ RunId: 'single', ItemId: 'movie', ScopeLabel: 'One item', Summary: { RunId: 'single', WritesApplied: 1 } }));
    assert.match(page.element('ItemRunFeedback').textContent, /Completed.*Items updated: 1/);
    assert.equal(page.element('StopItemButton').disabled, true);
});

test('Activity shows saved settings after a recovered item Apply finishes', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', runningStatus({ RunId: 'single', ItemId: 'movie' }));
    await page.respond('load-settings', { IsEnabled: true });
    assert.equal(page.element('SettingsFeedback').textContent, 'Settings loaded.');
    await page.tick();
    await page.respond('MetaTagger/RunHandles/single', runStatus({ RunId: 'single', ItemId: 'movie', ScopeLabel: 'One item', Summary: { RunId: 'single', WritesApplied: 1 } }));
    assert.match(page.element('ItemRunFeedback').textContent, /Completed.*Items updated: 1/);
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
});

test('Activity shows tagging off while a recovered item Apply is queued', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('MetaTagger/RunHandles/Current', runningStatus({ RunId: 'single', ItemId: 'movie', State: 'Queued' }));
    await page.respond('load-settings', { IsEnabled: false });
    assert.equal(page.element('TaskFeedback').textContent, 'Tagging is off. Turn it on in Settings and save to run a preview.');
    assert.equal(page.element('StopItemButton').disabled, false);
});

test('Activity follows edits, discard and save when item recovery arrives after settings', async () => {
    const page = dashboard();
    await page.event('MetaTaggerConfigPage', 'pageshow');
    await page.respond('load-settings', { IsEnabled: true, GeneratedTagPrefix: 'meta', ManualTagPrefix: 'manual', TagSeparator: ':' });
    await page.respond('MetaTagger/RunHandles/Current', runningStatus({ RunId: 'single', ItemId: 'movie' }));
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
    await page.edit('IsEnabled', false);
    assert.equal(page.element('TaskFeedback').textContent, 'Save settings before running a preview.');
    await page.click('DiscardSettingsButton');
    assert.equal(page.element('TaskFeedback').textContent, 'Ready to preview with saved settings.');
    await page.edit('IsEnabled', false);
    await page.click('SaveSettingsButton');
    await page.acceptSave();
    assert.equal(page.element('TaskFeedback').textContent, 'Tagging is off. Turn it on in Settings and save to run a preview.');
    assert.equal(page.element('StopItemButton').disabled, false);
});
