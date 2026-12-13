"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const { createTransport } = require("../stellatide-bridge/transport");

const threadId = "11111111-1111-4111-8111-111111111111";
const turnId = "22222222-2222-4222-8222-222222222222";
const expected = "c329b1ed2b98e7eef1c169f1d6db83561610ff03be802fe56b032e22237b85d0";
const now = 1800000000000;
function setup(t) {
    const temp = fs.mkdtempDisposableSync(path.join(os.tmpdir(), "StellaTide.Bridge."));
    t.after(() => temp.remove());
    const directory = temp.path;
    const create = () => createTransport(directory, "synthetic vault");
    const read = () => {
        const files = fs.readdirSync(directory);
        assert.equal(files.length, 1);
        assert.match(files[0], /^[0-9a-f]{16}\.json$/);
        return JSON.parse(fs.readFileSync(path.join(directory, files[0]), "utf8"));
    };
    return { create, read, directory };
}

test("receipts survive restarts without conversation identifiers or content", t => {
    const { create, read, directory } = setup(t);
    const transport = create();
    transport.publish([], now);
    assert.deepEqual(fs.readdirSync(directory), [transport.vaultId + ".json"]);
    assert.deepEqual(read(), { version: 1, updatedAt: now, receipts: [], waits: [] });
    for (let i = 0; i < 2; i++) {
        transport.acknowledge({ threadId, turnId, outcome: "completed", content: "excluded" });
    }
    transport.acknowledge({ threadId, turnId, outcome: "interrupted" });
    transport.acknowledge({ threadId: "../unsafe", turnId, outcome: "failed" });
    transport.publish([], now);
    assert.deepEqual(read(), { version: 1, updatedAt: now, receipts: [expected], waits: [] });
    const next = create();
    next.acknowledge({ threadId, turnId, outcome: "failed" });
    next.publish([], now + 1);
    assert.equal(read().receipts[0], expected);
    assert.equal(read().receipts.length, 2);
});

test("a live wait uses a heartbeat and a settlement cannot leak to the next turn", t => {
    const { create, read } = setup(t);
    const transport = create();
    const both = { threadId, turnId, approval: true, question: true };
    transport.publish([{ ...both, prompt: "secret" }], now);
    assert.deepEqual(read().waits, [both]);
    transport.publish([both], now + 1200);
    assert.equal(read().updatedAt, now);
    transport.publish([both], now + 2000);
    assert.equal(read().updatedAt, now + 2000);
    transport.publish([{ ...both, approval: false }], now + 2500, new Set([threadId + "/" + turnId]));
    assert.deepEqual(read().waits, [{ ...both, approval: false, approvalEndedAt: now + 2500 }]);
    transport.publish([], now + 2600);
    assert.equal(read().waits[0].question, false);
    transport.publish([], now + 10500);
    assert.deepEqual(read().waits, []);
    transport.publish([both], now + 10600);
    transport.clear();
    assert.deepEqual(read().waits, []);
});

test("a failed write is retried without replaying unrelated data", t => {
    const { create, read } = setup(t);
    const transport = create();
    transport.acknowledge({ threadId, turnId, outcome: "completed" });
    const rename = t.mock.method(fs, "renameSync", () => { throw new Error("busy"); });
    assert.throws(() => transport.publish([], now), /busy/);
    rename.mock.restore();
    transport.publish([], now + 1);
    assert.deepEqual(read().receipts, [expected]);
});

test("bounded storage and native ID filtering", t => {
    const { create, read } = setup(t);
    const transport = create();
    for (let i = 0; i < 270; i++) {
        transport.acknowledge({ threadId, turnId: turnId.slice(0, -4) + i.toString(16).padStart(4, "0"),
            outcome: "completed" });
    }
    transport.publish([{ threadId, turnId: "x", approval: true }, { threadId, turnId, question: 1 }], now);
    assert.equal(read().receipts.length, 256);
    assert.deepEqual(read().waits, []);
});
