const players = new Map();
let polling = false;
let timer;
let browser;
let idleAt = 0;
let dirty = false;
let sequence = 0;

function forget(id) {
  if (players.delete(id)) exchange();
}
chrome.tabs.onRemoved.addListener(forget);
chrome.tabs.onUpdated.addListener((id, change) => {
  if (change.discarded || change.status === "loading") forget(id);
});
chrome.runtime.onMessage.addListener((message, sender) => {
  if (!sender.tab || sender.frameId !== 0 || !["yandex", "chrome", "opera"].includes(message.browser)) return;
  browser = message.browser;
  const id = sender.tab.id;
  const previous = players.get(id);
  const state = message.state;
  if (!state) {
    if (previous) forget(id);
    else if (!players.size && Date.now() - idleAt >= 4000) exchange();
    return;
  }
  const changed = !previous || previous.playing !== state.playing || previous.title !== state.title || previous.token !== state.token;
  players.set(id, { ...state, id, changedAt: changed ? ++sequence : previous.changedAt });
  if (changed || !timer) exchange();
});

async function exchange() {
  if (polling) { dirty = true; return; }
  clearTimeout(timer);
  polling = true;
  dirty = false;
  let delay = 1000;
  try {
    const selected = [...players.values()]
      .sort((a, b) => Number(b.playing) - Number(a.playing) || b.changedAt - a.changedAt)[0];
    if (!selected) idleAt = Date.now();
    const { token, site, title, playing, next } = selected || {};
    const response = await fetch("http://127.0.0.1:48923/ucbp/player", {
      method: "POST", cache: "no-store", credentials: "omit", redirect: "error",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ browser, token, site, title, playing, next, idle: !selected }),
      signal: AbortSignal.timeout(2500)
    });
    const action = await response.text();
    if (selected && response.ok && ["play", "pause", "next"].includes(action)) {
      try {
        await chrome.tabs.sendMessage(selected.id, { token, title, action });
      } catch {
        if (players.get(selected.id)?.token === token) players.delete(selected.id);
      }
      delay = 250;
    }
  } catch {
    delay = 4000;
  } finally {
    polling = false;
    timer = dirty || players.size ? setTimeout(exchange, dirty ? 80 : delay) : null;
  }
}
