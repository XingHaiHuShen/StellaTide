"use strict";

const { createHash } = require("node:crypto");
const net = require("node:net");

// One request per local pipe connection. The caller must already know each
// native thread ID. A fresh nonce keeps lookups unrelated across hovers.
function reply(request, lookup) {
    const { nonce, keys } = request ?? {};
    if (typeof nonce !== "string" || !/^[0-9a-f]{32}$/.test(nonce) ||
        !Array.isArray(keys) || !keys.length || keys.length > 100 ||
        !keys.every(key => typeof key === "string" && /^[0-9a-f]{64}$/.test(key))) return [];
    const keyFor = id => createHash("sha256").update(nonce + "\n" + id, "utf8").digest("hex");
    const wanted = new Set(keys);
    const matches = lookup(keyFor, wanted);
    const rows = [];
    for (const key of wanted) {
        if (!matches?.has(key)) continue;
        const title = matches.get(key);
        // Bound input before splitting by code point so an emoji is never cut in half.
        rows.push([key, typeof title === "string" ? Array.from(title.slice(0, 256)).slice(0, 128).join("") : null]);
    }
    return rows;
}

function listenForTitles(vaultId, lookup) {
    if (process.platform !== "win32" || typeof vaultId !== "string" || !/^[a-f0-9]{16}$/.test(vaultId)) return;
    const clients = new Set();
    const server = net.createServer(socket => {
        clients.add(socket);
        const timeout = setTimeout(() => socket.destroy(), 1000);
        socket.once("close", () => {
            clearTimeout(timeout);
            clients.delete(socket);
        });
        socket.on("error", () => socket.destroy());
        let frame = Buffer.alloc(0);
        socket.on("data", chunk => {
            if (frame.length + chunk.length > 8196) return socket.destroy();
            frame = Buffer.concat([frame, chunk]);
            if (frame.length < 4) return;
            const size = frame.readUInt32LE();
            if (!size || size > 8192 || frame.length > size + 4) return socket.destroy();
            if (frame.length < size + 4) return;
            socket.pause();
            try {
                const request = JSON.parse(frame.toString("utf8", 4));
                const bytes = Buffer.from(JSON.stringify(reply(request, lookup)), "utf8");
                if (bytes.length > 65536) return socket.destroy();
                const prefix = Buffer.alloc(4);
                prefix.writeUInt32LE(bytes.length);
                socket.end(Buffer.concat([prefix, bytes]), () => socket.destroy());
            } catch {
                socket.destroy();
            }
        });
    });
    server.maxConnections = 4;
    // Title lookup is optional. Never interrupt receipt delivery for a busy pipe.
    server.on("error", () => {});
    try {
        server.listen("\\\\.\\pipe\\StellaTide.Titles.v1." + vaultId);
    } catch {
        return;
    }
    return () => {
        for (const socket of clients) socket.destroy();
        server.close();
    };
}

module.exports = { listenForTitles, reply };
