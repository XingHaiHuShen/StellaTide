"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const { createAdapter } = require("../stellatide-bridge/claudian");

const threadId = "11111111-1111-4111-8111-111111111111";
const turnId = "22222222-2222-4222-8222-222222222222";
const otherId = "33333333-3333-4333-8333-333333333333";
const completed = { threadId, turnId, outcome: "completed" };
const scope = "requested:instance:local";
const forbidden = () => assert.fail("Only metadata may be accessed");

function assistant(id = turnId) {
    return { role: "assistant", turnId: scope, assistantMessageId: id, completedAt: 123,
        get content() { return forbidden(); }, get contentBlocks() { return forbidden(); } };
}

function fixture(conversationId = "internal", isCurrentProvider) {
    const listeners = new Set();
    const subscribe = fn => {
        const listener = () => fn();
        listeners.add(listener);
        return () => listeners.delete(listener);
    };
    const doc = { hasFocus: () => true, visibilityState: "visible", elementFromPoint: () => el };
    const el = {
        ownerDocument: doc, contains: hit => hit === el,
        getBoundingClientRect: () => ({ width: 200, height: 160, left: 100, top: 50 }),
        get textContent() { return forbidden(); }
    };
    const pending = new Map();
    const model = {
        presentation: { isVisible: () => true, messagesEl: el },
        hasQueuedInput: false, hydrationState: "ready", historyRefresh: null, inlinePrompts: { pending, listPending: forbidden },
        state: { messages: [assistant()], response: { messageId: null }, hasPendingConversationSave: false },
        conversationController: { hasPendingPersistence: false },
        acknowledgeReviewIfVisible: forbidden, hydrate: forbidden
    };
    const binding = { providerId: "codex", bindingId: "binding", providerGeneration: 7, closed: false };
    const metadata = { providerId: "codex", sessionId: threadId, providerState: { threadId } };
    const requests = new Map();
    const thread = { parentId: null, abandoned: false };
    const session = {
        providerId: "codex", config: { lifecycle: "persistent" }, sessionInstanceId: "instance",
        connection: { scope: { threads: new Map([[threadId, thread]]) } },
        disposal: { started: false }, serverRequestRouter: { pendingByNativeKey: requests }, threadId, activeRun: null
    };
    const lease = { owner: "chat", isCurrent: () => true, session };
    const leases = new Set([lease]);
    const rt = {
        conversationId, providerId: "codex", identityRevision: 1, isDisposed: false,
        isMainWorking: false, isConversationBusy: false,
        turns: { subscribe, streamGeneration: 1, isActive: false },
        attention: { subscribe, attention: null, acknowledgeReview: forbidden },
        subscribeHydrated: subscribe,
        peekModel: model, get model() { return forbidden(); },
        executionCoordinator: {
            snapshot: null,
            isEventContextCurrent: ctx => ctx.session === session && ctx.conversationId === conversationId &&
                ctx.bindingId === binding.bindingId && ctx.providerGeneration === binding.providerGeneration
        }
    };
    const pool = new Map([[rt.conversationId, rt]]);
    const plugin = {
        manifest: { id: "realclaudian", version: "2.3.59" },
        sessionRuntimes: { getAll: () => [...pool.values()], get: id => pool.get(id) },
        chatHost: {
            getConversationMetadata: id => id === conversationId ? metadata : undefined,
            executionPersistence: { executionBindings: new Map([[rt.conversationId, binding]]) }
        },
        executionLifecycleRegistry: { states: new Map([["codex", { leases }]]) }
    };
    const reads = [];
    let changes = 0;
    const adapter = createAdapter(plugin, event => reads.push(event), () => changes++, isCurrentProvider);
    function start(id = turnId) {
        rt.turns.streamGeneration++;
        rt.turns.isActive = true;
        rt.executionCoordinator.snapshot = { providerId: "codex", providerSessionId: threadId };
        model.state.messages = [{ role: "assistant", turnId: scope }];
        const run = { sessionInstanceId: "instance", turnId: "local", isTerminal: false,
            get events() { return forbidden(); } };
        const native = id ? { phase: "bound", threadId, turnId: id } : { phase: "submitted", threadId };
        session.activeRun = { run, native };
        return session.activeRun;
    }
    function finish(status = "completed") {
        const active = session.activeRun;
        const completion = { status, get errorMessage() { return forbidden(); } };
        active.native = { ...active.native, phase: "completed", completion };
        active.run.isTerminal = true;
        if (status === "completed") model.state.messages = [assistant(active.native.turnId)];
        session.activeRun = null;
        rt.turns.isActive = false;
    }
    function prompt(id, kind, thread = threadId) {
        pending.set(id, { kind, get input() { return forbidden(); }, get approval() { return forbidden(); } });
        requests.set(thread + "\0" + id, { interaction: { interactionId: id } });
    }
    function visit() {
        doc.hasFocus = () => false;
        adapter.sample();
        doc.hasFocus = () => true;
        adapter.sample();
    }
    return { plugin, rt, lease, leases, model, binding, session, metadata, thread, pending, doc,
        pool, reads, listeners, changes: () => changes, start, finish, prompt, visit, ...adapter,
        get compatible() { return adapter.compatible; } };
}

const titleKey = id => id === threadId ? "wanted" : "other";
const lookup = f => f.titles(titleKey, new Set(["wanted"]));

function tabFixture() {
    const f = fixture();
    f.metadata.title = "保存的会话名";
    const tab = {
        id: "tab", providerId: "codex", conversationId: f.rt.conversationId, lifecycleState: "open",
        session: { runtime: f.rt }, label: "自定义标签", get state() { return forbidden(); }
    };
    const manager = { getTabIdentities: () => [tab], isTabLive: id => id === tab.id };
    f.plugin.chatHost.getAllViews = () => [{ getTabManager: () => manager }];
    return { f, tab, manager };
}

test("hover follows the exact live tab label and reverts to the saved title after reset", () => {
    const { f, tab, manager } = tabFixture();
    const unrelated = Object.create(tab);
    unrelated.conversationId = "another";
    Object.defineProperty(unrelated, "label", { get: forbidden });
    manager.getTabIdentities = () => [unrelated, tab];
    assert.equal(lookup(f).get("wanted"), "自定义标签");
    tab.label = "  改名后\n的标签  ";
    assert.equal(lookup(f).get("wanted"), "改名后 的标签");
    f.start();
    assert.equal(lookup(f).get("wanted"), "改名后 的标签");
    tab.label = null;
    assert.equal(lookup(f).get("wanted"), f.metadata.title);
    tab.label = "新的标签";
    f.metadata.title = null;
    assert.equal(lookup(f).get("wanted"), "新的标签");
    assert.deepEqual(f.reads, []);
    assert.equal(f.listeners.size, 0);
});

test("unrequested labels are not read and ambiguous or unavailable tabs fall back to metadata", () => {
    for (const change of [
        (f, tab) => tab.session.runtime = {},
        (f, tab) => tab.providerId = "claude",
        (f, tab) => tab.lifecycleState = "closing",
        (f, tab) => tab.conversationId = "another",
        (f, tab) => tab.label = "  ",
        (f, tab, manager) => manager.isTabLive = () => false,
        (f, tab, manager) => manager.getTabIdentities = () => { throw Error("view detached"); },
        (f, tab) => Object.defineProperty(tab, "label", { get() { throw Error("tab closed"); } }),
        (f, tab) => {
            const [first] = f.plugin.chatHost.getAllViews();
            const second = Object.create(tab);
            second.label = "另一个窗口的标签";
            f.plugin.chatHost.getAllViews = () => [first, { getTabManager: () =>
                ({ getTabIdentities: () => [second], isTabLive: () => true }) }];
        }
    ]) {
        const { f, tab, manager } = tabFixture();
        change(f, tab, manager);
        assert.equal(lookup(f).get("wanted"), f.metadata.title, String(change));
    }
    const { f, tab } = tabFixture();
    let checked = 0;
    Object.defineProperty(tab, "label", { get() { checked++; return "ignored"; } });
    assert.deepEqual(f.titles(titleKey, new Set(["other"])), new Map());
    f.metadata.providerState.threadId = otherId;
    assert.deepEqual(lookup(f), new Map());
    assert.equal(checked, 0);
});

test("hover reads only the requested metadata title, follows renames and never visits the chat", () => {
    const f = fixture();
    Object.defineProperty(f.rt, "peekModel", { get: forbidden });
    Object.defineProperty(f.metadata, "preview", { get: forbidden });
    Object.defineProperty(f.metadata, "messages", { get: forbidden });
    let title = "  星汐\r\n面板\t标题  ";
    let reads = 0;
    Object.defineProperty(f.metadata, "title", { get() { reads++; return title; } });
    assert.deepEqual(f.titles(titleKey, new Set()), new Map());
    assert.deepEqual(f.titles(titleKey, new Set(["other"])), new Map());
    assert.equal(reads, 0);
    assert.deepEqual(lookup(f), new Map([["wanted", "星汐 面板 标题"]]));
    f.start();
    title = "新名字";
    assert.deepEqual(lookup(f), new Map([["wanted", "新名字"]]));
    for (title of [undefined, null, "  \t", 123]) assert.deepEqual(lookup(f), new Map());
    assert.equal(f.listeners.size, 0);
    assert.deepEqual(f.reads, []);
    assert.equal(f.changes(), 0);
    f.dispose();
    title = "closed";
    assert.deepEqual(lookup(f), new Map());
});

test("a stale, ambiguous, fork or side runtime cannot supply a title through the summary list", () => {
    for (const change of [
        f => delete f.metadata.providerState.threadId,
        f => f.metadata.sessionId = otherId,
        f => f.metadata.providerState.threadId = "invalid",
        f => f.metadata.id = "wrong",
        f => f.metadata.providerId = "claude",
        f => f.metadata.providerState.forkSource = {},
        f => f.metadata.providerState.pendingForkTarget = {},
        f => f.metadata.origin = { kind: "session-tool", conversationId: "main" },
        f => f.rt.isDisposed = true,
        f => f.rt.providerId = "claude",
        f => f.rt.executionCoordinator.snapshot.providerSessionId = otherId,
        f => f.rt.executionCoordinator.snapshot.status = "invalidated",
        f => f.binding.closed = true,
        f => f.lease.owner = "side",
        f => f.thread.parentId = otherId,
        f => f.thread.abandoned = true,
        f => f.leases.add({ ...f.lease }),
        f => f.session.config.lifecycle = "ephemeral",
        f => f.session.activeRun.native.threadId = otherId,
        f => f.session.activeRun.run.sessionInstanceId = "side",
        f => f.rt.executionCoordinator.isEventContextCurrent = () => false,
        f => f.plugin.chatHost.getConversationMetadata = () => { f.rt.identityRevision++; return f.metadata; },
        f => f.plugin.chatHost.getConversationMetadata = () => { f.pool.clear(); return f.metadata; },
        f => f.plugin.chatHost.getConversationMetadata = () => { f.plugin._loaded = false; return f.metadata; }
    ]) {
        const f = fixture();
        f.start();
        f.metadata.title = "wrong";
        f.plugin.chatHost.getConversationList = () => [{ id: f.rt.conversationId, providerId: "codex" }];
        change(f);
        assert.deepEqual(lookup(f), new Map(), String(change));
    }
});

test("hover accepts only loaded Codex main-chat metadata for closed tabs and rejects conflicting names", () => {
    const f = fixture();
    const closed = { id: "closed", providerId: "codex", get title() { return forbidden(); } };
    const meta = { id: closed.id, providerId: "codex", providerState: { threadId }, title: "来自已关闭标签" };
    const host = f.plugin.chatHost;
    host.getConversationList = () => [
        { id: "missing", providerId: "codex" }, { id: "other", providerId: "claude" }, closed
    ];
    host.getConversationMetadata = id => {
        if (id === "missing") throw Error("unavailable");
        if (id === closed.id) return meta;
        return f.metadata;
    };
    host.ensureConversationMetadataLoaded = forbidden;
    f.pool.clear();
    assert.deepEqual(lookup(f), new Map([["wanted", meta.title]]));
    closed.origin = { kind: "fork" };
    assert.deepEqual(lookup(f), new Map());
    delete closed.origin;
    meta.providerState.pendingForkTarget = {};
    assert.deepEqual(lookup(f), new Map());
    delete meta.providerState.pendingForkTarget;
    f.pool.set(f.rt.conversationId, f.rt);
    f.metadata.title = meta.title;
    assert.deepEqual(lookup(f), new Map([["wanted", meta.title]]));
    f.metadata.title = "同一线程的其他名称";
    assert.deepEqual(lookup(f), new Map([["wanted", null]]));
});

test("a group hover keeps current and closed titles paired to their exact requested thread", () => {
    const f = fixture();
    f.metadata.title = "打开的会话";
    const closed = { id: "closed", providerId: "codex", sessionId: otherId,
        providerState: { threadId: otherId }, title: "另一个会话" };
    const host = f.plugin.chatHost;
    host.getConversationList = () => [{ id: closed.id, providerId: "codex" }];
    host.getConversationMetadata = id => id === closed.id ? closed : f.metadata;
    const requested = new Set(["other", "wanted"]);
    assert.deepEqual(f.titles(titleKey, requested), new Map([["wanted", f.metadata.title], ["other", closed.title]]));
    closed.title = "改名后的会话";
    assert.deepEqual(f.titles(titleKey, new Set(["other"])), new Map([["other", closed.title]]));
    closed.sessionId = threadId;
    assert.deepEqual(f.titles(titleKey, requested), new Map([["wanted", f.metadata.title]]));
});

test("optional title lookups are bounded and isolated from normal receipt delivery", () => {
    const f = fixture();
    let inspected = 0;
    const host = f.plugin.chatHost;
    host.getConversationList = () => Array.from({ length: 600 }, (_, index) =>
        ({ id: "closed-" + index, providerId: "codex" }));
    host.getConversationMetadata = id => {
        if (id === f.rt.conversationId) return f.metadata;
        inspected++;
        return null;
    };
    assert.deepEqual(lookup(f), new Map());
    assert.equal(inspected, 256);
    host.getConversationList = () => { throw Error("unavailable"); };
    f.metadata.title = "当前会话";
    assert.deepEqual(lookup(f), new Map([["wanted", f.metadata.title]]));
    f.sample();
    f.start(otherId);
    f.sample();
    f.finish();
    f.sample();
    assert.deepEqual(f.reads, [{ ...completed, turnId: otherId }]);
    assert.equal(f.compatible, true);
});

test("already open history is only acknowledged on a later visible visit, once", () => {
    const f = fixture();
    f.model.state.messages[0].turnId = "turn-7"; // Restored local index is not the native ID.
    f.sample();
    f.sample();
    assert.deepEqual(f.reads, []);
    f.model.presentation.isVisible = () => false;
    f.sample();
    f.model.presentation.isVisible = () => true;
    f.sample();
    f.sample();
    assert.deepEqual(f.reads, [completed]);
});

test("first hydration of a still-attaching tab is not a new visit", () => {
    const f = fixture();
    const view = f.model.presentation;
    f.model.presentation = null;
    f.model.hydrationState = "loading";
    f.sample();
    f.model.presentation = view;
    f.model.hydrationState = "ready";
    f.sample();
    assert.deepEqual(f.reads, []);
    f.start(otherId);
    f.sample();
    f.finish();
    f.sample();
    assert.deepEqual(f.reads, [{ threadId, turnId: otherId, outcome: "completed" }]);
});

test("a review may clear before hydration or while another window covers the chat", () => {
    const f = fixture();
    f.doc.hasFocus = () => false;
    f.rt.attention.attention = { kind: "review" };
    f.sample();
    f.rt.attention.attention = null;
    f.sample();
    f.doc.hasFocus = () => true;
    f.model.hydrationState = "failed";
    f.sample();
    f.model.hydrationState = "ready";
    f.doc.elementFromPoint = () => ({});
    f.sample();
    f.doc.elementFromPoint = () => f.model.presentation.messagesEl;
    f.rt.attention.attention = { kind: "action-required" };
    f.sample();
    assert.deepEqual(f.reads, []);
    f.rt.attention.attention = null;
    f.sample();
    assert.deepEqual(f.reads, [completed]);
});

test("a short completed run between polls uses only the final native assistant ID", () => {
    const f = fixture();
    f.model.state.messages = [assistant(otherId)];
    f.sample();
    f.start();
    f.finish();
    f.model.state.response.messageId = "finishing";
    f.sample();
    f.model.state.response.messageId = null;
    f.model.conversationController.hasPendingPersistence = true;
    f.sample();
    assert.deepEqual(f.reads, []);
    f.model.conversationController.hasPendingPersistence = false;
    f.sample();
    assert.deepEqual(f.reads, [completed]);
});

test("a hidden native failure is acknowledged after opening its exact run", () => {
    const f = fixture();
    f.start();
    f.sample();
    f.model.presentation.isVisible = () => false;
    f.finish("failed");
    f.rt.attention.attention = { kind: "review", outcome: "error" };
    f.sample();
    assert.deepEqual(f.reads, []);
    f.model.presentation.isVisible = () => true;
    f.rt.attention.attention = null;
    f.sample();
    assert.deepEqual(f.reads, [{ threadId, turnId, outcome: "failed" }]);
});

test("a fast failure gets its native ID after the run was first observed", () => {
    const f = fixture();
    const active = f.start(null);
    assert.deepEqual(f.sample(), []);
    active.native = { phase: "bound", threadId, turnId };
    f.finish("failed");
    f.sample();
    assert.deepEqual(f.reads, [{ threadId, turnId, outcome: "failed" }]);
});

test("replacing a visible model does not acknowledge its history during reload", () => {
    const f = fixture();
    f.sample();
    f.rt.peekModel = { ...f.model };
    f.sample();
    f.rt.identityRevision++;
    f.sample();
    assert.equal(f.listeners.size, 3);
    assert.deepEqual(f.reads, []);
    f.doc.visibilityState = "hidden";
    f.sample();
    f.doc.visibilityState = "visible";
    f.sample();
    assert.deepEqual(f.reads, [completed]);
});

test("a cancellation, transport error, stale binding or another turn cannot certify failure", () => {
    for (const change of [
        (f, active) => active.native.completion = null,
        (f, active) => active.native.turnId = otherId,
        (f, active) => active.native.completion.status = "interrupted",
        (f, active) => active.run.isCancellationRequested = true,
        f => f.binding.bindingId = "replaced",
        f => f.model.state.messages[0].turnId = "requested:instance:different",
        f => f.model.state.messages[0].isInterrupt = true,
        f => f.model.state.messages[0] = assistant(otherId)
    ]) {
        const f = fixture();
        const active = f.start();
        f.sample();
        f.finish("failed");
        change(f, active);
        f.sample();
        assert.deepEqual(f.reads, []);
        f.dispose();
    }
});

test("queued input blocks a local receipt until the current reply is settled", () => {
    const f = fixture();
    f.start();
    f.sample();
    f.finish();
    f.model.hasQueuedInput = true;
    f.sample();
    assert.equal(f.compatible, true);
    assert.deepEqual(f.reads, []);
    f.model.hasQueuedInput = false;
    f.model.state.hasPendingConversationSave = true;
    f.sample();
    assert.deepEqual(f.reads, []);
    f.model.state.hasPendingConversationSave = false;
    f.sample();
    assert.deepEqual(f.reads, [completed]);
});

test("a missing or invalid queue indicator suspends observations until a fresh visit", () => {
    for (const invalid of [undefined, null, 0, "false"]) {
        const f = fixture();
        f.model.hasQueuedInput = invalid;
        f.sample();
        assert.equal(f.compatible, false);
        assert.equal(f.listeners.size, 0);
        f.model.hasQueuedInput = false;
        f.sample();
        assert.equal(f.compatible, true);
        assert.deepEqual(f.reads, []);
        f.visit();
        assert.deepEqual(f.reads, [completed]);
        f.dispose();
    }
});

test("a local visit never borrows a Codex connection or asks Claudian to mark a reply read", () => {
    for (const status of ["restored", "completed", "failed"]) {
        const f = fixture();
        const calls = [];
        Object.defineProperty(f.rt.executionCoordinator, "deps", { get() { calls.push("backend"); } });
        Object.defineProperty(f.session, "runtime", { get() { calls.push("runtime"); } });
        f.model.scheduleReplyRead = () => calls.push("read");
        if (status !== "restored") {
            f.start();
            f.sample();
            f.finish(status);
        }
        f.visit();
        f.visit();
        assert.deepEqual(f.reads, [{ ...completed, outcome: status === "failed" ? "failed" : "completed" }]);
        assert.deepEqual(calls, []);
        f.dispose();
    }
});

test("partially attached or reloaded models never acknowledge visible history", () => {
    for (const initial of [true, false]) {
        const f = fixture();
        if (!initial) f.sample();
        f.rt.peekModel = null;
        f.sample();
        f.sample();
        f.rt.peekModel = { ...f.model };
        f.sample();
        assert.deepEqual(f.reads, []);
        f.visit();
        assert.deepEqual(f.reads, [completed]);
    }
});

test("a visit only acknowledges the latest of two background results", () => {
    const f = fixture();
    f.doc.hasFocus = () => false;
    f.sample();
    f.start(otherId);
    f.sample();
    f.finish();
    f.sample();
    const previous = f.model.state.messages[0];
    f.start();
    f.sample();
    f.finish();
    f.model.state.messages.unshift(previous, { role: "user" }, { role: "assistant", turnId: scope });
    f.sample();
    assert.deepEqual(f.reads, []);
    f.visit();
    assert.deepEqual(f.reads, [completed]);
    f.visit();
    assert.deepEqual(f.reads, [completed]);
});

test("phased waits need a bound native turn and survive replacement of the native object", () => {
    const f = fixture();
    const active = f.start();
    f.prompt("allow", "approval");
    f.prompt("ask", "question");
    active.native = { phase: "submitted", threadId };
    assert.deepEqual(f.sample(), []);
    active.native = { phase: "bound", threadId, turnId };
    assert.deepEqual(f.sample(), [{ threadId, turnId, approval: true, question: true }]);
    f.pending.clear();
    f.finish("failed");
    f.sample();
    assert.deepEqual(f.reads, [{ threadId, turnId, outcome: "failed" }]);
});

test("phased results cannot cross native identities, cancellation or disposal", () => {
    for (const change of [
        (f, active) => active.native.phase = "bound",
        (f, active) => active.native.completion = null,
        (f, active) => active.native.completion.status = "interrupted",
        (f, active) => active.native.threadId = otherId,
        (f, active) => active.native.turnId = f.model.state.messages[0].assistantMessageId = otherId,
        (f, active) => active.run.isCancellationRequested = true,
        f => f.session.disposal.started = true,
        f => f.model.state.messages[0].assistantMessageId = otherId
    ]) {
        const f = fixture();
        const active = f.start();
        f.sample();
        f.finish();
        change(f, active);
        f.visit();
        assert.deepEqual(f.reads, [], String(change));
        f.dispose();
    }
});

test("phased titles reject another native thread and a session being disposed", () => {
    const f = fixture();
    f.metadata.title = "Name";
    const active = f.start();
    assert.equal(lookup(f).get("wanted"), "Name");
    active.native.threadId = otherId;
    assert.deepEqual(lookup(f), new Map());
    active.native.threadId = threadId;
    f.session.disposal.started = true;
    assert.deepEqual(lookup(f), new Map());
});

test("a completed background run survives session release and restored history numbering", () => {
    for (const mode of ["released", "renumbered", "both", "released before finish sample"]) {
        const f = fixture();
        f.doc.hasFocus = () => false;
        f.sample();
        f.start();
        f.sample();
        f.finish();
        if (mode === "released before finish sample") f.rt.executionCoordinator.snapshot = null;
        f.sample();
        if (mode !== "renumbered") f.rt.executionCoordinator.snapshot = null;
        if (mode !== "released") f.model.state.messages[0].turnId = "turn-271";
        f.doc.hasFocus = () => true;
        f.doc.elementFromPoint = () => null;
        f.sample();
        assert.deepEqual(f.reads, [], mode);
        f.doc.elementFromPoint = () => f.model.presentation.messagesEl;
        f.sample();
        f.sample();
        assert.deepEqual(f.reads, [completed], mode);
        f.dispose();
    }
});

test("restored success still needs the exact terminal run, native ID and visible final assistant", () => {
    for (const change of [
        (f, active) => active.native.completion = null,
        (f, active) => active.native.completion.status = "failed",
        (f, active) => active.native.completion.status = "interrupted",
        (f, active) => active.native.turnId = otherId,
        (f, active) => {
            active.native.turnId = otherId;
            f.model.state.messages[0].assistantMessageId = otherId;
        },
        (f, active) => active.native.threadId = otherId,
        (f, active) => active.run.sessionInstanceId = "side",
        (f, active) => active.run.isCancellationRequested = true,
        (f, active) => active.run.isTerminal = false,
        f => f.model.state.messages[0].turnId = "requested:instance:different",
        f => f.model.state.messages[0].turnId = "background:child:local",
        f => f.model.state.messages[0].assistantMessageId = otherId,
        f => f.model.state.messages[0].completedAt = null,
        f => f.model.state.messages[0].isInterrupt = true,
        f => f.model.state.messages.push({ role: "user" }),
        f => f.pending.set("ask", { kind: "question" }),
        f => f.rt.attention.attention = { kind: "review" },
        f => f.metadata.providerState.threadId = otherId,
        f => f.metadata.providerState.forkSource = {}
    ]) {
        const f = fixture();
        f.doc.hasFocus = () => false;
        const active = f.start();
        f.sample();
        f.finish();
        f.rt.executionCoordinator.snapshot = null;
        f.model.state.messages[0].turnId = "turn-271";
        change(f, active);
        f.sample();
        f.doc.hasFocus = () => true;
        f.sample();
        assert.deepEqual(f.reads, [], String(change));
        f.dispose();
    }
});

test("history never falls back past a later user, interrupted or unconfirmed assistant bubble", () => {
    for (const last of [
        { role: "user", userMessageId: otherId },
        { role: "assistant", isInterrupt: true, assistantMessageId: otherId },
        { role: "assistant", turnId: otherId },
        Object.assign(assistant(otherId), { turnId: "background:child:local" })
    ]) {
        const f = fixture();
        f.model.state.messages.push(last);
        f.model.presentation.isVisible = () => false;
        f.sample();
        f.model.presentation.isVisible = () => true;
        f.sample();
        assert.deepEqual(f.reads, []);
    }
});

test("native requests are joined by ID, collapsed per turn and cleared independently", () => {
    const f = fixture();
    f.start();
    f.prompt("a", "approval");
    f.prompt("b", "question");
    f.prompt("c", "question");
    f.prompt("d", "approval", otherId);
    f.pending.set("unrelated", { kind: "question" });
    assert.deepEqual(f.sample(), [{ threadId, turnId, approval: true, question: true }]);
    f.pending.delete("a");
    f.pending.delete("b");
    assert.deepEqual(f.sample(), [{ threadId, turnId, approval: false, question: true }]);
    f.pending.delete("c");
    assert.deepEqual(f.sample(), []);
    assert.deepEqual(f.reads, []);
});

test("a settlement only releases the last approval of its own session and turn", () => {
    const f = fixture();
    f.start();
    f.prompt("one", "approval");
    f.prompt("two", "approval");
    f.prompt("ask", "question");
    f.sample();
    const settle = (id, session = f.rt.conversationId) =>
        f.settledApproval({ sessionId: session, interactionId: id });
    assert.equal(settle("two", "other"), undefined);
    assert.equal(settle("ask"), undefined);
    assert.equal(settle("one"), undefined);
    assert.equal(settle("two"), threadId + "/" + turnId);
    assert.equal(settle("two"), undefined);
});

test("two valid bindings for a single native turn produce one combined waiting state", () => {
    const f = fixture();
    const g = fixture("also-bound");
    const host = f.plugin.chatHost;
    host.getConversationMetadata = id => id === f.rt.conversationId ? f.metadata : g.metadata;
    host.executionPersistence.executionBindings.set(g.rt.conversationId, g.binding);
    f.pool.set(g.rt.conversationId, g.rt);
    f.leases.add(g.lease);
    f.start();
    g.start();
    f.prompt("a", "approval");
    g.prompt("b", "question");
    assert.deepEqual(f.sample(), [{ threadId, turnId, approval: true, question: true }]);
    g.pending.clear();
    assert.deepEqual(f.sample(), [{ threadId, turnId, approval: true, question: false }]);
    f.dispose();
    assert.equal(g.listeners.size, 0);
});

test("asynchronous questions must belong to the same local turn and tool ID", () => {
    const f = fixture();
    f.start();
    f.pending.set("async-question:tool", { kind: "async-question", get input() { return forbidden(); } });
    const tool = { id: "tool", get input() { return forbidden(); } };
    f.model.state.messages[0].toolCalls = [tool];
    assert.deepEqual(f.sample(), [{ threadId, turnId, approval: false, question: true }]);
    f.start(otherId);
    f.model.state.messages.unshift({ role: "assistant", turnId: "requested:instance:earlier", toolCalls: [tool] });
    assert.deepEqual(f.sample(), []);
});

test("a side session or mismatched metadata cannot acknowledge a main chat or report its waits", () => {
    for (const change of [
        f => f.metadata.origin = { kind: "session-tool", conversationId: "parent" },
        f => f.metadata.id = "other",
        f => delete f.metadata.providerState.threadId
    ]) {
        const f = fixture();
        change(f);
        f.visit();
        assert.deepEqual(f.reads, [], String(change));
        f.start();
        f.prompt("allow", "approval");
        assert.deepEqual(f.sample(), [], String(change));
        f.pending.clear();
        f.finish();
        f.sample();
        assert.deepEqual(f.reads, [], String(change));
        f.dispose();
    }
});

test("restored metadata with only a session ID needs the exact local conversation ID", () => {
    const f = fixture();
    f.metadata.id = f.rt.conversationId;
    delete f.metadata.providerState.threadId;
    f.visit();
    assert.deepEqual(f.reads, [completed]);
    f.dispose();
});

test("reject unbound, forked, invalid and child sessions even with matching pending IDs", () => {
    for (const change of [
        f => f.metadata.providerState.forkSource = { sessionId: otherId },
        f => f.metadata.providerState.pendingForkTarget = {},
        f => f.metadata.sessionId = otherId,
        f => f.rt.executionCoordinator.snapshot.providerSessionId = otherId,
        f => f.thread.parentId = otherId,
        f => f.thread.abandoned = true,
        f => f.binding.closed = true,
        f => f.lease.isCurrent = () => false,
        f => f.rt.executionCoordinator.isEventContextCurrent = () => false,
        f => f.session.config.lifecycle = "ephemeral",
        f => delete f.session.disposal,
        f => f.session.disposal.started = true,
        f => delete f.session.activeRun.native,
        f => f.session.activeRun.native.turnId = "local-id",
        f => f.session.activeRun.native.threadId = otherId,
        f => f.session.activeRun.run.sessionInstanceId = "side",
        f => f.rt.providerId = "claude"
    ]) {
        const f = fixture();
        f.start();
        f.prompt("a", "approval");
        change(f);
        assert.deepEqual(f.sample(), []);
        assert.deepEqual(f.reads, []);
        f.dispose();
    }
});

test("same-thread side chat cannot replace the bound main lease", () => {
    const f = fixture();
    f.start();
    f.prompt("a", "approval");
    const side = { ...f.session, activeRun: {
        ...f.session.activeRun, native: { phase: "bound", threadId, turnId: otherId }
    } };
    f.leases.add({ ...f.lease, session: side });
    assert.deepEqual(f.sample(), [{ threadId, turnId, approval: true, question: false }]);
});

test("disposal, runtime eviction and plugin replacement detach all observers", () => {
    for (const stop of [f => f.pool.clear(), f => f.plugin._loaded = false,
        f => delete f.plugin.sessionRuntimes.getAll, f => f.dispose()]) {
        const f = fixture();
        f.sample();
        f.sample();
        assert.equal(f.listeners.size, 3);
        for (const callback of f.listeners) callback();
        assert.equal(f.changes(), 3);
        stop(f);
        assert.deepEqual(f.sample(), []);
        assert.equal(f.listeners.size, 0);
        assert.deepEqual(f.reads, []);
        f.dispose();
    }
});

test("a different release with the required capabilities keeps subscriptions and local receipts", () => {
    const f = fixture();
    f.plugin.manifest.version = "2.4.0";
    f.sample();
    f.plugin.manifest.version = "3.1.0";
    f.visit();
    assert.equal(f.compatible, true);
    assert.equal(f.listeners.size, 3);
    assert.deepEqual(f.reads, [completed]);
    f.start(otherId);
    f.prompt("a", "question");
    assert.deepEqual(f.sample(), [{ threadId, turnId: otherId, approval: false, question: true }]);
    f.dispose();
});

test("missing safety fields suspend the view and recovery does not acknowledge visible history", () => {
    const f = fixture();
    f.sample();
    f.doc.hasFocus = () => false;
    f.sample();
    f.doc.hasFocus = () => true;
    delete f.rt.executionCoordinator.snapshot;
    f.sample();
    assert.equal(f.compatible, false);
    assert.equal(f.listeners.size, 0);
    f.rt.executionCoordinator.snapshot = null;
    f.sample();
    assert.equal(f.compatible, true);
    assert.equal(f.listeners.size, 3);
    assert.deepEqual(f.reads, []);
    f.visit();
    assert.deepEqual(f.reads, [completed]);
    f.dispose();
});

test("partial subscription failure and throwing cleanup still release other observers", () => {
    const f = fixture();
    const subscribe = f.rt.turns.subscribe;
    f.rt.turns.subscribe = fn => {
        const stop = subscribe(fn);
        return () => { stop(); throw Error("provider stopped"); };
    };
    f.rt.subscribeHydrated = () => { throw Error("provider changed"); };
    f.sample();
    assert.equal(f.compatible, false);
    assert.equal(f.listeners.size, 0);
    f.rt.subscribeHydrated = subscribe;
    f.sample();
    assert.equal(f.listeners.size, 3);
    assert.deepEqual(f.reads, []);
    f.dispose();
    assert.equal(f.listeners.size, 0);
});

test("invalid session enumeration detaches, then rechecks existing history as a baseline", () => {
    const f = fixture();
    f.sample();
    const pool = f.plugin.sessionRuntimes;
    const getAll = pool.getAll;
    pool.getAll = () => null;
    f.sample();
    assert.equal(f.compatible, false);
    assert.equal(f.listeners.size, 0);
    pool.getAll = getAll;
    f.sample();
    assert.equal(f.compatible, true);
    assert.equal(f.listeners.size, 3);
    assert.deepEqual(f.reads, []);
    f.dispose();
});

test("a replaced provider cannot publish a receipt through a stale adapter", () => {
    let current = true;
    const f = fixture("internal", () => current);
    f.start();
    f.sample();
    f.finish();
    current = false;
    f.sample();
    assert.equal(f.compatible, false);
    assert.deepEqual(f.reads, []);
    assert.equal(f.listeners.size, 0);
});
