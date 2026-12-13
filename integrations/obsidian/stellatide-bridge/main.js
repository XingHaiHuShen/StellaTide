"use strict";

const { Plugin, PluginSettingTab, Setting, Notice } = require("obsidian");
const path = require("node:path");
const { createAdapter } = require("./claudian");
const { createTransport } = require("./transport");

const chinese = () => document.documentElement.lang.toLowerCase().startsWith("zh");

class BridgeSettings extends PluginSettingTab {
    constructor(app, plugin) {
        super(app, plugin);
        this.plugin = plugin;
    }

    display() {
        const { containerEl, plugin } = this;
        containerEl.empty();
        new Setting(containerEl)
            .setName(chinese() ? "同步 Codex 已读状态" : "Sync Codex read status")
            .setDesc(chinese()
                ? "在 Claudian 查看最新回复时，也将本机 Codex 中的对应对话标为已读。关闭后仍会清除星汐提醒。"
                : "Viewing the latest reply in Claudian also marks the local Codex conversation as read. When off, StellaTide still clears its own reminder.")
            .addToggle(toggle => toggle.setValue(plugin.syncCodexReadState).onChange(async enabled => {
                toggle.setDisabled(true);
                try {
                    await plugin.setReadSync(enabled);
                } catch {
                    new Notice(chinese() ? "设置保存失败。请在重启后检查同步开关。" :
                        "Could not save the setting. Check read sync after restarting.");
                } finally {
                    toggle.setValue(plugin.syncCodexReadState).setDisabled(false);
                }
            }));
    }
}

module.exports = class StellaTideBridge extends Plugin {
    async onload() {
        if (process.platform !== "win32" || !process.env.LOCALAPPDATA) return;
        this.stopped = false;
        try {
            const data = await this.loadData();
            this.syncCodexReadState = data == null || data.syncCodexReadState === true ||
                (typeof data === "object" && !Array.isArray(data) && !Object.hasOwn(data, "syncCodexReadState"));
        } catch {
            this.syncCodexReadState = false;
        }
        if (this.stopped) return;
        this.addSettingTab(new BridgeSettings(this.app, this));
        const schedule = () => {
            if (this.stopped || this.timer != null) return;
            this.timer = window.setTimeout(() => {
                this.timer = null;
                this.refresh();
            }, 0);
        };
        this.schedule = schedule;
        const workspace = this.app.workspace;
        this.settled = new Set();
        this.registerEvent(workspace.on("claudian:interaction-settled", event => {
            const key = this.adapter?.settledApproval(event);
            if (key) this.settled.add(key);
            schedule();
        }));
        for (const event of ["claudian:interaction-requested", "claudian:turn-ended",
            "active-leaf-change", "layout-change"]) {
            this.registerEvent(workspace.on(event, schedule));
        }
        this.registerDomEvent(document, "visibilitychange", schedule);
        this.registerDomEvent(window, "focus", schedule);
        this.registerDomEvent(window, "blur", schedule);
        this.registerInterval(window.setInterval(schedule, 300));
        workspace.onLayoutReady(schedule);
    }

    async setReadSync(enabled) {
        if (!enabled) {
            this.syncCodexReadState = false;
            this.adapter?.setSyncEnabled(false);
        }
        await this.saveData({ syncCodexReadState: enabled });
        if (enabled && !this.stopped) {
            this.syncCodexReadState = true;
            this.adapter?.setSyncEnabled(true);
        }
    }

    refresh() {
        if (this.stopped) return;
        try {
            const plugin = this.app.plugins.getPlugin("realclaudian");
            if (!plugin || plugin !== this.provider || plugin._loaded === false ||
                plugin.manifest?.version !== "2.3.57" || !plugin.sessionRuntimes) {
                this.detach();
                if (!plugin || plugin._loaded === false || !plugin.sessionRuntimes) return;
                if (plugin.manifest?.version !== "2.3.57") {
                    this.status = "unsupported";
                    return;
                }
                this.transport ??= createTransport(path.join(process.env.LOCALAPPDATA, "StellaTide", "bridge-v1"),
                    this.app.appId || this.app.vault.adapter.getBasePath());
                this.adapter = createAdapter(plugin, this.transport.acknowledge, this.schedule, this.syncCodexReadState);
                this.provider = plugin;
            }
            const waits = this.adapter.sample();
            this.transport.publish(waits, Date.now(), this.settled);
            this.status = "connected";
        } catch {
            // Keep all diagnostics independent of exception text and user data.
            if (this.status !== "unavailable") console.warn("StellaTide Bridge: data temporarily unavailable.");
            this.status = "unavailable";
        } finally {
            this.settled.clear();
        }
    }

    detach() {
        this.adapter?.dispose();
        this.adapter = null;
        this.provider = null;
        this.status = "idle";
        this.transport?.clear();
    }

    onunload() {
        this.stopped = true;
        if (this.timer != null) window.clearTimeout(this.timer);
        this.timer = null;
        try { this.detach(); } catch { /* The heartbeat also expires after a crash. */ }
    }
};
