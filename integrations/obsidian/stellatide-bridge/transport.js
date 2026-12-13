"use strict";

const { createHash, randomUUID } = require("node:crypto");
const fs = require("node:fs");
const path = require("node:path");

const hash = text => createHash("sha256").update(text, "utf8").digest("hex");
const isId = id => typeof id === "string" && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id) &&
    id !== "00000000-0000-0000-0000-000000000000";
const valid = value => isId(value?.threadId) && isId(value.turnId);

function readReceipts(file) {
    try {
        const stat = fs.lstatSync(file);
        if (!stat.isFile() || stat.size > 65536) return [];
        const data = JSON.parse(fs.readFileSync(file, "utf8"));
        return data.version === 1 && Array.isArray(data.receipts)
            ? data.receipts.filter(key => typeof key === "string" && /^[a-f0-9]{64}$/.test(key)).slice(-256)
            : [];
    } catch (error) {
        if (error.code === "ENOENT" || error instanceof SyntaxError) return [];
        throw error;
    }
}

// Write one bounded snapshot per vault. Receipts survive either process restarting.
// Only live interactions use the native IDs. Never serialize the runtime objects.
function createTransport(directory, instance) {
    fs.mkdirSync(directory, { recursive: true });
    if (!fs.lstatSync(directory).isDirectory()) throw new Error("Invalid bridge directory");
    const vaultId = hash(instance).slice(0, 16);
    const file = path.join(directory, vaultId + ".json");
    const receipts = new Set(readReceipts(file));
    let previous = new Map();
    // Register the vault on first publish so even its first running chat can be named.
    let dirty = true;
    let lastWrite = 0;

    function acknowledge({ threadId, turnId, outcome }) {
        if (!valid({ threadId, turnId }) || (outcome !== "completed" && outcome !== "failed")) return;
        const key = hash(threadId + "\n" + turnId + "\n" + outcome);
        if (receipts.has(key)) return;
        receipts.add(key);
        if (receipts.size > 256) receipts.delete(receipts.values().next().value);
        dirty = true;
    }

    function publish(waits, now = Date.now(), settled) {
        const next = new Map();
        for (const item of waits) {
            if (next.size >= 64 || !valid(item) || (item.approval !== true && item.question !== true)) continue;
            const { threadId, turnId } = item;
            next.set(threadId + "/" + turnId, {
                threadId, turnId, approval: item.approval === true, question: item.question === true
            });
        }
        for (const [key, prior] of previous) {
            const current = next.get(key);
            if (current?.approval) continue;
            const ended = prior.approval && settled?.has(key) ? now : prior.approvalEndedAt;
            if (!ended || now - ended >= 8000 || (!current && next.size >= 64)) continue;
            next.set(key, {
                threadId: prior.threadId, turnId: prior.turnId, approval: false,
                question: current?.question === true, approvalEndedAt: ended
            });
        }
        dirty ||= JSON.stringify([...next.values()]) !== JSON.stringify([...previous.values()]);
        previous = next;
        if (!dirty && (!next.size || now - lastWrite < 2000)) return;
        const temp = file + "." + randomUUID() + ".tmp";
        const payload = { version: 1, updatedAt: now, receipts: [...receipts], waits: [...next.values()] };
        if (!fs.lstatSync(directory).isDirectory()) throw new Error("Invalid bridge directory");
        fs.writeFileSync(temp, JSON.stringify(payload), { flag: "wx" });
        try {
            fs.renameSync(temp, file);
        } catch (error) {
            try { fs.unlinkSync(temp); } catch { /* Only this writer's temporary file. */ }
            throw error;
        }
        dirty = false;
        lastWrite = now;
    }

    function clear() {
        dirty ||= previous.size > 0;
        previous.clear();
        publish([]);
    }
    return { vaultId, acknowledge, publish, clear };
}

module.exports = { createTransport };
