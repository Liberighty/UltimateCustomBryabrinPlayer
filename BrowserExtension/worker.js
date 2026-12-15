const players = new Map();
let polling = false;
let timer;

chrome.tabs.onRemoved.addListener(id => players.delete(id));
chrome.tabs.onUpdated.addListener((id, change) => {
  if (change.status === "loading") players.delete(id);
});
chrome.runtime.onMessage.addListener(({ state }, sender) => {
  if (!sender.tab || sender.frameId !== 0) return;
  const id = sender.tab.id;
  if (!state) { players.delete(id); return; }
  const previous = players.get(id);
  const changed = !previous || previous.playing !== state.playing || previous.title !== state.title;
  players.set(id, { ...state, id, changedAt: changed ? Date.now() : previous.changedAt });
  if (changed || !timer) exchange();
});

async function exchange() {
  if (polling) return;
  clearTimeout(timer);
  polling = true;
  let delay = 1000;
  try {
    const selected = [...players.values()]
      .sort((a, b) => Number(b.playing) - Number(a.playing) || b.changedAt - a.changedAt)[0];
    if (!selected) return;
    const { token, site, title, playing, next } = selected;
    const response = await fetch("http://127.0.0.1:48923/ucbp/player", {
      method: "POST", cache: "no-store", credentials: "omit", redirect: "error",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ token, site, title, playing, next }),
      signal: AbortSignal.timeout(2500)
    });
    const action = await response.text();
    if (response.ok && ["play", "pause", "next"].includes(action)) {
      await chrome.tabs.sendMessage(selected.id, { token, title, action });
      delay = 250;
    }
  } catch {
    delay = 4000;
  } finally {
    polling = false;
    timer = players.size ? setTimeout(exchange, delay) : null;
  }
}
