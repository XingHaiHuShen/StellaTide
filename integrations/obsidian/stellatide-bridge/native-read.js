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
async function syncNativeRead(rt, session, read, isCurrent, signal) {
    const runtime = session ? session.runtime :
        rt.executionCoordinator.deps?.resolveBackend?.("codex")?.resolveRuntime?.();
    const connection = runtime?.current;
    const transport = connection?.transport;
    if (connection?.launchSpec?.target?.method !== "native-windows" ||
        !Number.isSafeInteger(runtime.generation) || typeof connection.initialized?.then !== "function" ||
        typeof connection.retain !== "function" || typeof transport?.request !== "function") return;
    const generation = runtime.generation;
    const { threadId } = read;
    function current() {
        if (signal.aborted || runtime.current !== connection || runtime.generation !== generation ||
            connection.transport !== transport || connection.launchSpec?.target?.method !== "native-windows" ||
            runtime.gate?.isUnavailable?.() !== false || connection.isAlive?.() !== true ||
            connection.isRetired?.() !== false || !isCurrent()) return false;
        if (!session) return true;
        const thread = session.connection.scope?.threads.get(threadId);
        return session.runtime === runtime && session.connection.isAttachedTo(connection) && thread?.parentId === null &&
            !thread.abandoned && thread.state === "idle" && !thread.starting && !thread.stopping && !thread.turnId;
    }
    if (!current()) return;
    await connection.initialized;
    if (!current()) return;
    const lease = connection.retain();
    if (typeof lease?.release !== "function") return;
    try {
        const request = (method, params) => transport.request(method, params, 3000, signal);
        const { thread, readState } = await request("thread/read", { threadId, includeTurns: false });
        const first = readState?.firstUnread;
        if (!current() || thread?.id !== threadId || thread.ephemeral !== false ||
            thread.parentThreadId != null || thread.attachedToThreadId != null ||
            !["idle", "notLoaded", "systemError"].includes(thread.status?.type) ||
            first?.type !== "turn" || !isId(first.turnId) || typeof readState.revision !== "string" ||
            !readState.revision.trim()) return;

        // Capture the revision BEFORE confirming what the user is still seeing.
        // firstUnread alone can point to an older result after new replies arrive.
        const expectedRevision = readState.revision;
        const { data } = await request("thread/turns/list", {
            threadId, sortDirection: "desc", limit: first.turnId === read.turnId ? 1 : 100, itemsView: "notLoaded"
        });
        if (!current() || !matchesView(data, first.turnId, read, rt.peekModel.state.messages)) return;
        await request("thread/readState/update", { threadId, expectedRevision, operation: { type: "read" } });
    } finally {
        await lease.release();
    }
}

module.exports = { syncNativeRead, isId };
