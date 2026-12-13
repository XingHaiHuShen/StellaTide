"use strict";

// Obsidian loads one main.js. Inline the modules shipped with this plugin.
const fs = require("node:fs");
const path = require("node:path");
const src = path.join(__dirname, "stellatide-bridge");
const out = path.resolve(__dirname, "../../artifacts/obsidian/stellatide-bridge");
const read = name => fs.readFileSync(path.join(src, name), "utf8");
let source = read("main.js");
for (const name of ["claudian", "native-read", "transport", "titles"]) {
    const moduleSource = read(name + ".js");
    const declaration = 'require("./' + name + '")';
    if (!source.includes(declaration)) throw new Error("Missing import " + name);
    source = source.replace(declaration, () =>
        '(() => {\nconst module = { exports: {} };\n' + moduleSource + '\nreturn module.exports;\n})()');
}
fs.mkdirSync(out, { recursive: true });
fs.writeFileSync(path.join(out, "main.js"), source);
fs.writeFileSync(path.join(out, "manifest.json"), read("manifest.json"));
console.log("Built " + out);
