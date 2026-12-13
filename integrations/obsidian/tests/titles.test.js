"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const { createHash, randomBytes } = require("node:crypto");
const net = require("node:net");
const { once } = require("node:events");
const { setImmediate } = require("node:timers/promises");
const { listenForTitles, reply } = require("../stellatide-bridge/titles");

const nonce = "c".repeat(32);
const thread = "11111111-1111-4111-8111-111111111111";
const key = createHash("sha256").update(nonce + "\n" + thread).digest("hex");
const request = { nonce, keys: [key] };

test("only an exact per-request digest can return a title, once, without the native ID", () => {
    const lookup = keyFor => new Map([[keyFor(thread), "临时标题"], [keyFor("other"), "other"]]);
    assert.deepEqual(reply({ nonce, keys: [key, key] }, lookup), [[key, "临时标题"]]);
    assert.deepEqual(reply({ ...request, nonce: "a".repeat(32) }, lookup), []);
    assert.deepEqual(reply(request, () => new Map([[key, null]])), [[key, null]]);
    const title = "星" + "🌊".repeat(300);
    assert.deepEqual(reply(request, () => new Map([[key, title]])), [[key, "星" + "🌊".repeat(127)]]);
});

test("malformed or excessive queries never access Claudian metadata", () => {
    for (const value of [null, [], {}, { keys: [key] }, { nonce, keys: [] }, { nonce, keys: [thread] },
        { nonce, keys: [key, null] }, { nonce: [nonce], keys: [key] }, { nonce, keys: Array(101).fill(key) }]) {
        assert.deepEqual(reply(value, () => assert.fail("unexpected lookup")), []);
    }
    assert.equal(listenForTitles([nonce.slice(0, 16)], assert.fail), undefined);
    assert.equal(listenForTitles("../invalid", assert.fail), undefined);
});

test("a fragmented Windows pipe request survives lookup errors and closes after its one response",
    { skip: process.platform !== "win32", timeout: 5000 }, async t => {
        const vault = randomBytes(8).toString("hex");
        const name = "\\\\.\\pipe\\StellaTide.Titles.v1." + vault;
        let count = 0;
        const stop = listenForTitles(vault, (keyFor, wanted) => {
            if (++count === 1) throw Error("provider temporarily unavailable");
            return new Map([[keyFor(thread), wanted.has(key) ? "会话" : "wrong"]]);
        });
        t.after(stop);
        const payload = Buffer.from(JSON.stringify(request));
        const prefix = Buffer.alloc(4);
        prefix.writeUInt32LE(payload.length);
        async function exchange(parts) {
            const socket = net.createConnection(name);
            const chunks = [];
            socket.on("data", chunk => chunks.push(chunk));
            try {
                await once(socket, "connect");
                const end = once(socket, "end");
                for (const part of parts) {
                    socket.write(part);
                    await setImmediate();
                }
                await end;
                return Buffer.concat(chunks);
            } finally {
                socket.destroy();
            }
        }
        assert.equal((await exchange([Buffer.alloc(4, 255)])).length, 0);
        assert.equal(count, 0);
        assert.equal((await exchange([Buffer.concat([prefix, payload])])).length, 0);
        const result = await exchange([prefix.subarray(0, 1), prefix.subarray(1), payload]);
        assert.equal(result.readUInt32LE(), result.length - 4);
        assert.deepEqual(JSON.parse(result.toString("utf8", 4)), [[key, "会话"]]);
        assert.equal(count, 2);
    });
