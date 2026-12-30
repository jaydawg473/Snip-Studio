"use strict";
const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");
const path = require("node:path");
const source = fs.readFileSync(path.join(__dirname, "..", "ocr-bundle", "worker.cjs"), "utf8");
const body = source.slice(source.indexOf("function describeWords("), source.indexOf("async function openFocusedSession("));
const describe = vm.runInNewContext("(" + body.trim() + ")");
const tokens = [..."75O KB"].map((text, i) => ({text, first: i, last: i,
  confidence: i === 2 || i === 4 ? 0.55 : 0.99}));
function read() {
  return JSON.parse(JSON.stringify(describe(tokens, {x:0, y:0, width:60, height:10},
    {left:0, stride:60, sourceWidth:60, width:60}, 6, {width:60,pixels:new Uint8Array(600)}, {}, () => true)));
}
const words = read();
assert.deepEqual(words.map(w => w.text), ["75O", "KB"]);
assert.deepEqual(words.map(w => w.weak), [[2], [0]]);
tokens.forEach(t => t.confidence = 0.99);
assert.deepEqual(read(), words.map(({weak, ...word}) => word));
console.log("Passed weak offsets, original glyphs and unchanged strong word geometry.");
