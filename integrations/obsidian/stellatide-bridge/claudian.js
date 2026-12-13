"use strict";

const { syncNativeRead, isId } = require("./native-read");

// Check capabilities, never a release number. An empty pool is valid before
// the first Codex chat opens. Never instantiate a model just to probe it.
function supportsProvider(plugin) {
    if (plugin?.manifest?.id !== "realclaudian" || plugin._loaded === false) return false;
    const pool = plugin.sessionRuntimes;
    return typeof pool?.getAll === "function" && typeof pool.get === "function" &&
        typeof plugin.chatHost?.getConversationMetadata === "function";
}

function supportsView(rt, model) {
    const state = model.state;
    const pending = model.inlinePrompts?.pending;
    return Number.isSafeInteger(rt.identityRevision) && Number.isSafeInteger(rt.turns?.streamGeneration) &&
        typeof rt.turns.isActive === "boolean" && typeof rt.turns.subscribe === "function" &&
        typeof rt.attention?.subscribe === "function" && rt.attention.attention !== undefined &&
        typeof rt.subscribeHydrated === "function" && typeof rt.isDisposed === "boolean" &&
        typeof rt.isMainWorking === "boolean" && typeof rt.isConversationBusy === "boolean" &&
        rt.executionCoordinator && "snapshot" in rt.executionCoordinator &&
        typeof model.hydrationState === "string" && model.historyRefresh !== undefined &&
        "presentation" in model && (!model.presentation || typeof model.presentation.isVisible === "function") &&
        typeof pending?.get === "function" && typeof pending[Symbol.iterator] === "function" &&
        Number.isSafeInteger(pending.size) && state?.response?.messageId !== undefined &&
        "messages" in state && "queuedMessage" in state && typeof state.hasPendingConversationSave === "boolean" &&
        typeof model.conversationController?.hasPendingPersistence === "boolean";
}

function identify(plugin, rt, metadata = plugin.chatHost.getConversationMetadata(rt.conversationId)) {
    const conversationId = rt.conversationId;
    const coordinator = rt.executionCoordinator;
    const snapshot = coordinator.snapshot;
    const threadId = metadata?.providerState?.threadId ?? metadata?.sessionId;
    if (!isId(threadId) || metadata.providerId !== "codex" ||
        (metadata.sessionId && metadata.sessionId !== threadId)) return;

    for (const source of [metadata.providerState, snapshot?.providerState]) {
        if (source?.forkSource || source?.pendingForkTarget ||
            (source?.threadId && source.threadId !== threadId)) return;
    }

    // A restored tab can be fully hydrated without a live execution session.
    if (snapshot === null) return { threadId };
    if (snapshot?.providerId !== "codex" || snapshot.providerSessionId !== threadId ||
        snapshot.status === "invalidated" || snapshot.status === "disposed") return;

    const binding = plugin.chatHost.executionPersistence.executionBindings.get(conversationId);
    if (!binding || binding.closed || binding.providerId !== "codex") return;
    const { bindingId, providerGeneration } = binding;
    const leases = plugin.executionLifecycleRegistry.states.get("codex")?.leases;
    let session;
    for (const lease of leases ?? []) {
        if (lease.owner !== "chat" || !lease.isCurrent()) continue;
        const candidate = lease.session;
        if (candidate.providerId !== "codex" || candidate.disposed || candidate.activeRun === undefined ||
            candidate.config.lifecycle !== "persistent" || candidate.threadId !== threadId ||
            !coordinator.isEventContextCurrent({ conversationId, bindingId, providerGeneration, session: candidate })) continue;
        const thread = candidate.connection.scope?.threads.get(threadId);
        if (session || thread?.parentId != null || thread?.abandoned) return;
        session = candidate;
    }
    if (session) return { threadId, session, bindingId, providerGeneration };
}

function cleanTitle(raw) {
    return typeof raw === "string" ? raw.replace(/[\p{Cc}\u2028\u2029]+/gu, " ").trim() : "";
}

// A custom tab label is separate from the saved conversation title. Collect
// identities once per hover, and only read labels for a verified target runtime.
function openTabs(host) {
    const tabs = new Map();
    try {
        const views = host.getAllViews?.();
        if (!Array.isArray(views)) return tabs;
        for (const view of views.slice(0, 32)) {
            const manager = view.getTabManager?.();
            const identities = manager?.getTabIdentities?.();
            if (!Array.isArray(identities)) continue;
            for (const tab of identities.slice(0, 256)) {
                if (tab?.providerId !== "codex" || tab.lifecycleState !== "open" ||
                    !tab.conversationId || !tab.id || !manager.isTabLive?.(tab.id)) continue;
                if (!tabs.has(tab.conversationId)) tabs.set(tab.conversationId, []);
                tabs.get(tab.conversationId).push(tab);
            }
        }
    } catch { tabs.clear(); }
    return tabs;
}

function tabLabel(tabs, rt) {
    let label;
    try {
        for (const tab of tabs.get(rt.conversationId) ?? []) {
            if (tab.session?.runtime !== rt) continue;
            const value = cleanTitle(tab.label);
            if (!value) continue;
            if (label && label !== value) return;
            label = value;
        }
    } catch { return; }
    return label;
}

// Hover lookups must not hydrate a model, visit a tab or update the read observers.
// Claudian's synchronous metadata excludes messages. Only a requested, exact
// native thread may supply a title, including after its tab has closed.
function lookupTitles(plugin, pool, keyFor, wanted) {
    const limit = 256;
    const found = new Map();
    const open = new Set();
    let tabs;
    function lookup(id, rt) {
        if (typeof id !== "string" || !id) return;
        const revision = rt?.identityRevision;
        const coordinator = rt?.executionCoordinator;
        if (rt && (rt.providerId !== "codex" || rt.isDisposed !== false ||
            !Number.isSafeInteger(revision) || !coordinator || pool.get(id) !== rt)) return;
        if (!rt && (open.has(id) || pool.get(id))) return;

        const meta = plugin.chatHost.getConversationMetadata(id);
        const state = meta?.providerState;
        const threadId = state?.threadId;
        if (!isId(threadId) || meta.providerId !== "codex" || meta.origin ||
            (meta.id != null && meta.id !== id) || (meta.sessionId != null && meta.sessionId !== threadId) ||
            state.forkSource || state.pendingForkTarget) return;
        const key = keyFor(threadId);
        if (!wanted.has(key)) return;
        if (rt) {
            const identity = identify(plugin, rt, meta);
            if (identity?.threadId !== threadId) return;
            const session = identity.session;
            if (session) {
                const active = session.activeRun;
                if (session.connection.scope?.threads.get(threadId)?.parentId !== null ||
                    (active && (active.run.sessionInstanceId !== session.sessionInstanceId ||
                        (active.nativeThreadId && active.nativeThreadId !== threadId)))) return;
            }
        }
        const label = rt && tabLabel(tabs ??= openTabs(plugin.chatHost), rt);
        const title = label || cleanTitle(meta.title);
        if (!title) return;
        if (rt && (rt.isDisposed || rt.identityRevision !== revision || rt.conversationId !== id ||
            rt.executionCoordinator !== coordinator)) return;
        if (rt ? pool.get(id) !== rt : pool.get(id)) return;
        found.set(key, found.has(key) && found.get(key) !== title ? null : title);
    }
    let count = 0;
    for (const rt of pool.getAll()) {
        if (++count > limit) break;
        try {
            const id = rt.conversationId;
            open.add(id);
            lookup(id, rt);
        } catch { /* A single unavailable runtime must not affect the other titles. */ }
    }
    // Also check loaded summaries for conflicting aliases of the same native thread.
    let list;
    try { list = plugin.chatHost.getConversationList?.() ?? plugin.getConversationList?.(); }
    catch { return found; }
    if (Array.isArray(list)) {
        for (let i = 0; i < Math.min(limit, list.length); i++) {
            try {
                const item = list[i];
                if (item?.providerId === "codex" && !item.origin) lookup(item.id);
            } catch { /* Skip unloaded or incompatible metadata. */ }
        }
    }
    return found;
}

// A temporary overlay isn't a departure. Distinguish it from an explicit
// loss of focus or visibility so it cannot unlock another write.
function viewVisibility(model) {
    const view = model.presentation;
    if (!view) return;
    if (!view.isVisible()) return false;
    const el = view.messagesEl;
    if (!el) return;
    const doc = el.ownerDocument;
    if (!doc.hasFocus() || doc.visibilityState !== "visible") return false;
    const rect = el.getBoundingClientRect();
    const hit = doc.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2);
    if (hit != null && el.contains(hit)) return true;
}

// Only inspect tool IDs on assistant bubbles belonging to this local run. An
// asynchronous question can outlive its turn and must never move to the next.
function ownsQuestion(messages, scope, interactionId) {
    for (let index = messages.length - 1; index >= 0; index--) {
        const message = messages[index];
        if (message.role !== "assistant" || message.turnId !== scope) break;
        if (message.toolCalls?.some(tool => "async-question:" + tool.id === interactionId)) return true;
    }
    return false;
}

function waiting(model, session, turn, approvals) {
    const { threadId, turnId, scope } = turn;
    const pending = model.inlinePrompts.pending;
    let question = false;
    let approval = false;
    if (session.activeRun && !session.activeRun.run.isTerminal) {
        for (const [key, request] of session.serverRequestRouter.pendingByNativeKey) {
            if (!key.startsWith(threadId + "\0")) continue;
            const id = request.interaction.interactionId;
            const kind = pending.get(id)?.kind;
            if (kind === "approval") approvals.add(id);
            approval ||= kind === "approval";
            question ||= kind === "question";
        }
    }
    for (const [id, prompt] of pending) {
        if (prompt.kind === "async-question" && ownsQuestion(model.state.messages, scope, id)) question = true;
    }
    if (approval || question) return { threadId, turnId, approval, question };
}

function watch(rt, model, changed, first) {
    const unsubscribe = [];
    const state = {
        model, revision: rt.identityRevision, conversationId: rt.conversationId, approvals: new Set(),
        generation: rt.turns.streamGeneration, turns: rt.turns, attention: rt.attention,
        coordinator: rt.executionCoordinator,
        // Never acknowledge already-visible history just because the bridge loaded.
        opened: !first,
        dispose() {
            cancelRead(this);
            for (const stop of unsubscribe.splice(0)) {
                try { stop(); } catch { /* Continue releasing the other listeners. */ }
            }
        }
    };
    try {
        unsubscribe.push(rt.turns.subscribe(changed));
        unsubscribe.push(rt.attention.subscribe(changed));
        unsubscribe.push(rt.subscribeHydrated(changed));
        if (unsubscribe.every(stop => typeof stop === "function")) return state;
    } catch { /* A partially installed observer must be unwound as well. */ }
    state.dispose();
}

function sameView(rt, state, pool) {
    return !rt.isDisposed && rt.providerId === "codex" && rt.identityRevision === state.revision &&
        rt.conversationId === state.conversationId && pool.get(state.conversationId) === rt &&
        rt.peekModel === state.model && rt.turns === state.turns && rt.attention === state.attention &&
        rt.executionCoordinator === state.coordinator;
}

// The event queue has a single consumer. Observe the existing run across
// samples instead. Its native ID may arrive after the first observation.
function trackRun(state, { threadId, session, bindingId }) {
    const active = session?.activeRun;
    if (active) {
        const { sessionInstanceId } = session;
        const scope = "requested:" + sessionInstanceId + ":" + active.run.turnId;
        state.live = { threadId, scope, bindingId, sessionInstanceId, active };
    }
    const live = state.live;
    if (!live) return true;
    if (session && (live.bindingId !== bindingId || live.sessionInstanceId !== session.sessionInstanceId)) return false;
    // Claudian can release the execution snapshot before a background reply is viewed.
    // Only a confirmed success can survive detachment. A failure still needs its live binding.
    const observed = live.active;
    if (!observed) return live.outcome === "completed" || (!!session && live.outcome === "failed");
    if (!session && !observed.run.isTerminal) return false;
    if (!active) live.active = undefined;
    const { nativeThreadId, nativeTurnId, run, completion } = observed;
    if (nativeThreadId !== threadId || !isId(nativeTurnId) || run.isCancellationRequested ||
        run.sessionInstanceId !== live.sessionInstanceId || (live.turnId && live.turnId !== nativeTurnId)) return false;
    live.turnId = nativeTurnId;
    if (active) return !run.isTerminal;
    if (!run.isTerminal || completion?.nativeTurnId !== nativeTurnId ||
        !["completed", "failed"].includes(completion.status)) return false;
    live.outcome = completion.status;
    return !!session || live.outcome === "completed";
}

const retryDelays = [300, 1200];
const checkWindowMs = 8000;

function cancelRead(state) {
    state.pendingRead?.controller.abort();
    state.pendingRead = undefined;
}

function observe(plugin, rt, state, onRead, syncEnabled, connected) {
    const { model } = state;
    state.approvals.clear();
    if (state.pendingRead && Date.now() >= state.pendingRead.expires) cancelRead(state);
    const ready = model.hydrationState === "ready" && !model.historyRefresh && !rt.isConversationBusy;
    // Capture a departure even during a refresh, but don't count initial hydration as a visit.
    if (!ready && !state.visit && !state.live?.freshUntil) return;
    const visible = viewVisibility(model);
    if (!visible) {
        cancelRead(state);
        if (state.live) state.live.freshUntil = undefined;
        // Claudian also detaches the presentation when switching tabs.
        if (visible === false || (ready && !model.presentation)) {
            state.opened = true;
            state.visit = undefined;
        }
    }
    if (!ready) return;
    if (!visible && !rt.turns.isActive && !state.live?.active && !model.inlinePrompts.pending.size) return;

    const identity = identify(plugin, rt);
    if (!identity) return;
    const { threadId, session } = identity;
    if (state.threadId && state.threadId !== threadId) {
        cancelRead(state);
        state.visit = undefined;
        state.opened = !visible;
        state.baseline = undefined;
        state.live = undefined;
        state.newTurn = false;
        state.sent = undefined;
    }
    state.threadId = threadId;
    if (state.generation !== rt.turns.streamGeneration) {
        cancelRead(state);
        state.generation = rt.turns.streamGeneration;
        state.live = undefined;
        state.newTurn = true;
    }
    const wasRunning = !!state.live?.active;
    if (!trackRun(state, identity)) return;
    const live = state.live;
    if (visible && wasRunning && live?.outcome) live.freshUntil = Date.now() + checkWindowMs;
    if (model.inlinePrompts.pending.size) {
        if (live && session) return waiting(model, session, live, state.approvals);
        return;
    }
    if (!visible) return;
    const read = visibleResult(rt, state, identity);
    if (!read) return;
    const { turnId } = read;
    if (!state.opened && !live && !state.newTurn && state.baseline === undefined) state.baseline = turnId;
    if (!state.opened && state.baseline === turnId) return;
    if (state.sent !== turnId) {
        onRead(read);
        state.sent = turnId;
    }
    // Reuse the existing sample loop. Only a preflight can schedule another
    // check, never a write, a preference change or a saved receipt.
    if (state.visit === turnId) {
        const pending = state.pendingRead;
        if (pending && Date.now() >= pending.retryAt) void pending.check();
        return;
    }
    cancelRead(state);
    state.visit = turnId;
    if (!syncEnabled) return;
    const presentation = model.presentation;
    const messages = presentation.messagesEl;
    const pending = state.pendingRead = {
        controller: new AbortController(), expires: Date.now() + checkWindowMs,
        fresh: live?.freshUntil > Date.now(), check
    };
    let retries = 0;
    const generation = state.generation;
    function isCurrent() {
        if (state.pendingRead !== pending || Date.now() >= pending.expires ||
            !connected() || !sameView(rt, state, plugin.sessionRuntimes) || !supportsView(rt, model) ||
            rt.turns.streamGeneration !== generation ||
            model.hydrationState !== "ready" || model.historyRefresh || rt.isConversationBusy ||
            model.presentation !== presentation || presentation.messagesEl !== messages ||
            model.inlinePrompts.pending.size || !viewVisibility(model)) return false;
        const now = identify(plugin, rt);
        if (!now || now.threadId !== threadId || now.session !== session || now.bindingId !== identity.bindingId ||
            now.providerGeneration !== identity.providerGeneration) return false;
        const result = visibleResult(rt, state, now);
        return result?.turnId === turnId && result.outcome === read.outcome;
    }
    async function check() {
        pending.retryAt = Infinity;
        try {
            const result = await syncNativeRead(rt, session, read, isCurrent, pending);
            if (result === "retry" && retries < retryDelays.length && isCurrent()) {
                pending.retryAt = Date.now() + retryDelays[retries++];
                return;
            }
        } catch { /* Local reminders are independent of optional native sync. */ }
        if (state.pendingRead === pending) state.pendingRead = undefined;
    }
    void check();
}

function visibleResult(rt, state, { threadId, session }) {
    const { model, live } = state;
    if (rt.attention.attention || session?.activeRun || rt.turns.isActive ||
        rt.isMainWorking || model.state.response.messageId ||
        model.state.queuedMessage || model.state.hasPendingConversationSave ||
        model.conversationController.hasPendingPersistence) return;

    const last = model.state.messages.at(-1);
    if (last?.role !== "assistant" || last.isInterrupt || last.turnId?.startsWith("background:")) return;
    let turnId = last.assistantMessageId;
    let outcome = "completed";
    if (live) {
        // History hydration renumbers local bubbles. The native assistant ID must
        // still match the exact successful run, even if the local scope changed.
        if (last.turnId !== live.scope &&
            !(live.outcome === "completed" && /^turn-[1-9]\d*$/.test(last.turnId))) return;
        if (live.outcome === "failed") {
            if (turnId) return;
            turnId = live.turnId;
            outcome = "failed";
        } else if (turnId !== live.turnId) return;
    }
    if (!isId(turnId) || (outcome === "completed" && !(last.completedAt > 0))) return;
    return { threadId, turnId, outcome };
}

function createAdapter(plugin, onRead, onChanged, syncEnabled = true, isCurrentProvider = () => true) {
    const pool = plugin.sessionRuntimes;
    const watched = new Map();
    const baselines = new Set();
    let first = true;
    let disposed = false;
    let compatible = true;
    const connected = () => !disposed && isCurrentProvider() && supportsProvider(plugin) &&
        plugin.sessionRuntimes === pool;
    function sample() {
        if (!connected()) {
            compatible = false;
            dispose();
            return [];
        }
        compatible = true;
        const all = pool.getAll();
        if (typeof all?.[Symbol.iterator] !== "function") {
            compatible = false;
            reset();
            return [];
        }
        const runtimes = new Set(all);
        const waits = new Map();
        for (const [rt, state] of watched) {
            if (!runtimes.has(rt) || !sameView(rt, state, pool)) {
                baselines.add(state.conversationId);
                state.dispose();
                watched.delete(rt);
            }
        }
        // A restored or replaced tab can stay without a model for several polls.
        for (const id of baselines) if (!pool.get(id)) baselines.delete(id);
        for (const rt of runtimes) {
            if (rt.isDisposed || rt.providerId !== "codex" || !rt.conversationId ||
                pool.get(rt.conversationId) !== rt) continue;
            if (first) baselines.add(rt.conversationId);
            const model = rt.peekModel;
            if (!("peekModel" in rt) || (model && !supportsView(rt, model))) {
                compatible = false;
                baselines.add(rt.conversationId);
                watched.get(rt)?.dispose();
                watched.delete(rt);
                continue;
            }
            if (!model) continue;
            if (!watched.has(rt)) {
                const state = watch(rt, model, onChanged, baselines.has(rt.conversationId));
                if (!state) {
                    compatible = false;
                    baselines.add(rt.conversationId);
                    continue;
                }
                watched.set(rt, state);
                baselines.delete(rt.conversationId);
            }
            const item = observe(plugin, rt, watched.get(rt), onRead, syncEnabled, connected);
            if (!item) continue;
            const key = item.threadId + "/" + item.turnId;
            const existing = waits.get(key);
            if (existing) {
                existing.approval ||= item.approval;
                existing.question ||= item.question;
            } else {
                waits.set(key, item);
            }
        }
        if (runtimes.size) first = false;
        return [...waits.values()];
    }
    function reset() {
        for (const state of watched.values()) state.dispose();
        watched.clear();
        baselines.clear();
        first = true;
    }
    function dispose() {
        disposed = true;
        reset();
    }
    function settledApproval(event) {
        if (!event || disposed) return;
        for (const state of watched.values()) {
            if (state.conversationId === event.sessionId && state.approvals.delete(event.interactionId) &&
                state.approvals.size === 0 && state.live?.turnId) {
                return state.live.threadId + "/" + state.live.turnId;
            }
        }
    }
    function setSyncEnabled(enabled) {
        syncEnabled = enabled;
        if (!enabled) for (const state of watched.values()) cancelRead(state);
    }
    function titles(keyFor, wanted) {
        try {
            if (wanted.size && connected()) {
                const matches = lookupTitles(plugin, pool, keyFor, wanted);
                if (connected()) return matches;
            }
        } catch { /* A failed optional lookup cannot disable activity or read sync. */ }
        return new Map();
    }
    return { sample, dispose, settledApproval, setSyncEnabled, titles, get compatible() { return compatible; } };
}

module.exports = { createAdapter, supportsProvider };
