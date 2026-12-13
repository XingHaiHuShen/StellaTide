"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const { registerHooks } = require("node:module");

class Setting {
    constructor() {
        this.controlEl = { createSpan: () => ({ style: {}, setText(text) { this.text = text; } }) };
    }
    setName(name) { this.name = name; return this; }
    setDesc() { return this; }
    addToggle(callback) { callback({ setValue() { return this; }, onChange() {} }); }
}

// Use the real plugin lifecycle without loading Obsidian or writing a vault.
const hook = registerHooks({
    resolve(name, context, next) {
        if (name !== "obsidian") return next(name, context);
        return { shortCircuit: true, url: "test:obsidian", format: "commonjs" };
    },
    load(url, context, next) {
        if (url !== "test:obsidian") return next(url, context);
        return { shortCircuit: true, format: "commonjs",
            source: `module.exports = { Plugin: class {}, PluginSettingTab: class {}, Setting: ${Setting} };` };
    }
});
const Bridge = require("../stellatide-bridge/main");
hook.deregister();

async function load(data) {
    const plugin = new Bridge();
    plugin.app = { workspace: { on() {}, onLayoutReady() {} } };
    plugin.addSettingTab = tab => { plugin.tab = tab; };
    plugin.registerDomEvent = plugin.registerInterval = plugin.registerEvent = () => {};
    plugin.loadData = async () => {
        if (data instanceof Error) throw data;
        return data;
    };
    plugin.saveData = async value => { plugin.saved = value; };
    await plugin.onload();
    return plugin;
}

test("read sync defaults on, persists both choices and disables before saving",
    { skip: process.platform !== "win32" }, async () => {
        global.window = { setInterval() {} };
        global.document = {};
        const plugin = await load(null);
        assert.equal(plugin.syncCodexReadState, true);
        assert.equal(plugin.tab.plugin, plugin);
        const changes = [];
        plugin.adapter = { setSyncEnabled: value => changes.push(value), dispose() {} };
        const saving = plugin.setReadSync(false);
        assert.deepEqual(changes, [false]);
        await saving;
        assert.deepEqual(plugin.saved, { syncCodexReadState: false });
        const reopened = await load(plugin.saved);
        assert.equal(reopened.syncCodexReadState, false);
        await reopened.setReadSync(true);
        assert.equal((await load(reopened.saved)).syncCodexReadState, true);
        plugin.onunload();
        reopened.onunload();
    });

test("unreadable or invalid settings and failed writes cannot enable read sync",
    { skip: process.platform !== "win32" }, async () => {
        global.window = { setInterval() {} };
        global.document = {};
        for (const data of [new Error("busy"), { syncCodexReadState: "false" }, []]) {
            const plugin = await load(data);
            assert.equal(plugin.syncCodexReadState, false);
            plugin.saveData = async () => { throw Error("busy"); };
            await assert.rejects(plugin.setReadSync(true));
            assert.equal(plugin.syncCodexReadState, false);
            plugin.onunload();
        }
    });

test("the live connection row tracks the installed provider and recovers without reopening settings",
    { skip: process.platform !== "win32" }, async t => {
        global.window = { setInterval() {} };
        global.document = { documentElement: { lang: "zh-CN" } };
        const plugin = await load(null);
        let provider;
        plugin.app.plugins = { getPlugin: name => name === "realclaudian" && provider };
        plugin.transport = { publish() {}, clear() {} };
        plugin.tab.containerEl = { empty() {} };
        plugin.tab.display();
        const { connection, badge } = plugin.tab;
        assert.equal(connection.name, "Claudian");
        assert.equal(badge.text, "● 未连接");
        provider = {
            manifest: { id: "realclaudian", version: "2.3.57" },
            chatHost: { getConversationMetadata() {} },
            sessionRuntimes: { get() {} }
        };
        plugin.refresh();
        assert.equal(connection.name, "Claudian 2.3.57");
        assert.equal(badge.text, "● 接口不兼容");
        provider.sessionRuntimes.getAll = () => [];
        plugin.refresh();
        assert.equal(badge.text, "● 已连接");
        provider.manifest.version = "3.0.1";
        plugin.refresh();
        assert.equal(connection.name, "Claudian 3.0.1");
        assert.equal(badge.text, "● 已连接");
        const adapter = plugin.adapter;
        provider = { ...provider };
        plugin.refresh();
        assert.notEqual(plugin.adapter, adapter);
        const warn = t.mock.method(console, "warn", () => {});
        provider.sessionRuntimes.getAll = () => { throw Error("private failure details"); };
        plugin.refresh();
        plugin.refresh();
        assert.equal(plugin.adapter, null);
        assert.equal(badge.text, "● 暂时不可用");
        assert.equal(warn.mock.callCount(), 1);
        assert.doesNotMatch(warn.mock.calls[0].arguments.join(" "), /private/);
        provider.sessionRuntimes.getAll = () => [];
        plugin.refresh();
        assert.equal(badge.text, "● 已连接");
        provider._loaded = false;
        plugin.refresh();
        assert.equal(plugin.adapter, null);
        assert.equal(badge.text, "● 未连接");
        plugin.tab.hide();
        provider._loaded = true;
        plugin.refresh();
        assert.equal(badge.text, "● 未连接");
        global.document.documentElement.lang = "en";
        plugin.tab.display();
        assert.equal(plugin.tab.badge.text, "● Connected");
        plugin.onunload();
    });
