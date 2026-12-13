"use strict";

const nativeId = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const isId = value => typeof value === "string" && nativeId.test(value) &&
    value !== "00000000-0000-0000-0000-000000000000";

// The native read operation clears a whole thread. If several results are
// unread, require the entire unread range in the loaded Claudian conversation.
function matchesView(turns, first, read, messages) {
    if (!Array.isArray(turns) || turns[0]?.id !== read.turnId ||
        turns[0].status !== read.outcome) return false;
    const seen = new Set();
    let index = messages.length - 1;
    for (const turn of turns) {
        if (!isId(turn?.id) || seen.has(turn.id) || !Number.isSafeInteger(turn.completedAt) || turn.completedAt <= 0 ||
            turn.itemsView !== "notLoaded") return false;
        seen.add(turn.id);
        if (seen.size > 1) {
            if (turn.status !== "completed") return false;
            index--;
            while (index >= 0 && messages[index]?.assistantMessageId !== turn.id) index--;
            const bubble = messages[index];
            if (bubble?.role !== "assistant" || bubble.isInterrupt || !(bubble.completedAt > 0) ||
                bubble.turnId?.startsWith("background:")) return false;
        }
        if (turn.id === first) return true;
    }
    return false;
}

// Borrow only the provider's current local connection. Never start/resume a
// thread, install an RPC listener, or use the widget's saved receipt hashes.
async function syncNativeRead(rt, session, read, isCurrent, pending) {
    const { signal } = pending.controller;
    const resolveRuntime = () => session ? session.runtime :
        rt.executionCoordinator.deps?.resolveBackend?.("codex")?.resolveRuntime?.();
    const runtime = resolveRuntime();
    if (signal.aborted || !Number.isSafeInteger(runtime?.generation)) return;
    // A connection may still be starting. Once observed, none of its identities
    // may change during this visit, including between two preflight checks.
    pending.runtime ??= runtime;
    pending.generation ??= runtime.generation;
    if (runtime !== pending.runtime || runtime.generation !== pending.generation) return;
    const connection = runtime.current;
    if (!connection && !pending.connection) return "retry";
    pending.connection ??= connection;
    const transport = connection?.transport;
    pending.transport ??= transport;
    if (connection !== pending.connection || transport !== pending.transport ||
        connection?.launchSpec?.target?.method !== "native-windows" || typeof connection.initialized?.then !== "function" ||
        typeof connection.retain !== "function" || typeof transport?.request !== "function") return;
    const { threadId } = read;
    function readiness() {
        if (signal.aborted || !isCurrent() || resolveRuntime() !== runtime ||
            runtime.current !== connection || runtime.generation !== pending.generation ||
            connection.transport !== transport || connection.launchSpec?.target?.method !== "native-windows" ||
            connection.isRetired?.() !== false) return;
        const unavailable = runtime.gate?.isUnavailable?.();
        const alive = connection.isAlive?.();
        if (unavailable === true || alive === false) return "retry";
        if (unavailable !== false || alive !== true) return;
        if (!session) return "ready";
        const thread = session.connection.scope?.threads.get(threadId);
        if (!session.connection.isAttachedTo(connection) || thread?.parentId !== null || thread.abandoned ||
            (thread.turnId && thread.turnId !== read.turnId)) return;
        return thread.state === "idle" && !thread.starting && !thread.stopping && !thread.turnId ? "ready" : "retry";
    }
    let status = readiness();
    if (status !== "ready") return status;
    await connection.initialized;
    status = readiness();
    if (status !== "ready") return status;
    const lease = connection.retain();
    if (typeof lease?.release !== "function") return;
    let submitted = false;
    try {
        const request = (method, params) => transport.request(method, params, 3000, signal);
        const { thread, readState } = await request("thread/read", { threadId, includeTurns: false });
        const first = readState?.firstUnread;
        if (thread?.id !== threadId || thread.ephemeral !== false ||
            thread.parentThreadId != null || thread.attachedToThreadId != null ||
            !["idle", "notLoaded", "systemError", "active"].includes(thread.status?.type) ||
            typeof readState?.revision !== "string" || !readState.revision.trim()) return;

        // A just-finished live turn can precede its unread marker. Check once
        // more for that exact turn only. Already-read history stays untouched.
        if (first === null && pending.fresh && !pending.revision && !pending.awaitingMarker) {
            pending.awaitingMarker = true;
            return "retry";
        }
        if (first?.type !== "turn" || !isId(first.turnId) ||
            (pending.awaitingMarker && first.turnId !== read.turnId)) return;

        // A retry must never adopt a newer unread range or revision.
        pending.revision ??= readState.revision;
        pending.first ??= first.turnId;
        if (pending.revision !== readState.revision || pending.first !== first.turnId) return;
        status = readiness();
        if (status !== "ready") return status;
        if (thread.status.type === "active") return "retry";
        const { data } = await request("thread/turns/list", {
            threadId, sortDirection: "desc", limit: first.turnId === read.turnId ? 1 : 100, itemsView: "notLoaded"
        });
        status = readiness();
        if (status !== "ready") return status;
        const latest = data?.[0];
        if (latest?.id === read.turnId && (latest.status === "inProgress" ||
            (latest.status === read.outcome && latest.completedAt == null))) return "retry";
        if (!matchesView(data, pending.first, read, rt.peekModel.state.messages)) return;
        submitted = true;
        const result = await request("thread/readState/update", {
            threadId, expectedRevision: pending.revision, operation: { type: "read" }
        });
        const updated = result?.readState;
        if (updated?.firstUnread === null && typeof updated.revision === "string" &&
            updated.revision.trim() && updated.revision !== pending.revision) return "confirmed";
    } catch {
        // A timed-out write may have committed. Never send it twice.
        if (!submitted && !signal.aborted) return "retry";
    } finally {
        await lease.release();
    }
}

module.exports = { syncNativeRead, isId };
