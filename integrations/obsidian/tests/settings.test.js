"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const { registerHooks } = require("node:module");

// Use the real plugin lifecycle without loading Obsidian or writing a vault.
const hook = registerHooks({
    resolve(name, context, next) {
        if (name !== "obsidian") return next(name, context);
        return { shortCircuit: true, url: "test:obsidian", format: "commonjs" };
    },
    load(url, context, next) {
        if (url !== "test:obsidian") return next(url, context);
        return { shortCircuit: true, format: "commonjs",
            source: "module.exports = { Plugin: class {}, PluginSettingTab: class {} };" };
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
