// Only the main page player may receive a command, never an item in the feed.
const youtube = location.hostname.endsWith("youtube.com");
const token = crypto.randomUUID();
let hasPlayed = false;
let last = "";

function player() {
  if (youtube) {
    if (location.pathname !== "/watch") return null;
    const root = document.querySelector("#movie_player");
    const video = root?.querySelector("video.html5-main-video");
    if (!video || !video.currentSrc) return null;
    const title = document.querySelector("ytd-watch-metadata h1")?.textContent.trim()
      || document.title.replace(/ - YouTube$/, "");
    const next = root.querySelector(".ytp-next-button:not([aria-disabled=true])");
    return { title, playing: !video.paused && !video.ended, video, next };
  }

  const root = document.querySelector('#page_header [class*="TopNavigation__player"]');
  if (!root) return null;
  const buttons = Array.from(root.querySelectorAll("button,[role=button]"));
  const name = button => (button.getAttribute("aria-label") || button.title || button.textContent).trim();
  const toggle = buttons.find(button => /^(воспроиз|продолжить|слушать|пауза|приостанов|остановить|play|pause)/i.test(name(button)));
  if (!toggle) return null;
  const next = buttons.find(button => /^(следующ|next)/i.test(name(button)) && !button.disabled);
  const playing = /^(пауза|приостанов|остановить|pause)/i.test(name(toggle));
  const title = root.innerText.trim().split(/предыдущ|воспроиз|пауза|следующ/i)[0].trim();
  return { title: title || "Музыка VK", playing, toggle, next };
}

function publish(force = false) {
  if (!chrome.runtime?.id) return;
  const media = player();
  if (media?.playing) hasPlayed = true;
  const show = media && (hasPlayed || !document.hidden);
  const state = show ? {
    token, site: youtube ? "YouTube" : "VK", title: media.title.slice(0, 170),
    playing: media.playing, next: Boolean(media.next)
  } : null;
  const json = JSON.stringify(state);
  if (last !== json || (force && state)) {
    last = json;
    chrome.runtime.sendMessage({ state }).catch(() => {});
  }
}

chrome.runtime.onMessage.addListener((request, sender, reply) => {
  const media = player();
  if (!media || request.token !== token || media.title.slice(0, 170) !== request.title) {
    reply(false);
    return;
  }
  if (request.action === "next") {
    if (!media.next) { reply(false); return; }
    media.next.click();
  } else if (request.action === "play" || request.action === "pause") {
    const play = request.action === "play";
    if (play !== media.playing) {
      if (media.toggle) media.toggle.click();
      else if (play) media.video.play().catch(() => publish(true));
      else media.video.pause();
    }
  } else { reply(false); return; }
  setTimeout(() => publish(true), 250);
  reply(true);
});

for (const event of ["play", "pause", "ended", "visibilitychange", "yt-navigate-finish"]) {
  document.addEventListener(event, () => setTimeout(() => publish(true), 160), true);
}
setInterval(() => {
  if (!document.hidden || hasPlayed) publish(true);
}, 5000);
publish();
