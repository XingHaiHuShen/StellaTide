"use strict";

const { Plugin, PluginSettingTab, Setting, Notice } = require("obsidian");
const path = require("node:path");
const { createAdapter, supportsProvider } = require("./claudian");
const { createTransport } = require("./transport");
const { listenForTitles } = require("./titles");

const chinese = () => document.documentElement.lang.toLowerCase().startsWith("zh");
const statuses = {
    idle: ["未连接", "Disconnected", "muted"],
    connected: ["已连接", "Connected", "success"],
    unsupported: ["接口不兼容", "Incompatible interface", "warning"],
    unavailable: ["暂时不可用", "Temporarily unavailable", "error"]
};

class BridgeSettings extends PluginSettingTab {
    constructor(app, plugin) {
        super(app, plugin);
        this.plugin = plugin;
    }

    display() {
        const { containerEl, plugin } = this;
        containerEl.empty();
        this.connection = new Setting(containerEl);
        this.badge = this.connection.controlEl.createSpan({ attr: { role: "status" } });
        this.updateStatus();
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

    updateStatus() {
        if (!this.connection) return;
        const { status, version } = this.plugin;
        const [zh, en, color] = statuses[status];
        this.connection.setName(version ? "Claudian " + version : "Claudian");
        this.badge.style.color = "var(--text-" + color + ")";
        this.badge.setText("● " + (chinese() ? zh : en));
    }

    hide() {
        this.connection = this.badge = null;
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
        this.status = "idle";
        this.settingsTab = new BridgeSettings(this.app, this);
        this.addSettingTab(this.settingsTab);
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
        const { status, version } = this;
        try {
            const plugin = this.app.plugins.getPlugin("realclaudian");
            this.version = plugin?.manifest?.version;
            if (!supportsProvider(plugin)) {
                this.detach();
                this.status = !plugin || plugin._loaded === false ? "idle" : "unsupported";
                return;
            }
            if (plugin !== this.provider || plugin.sessionRuntimes !== this.pool) {
                this.detach();
                this.transport ??= createTransport(path.join(process.env.LOCALAPPDATA, "StellaTide", "bridge-v1"),
                    this.app.appId || this.app.vault.adapter.getBasePath());
                this.adapter = createAdapter(plugin, this.transport.acknowledge, this.schedule, this.syncCodexReadState,
                    () => this.app.plugins.getPlugin("realclaudian") === plugin);
                this.provider = plugin;
                this.pool = plugin.sessionRuntimes;
                this.stopTitles = listenForTitles(this.transport.vaultId,
                    (keyFor, wanted) => this.adapter?.titles(keyFor, wanted));
            }
            const waits = this.adapter.sample();
            this.transport.publish(waits, Date.now(), this.settled);
            this.status = this.adapter.compatible ? "connected" : "unsupported";
        } catch {
            // Keep all diagnostics independent of exception text and user data.
            try { this.detach(); } catch { /* A failed clear expires with the heartbeat. */ }
            if (status !== "unavailable") console.warn("StellaTide Bridge: data temporarily unavailable.");
            this.status = "unavailable";
        } finally {
            this.settled.clear();
            if (status !== this.status || version !== this.version) this.settingsTab.updateStatus();
        }
    }

    detach() {
        this.stopTitles?.();
        this.stopTitles = null;
        if (!this.adapter) return;
        this.adapter.dispose();
        this.adapter = null;
        this.provider = this.pool = null;
        this.transport?.clear();
    }

    onunload() {
        this.stopped = true;
        if (this.timer != null) window.clearTimeout(this.timer);
        this.timer = null;
        this.settingsTab?.hide();
        try { this.detach(); } catch { /* The heartbeat also expires after a crash. */ }
    }
};
