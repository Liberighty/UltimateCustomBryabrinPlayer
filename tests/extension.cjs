// Offline regression tests. Run with node tests/extension.cjs (Node 20+).
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const crypto = require("node:crypto");
const assert = require("node:assert/strict");
const read = file => fs.readFileSync(path.join(__dirname, "..", file), "utf8");
const manifest = JSON.parse(read("BrowserExtension/manifest.json"));
const id = crypto.createHash("sha256").update(Buffer.from(manifest.key, "base64")).digest("hex")
  .slice(0, 32).replace(/./g, c => String.fromCharCode(97 + parseInt(c, 16)));
assert(read("src/BrowserBridge.cs").includes("chrome-extension://" + id));
const flush = () => new Promise(resolve => setImmediate(resolve));

async function test(browser, agent, pathname) {
  let put, scheduled, removed, last, action = "", target;
  const tabs = new Map();
  const worker = {
    chrome: {
      tabs: {
        onRemoved: { addListener: fn => removed = fn },
        onUpdated: { addListener() {} },
        sendMessage: async (tab, message) => { target = tab; return tabs.get(tab).send(message); }
      },
      runtime: { onMessage: { addListener: fn => put = fn } }
    },
    setTimeout: fn => scheduled = fn, clearTimeout() {}, AbortSignal,
    fetch: async (url, opts) => {
      last = { url, ...JSON.parse(opts.body) };
      return { ok: true, text: async () => action };
    }
  };
  vm.runInNewContext(read("BrowserExtension/worker.js"), worker);
  function open(tabId, yt) {
    let receive, periodic, playing = false, skip = 0, loaded = !yt;
    let title = yt ? "Example video" : "Example track";
    const video = { currentSrc: "", readyState: 1, get paused() { return !playing; },
      async play() { playing = true; }, pause() { playing = false; } };
    const next = { getAttribute: () => "Следующая", click: () => skip++ };
    const toggle = { getAttribute: () => playing ? "Пауза" : "Воспроизвести", click: () => playing = !playing };
    const root = {
      querySelector: q => q === "video" ? video : q.startsWith(".ytp-next") ? next : null,
      querySelectorAll: () => [toggle, next], get innerText() { return title; }
    };
    const document = { hidden: false, addEventListener() {}, get title() { return title + " - YouTube"; },
      querySelector: q => !loaded || q.includes("metadata") ? null : root };
    const page = {
      document, navigator: { userAgent: agent }, location: { hostname: yt ? "www.youtube.com" : "vk.ru", pathname },
      crypto, setInterval: fn => periodic = fn, setTimeout: fn => fn(), clearTimeout() {},
      chrome: { runtime: { id, onMessage: { addListener: fn => receive = fn },
        sendMessage: async msg => put(msg, { tab: { id: tabId }, frameId: 0 }) } }
    };
    vm.runInNewContext(read("BrowserExtension/player.js"), page);
    const tab = {
      start() { loaded = true; playing = true; periodic(); document.hidden = true; periodic(); },
      get playing() { return playing; }, get skip() { return skip; },
      send(msg) { let reply; receive(msg, {}, ok => reply = ok); return reply; },
      change() { title += " changed"; }
    };
    tabs.set(tabId, tab);
    return tab;
  }
  async function send(command) {
    action = command;
    await scheduled();
    await flush();
    action = "";
  }
  const yt = open(1, true);
  await flush();
  assert.equal(last.url, "http://127.0.0.1:48923/ucbp/player");
  assert.equal(last.browser, browser);
  assert.equal(last.idle, true);
  const vk = open(2, false);
  await flush();
  vk.start();
  await flush();
  assert.equal(last.site, "VK");
  await send("pause");
  assert.equal(vk.playing, false);
  yt.start();
  await flush();
  assert.equal(last.site, "YouTube");
  assert.equal(last.title, "Example video");
  await send("pause");
  assert.equal(target, 1);
  assert.equal(yt.playing, false);
  await send("play");
  assert(yt.playing && !vk.playing);
  if (!pathname.startsWith("/shorts/")) {
    await send("next");
    assert.equal(yt.skip, 1);
    assert.equal(vk.skip, 0);
  } else assert.equal(last.next, false);
  yt.change();
  assert.equal(yt.send({ ...last, action: "pause" }), false);
  assert(yt.playing);
  removed(1);
  await flush();
  assert.equal(last.site, "VK");
  await send("play");
  assert(vk.playing);
  console.log("OK", browser, pathname);
}

(async () => {
  for (const [browser, agent] of [["yandex", "Chrome/134 YaBrowser/25"], ["chrome", "Chrome/134"], ["opera", "Chrome/134 OPR/119"]])
    for (const route of ["/watch", "/live/example", "/shorts/example"]) await test(browser, agent, route);
})().catch(err => { console.error(err); process.exitCode = 1; });
