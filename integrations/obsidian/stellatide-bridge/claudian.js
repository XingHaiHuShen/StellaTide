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

function identify(plugin, rt) {
    const conversationId = rt.conversationId;
    const metadata = plugin.chatHost.getConversationMetadata(conversationId);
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
    if (session) return { threadId, session, bindingId };
}

function isVisible(model) {
    const view = model.presentation;
    if (!view?.messagesEl || !view.isVisible()) return false;
    const el = view.messagesEl;
    const doc = el.ownerDocument;
    if (!doc.hasFocus() || doc.visibilityState !== "visible") return false;
    const rect = el.getBoundingClientRect();
    const hit = doc.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2);
    return hit != null && el.contains(hit);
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
            this.pendingRead?.abort();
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
        const scope = "requested:" + session.sessionInstanceId + ":" + active.run.turnId;
        state.live = { threadId, scope, bindingId, active };
    }
    const live = state.live;
    if (!live) return true;
    if (!session || live.bindingId !== bindingId) return false;
    const observed = live.active;
    if (!observed) return !!live.outcome;
    if (!active) live.active = undefined;
    const { nativeThreadId, nativeTurnId, run, completion } = observed;
    if (nativeThreadId !== threadId || !isId(nativeTurnId) || run.isCancellationRequested ||
        run.sessionInstanceId !== session.sessionInstanceId) return false;
    live.turnId = nativeTurnId;
    if (active) return !run.isTerminal;
    if (!run.isTerminal || completion?.nativeTurnId !== nativeTurnId ||
        !["completed", "failed"].includes(completion.status)) return false;
    live.outcome = completion.status;
    return true;
}

function observe(plugin, rt, state, onRead, syncEnabled, connected) {
    const { model } = state;
    state.approvals.clear();
    if (model.hydrationState !== "ready" || model.historyRefresh || rt.isConversationBusy) return;
    const visible = isVisible(model);
    if (!visible) {
        state.opened = true;
        state.visit = undefined;
        state.pendingRead?.abort();
    }
    if (!visible && !rt.turns.isActive && !state.live?.active && !model.inlinePrompts.pending.size) return;

    const identity = identify(plugin, rt);
    if (!identity) return;
    const { threadId, session } = identity;
    if (state.threadId && state.threadId !== threadId) {
        state.pendingRead?.abort();
        state.visit = undefined;
        state.opened = !visible;
        state.baseline = undefined;
        state.live = undefined;
        state.newTurn = false;
        state.sent = undefined;
    }
    state.threadId = threadId;
    if (state.generation !== rt.turns.streamGeneration) {
        state.pendingRead?.abort();
        state.generation = rt.turns.streamGeneration;
        state.live = undefined;
        state.newTurn = true;
    }
    if (!trackRun(state, identity)) return;
    const live = state.live;
    if (model.inlinePrompts.pending.size) {
        if (live) return waiting(model, session, live, state.approvals);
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
    // One native attempt per visit. Switching the preference on never replays
    // old reads. A conflict or timeout needs a new visit, not a polling retry.
    if (state.visit === turnId) return;
    state.visit = turnId;
    if (!syncEnabled) return;
    state.pendingRead?.abort();
    const controller = state.pendingRead = new AbortController();
    const generation = state.generation;
    function isCurrent() {
        if (!connected() || !sameView(rt, state, plugin.sessionRuntimes) || !supportsView(rt, model) ||
            rt.turns.streamGeneration !== generation ||
            model.hydrationState !== "ready" || model.historyRefresh || rt.isConversationBusy ||
            model.inlinePrompts.pending.size || !isVisible(model)) return false;
        const now = identify(plugin, rt);
        if (!now || now.threadId !== threadId || now.session !== session || now.bindingId !== identity.bindingId) return false;
        const result = visibleResult(rt, state, now);
        return result?.turnId === turnId && result.outcome === read.outcome;
    }
    void syncNativeRead(rt, session, read, isCurrent, controller.signal)
        .catch(() => { /* Local reminders are independent of optional native sync. */ })
        .finally(() => {
            if (state.pendingRead === controller) state.pendingRead = undefined;
        });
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
        if (last.turnId !== live.scope) return;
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
        if (!enabled) for (const state of watched.values()) state.pendingRead?.abort();
    }
    return { sample, dispose, settledApproval, setSyncEnabled, get compatible() { return compatible; } };
}

module.exports = { createAdapter, supportsProvider };
