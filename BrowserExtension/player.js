// Commands only address the main player in this document, never a feed preview.
const youtube = location.hostname.endsWith("youtube.com");
const token = crypto.randomUUID();
const signature = [navigator.userAgent, ...(navigator.userAgentData?.brands || []).map(x => x.brand)].join(" ");
const browser = /YaBrowser|Yandex/i.test(signature) ? "yandex" : /\bOPR\/|Opera/i.test(signature) ? "opera" : "chrome";
let hasPlayed = false;
let last = "";
let lastUrl = "";

function player() {
  if (youtube) {
    const shorts = location.pathname.startsWith("/shorts/");
    if (!shorts && location.pathname !== "/watch" && !location.pathname.startsWith("/live/")) return null;
    const root = shorts
      ? document.querySelector("ytd-reel-video-renderer[is-active], ytd-reel-video-renderer[active]")
      : document.querySelector("#movie_player") || document.querySelector("ytd-watch-flexy ytd-player, ytd-player .html5-video-player");
    const video = root?.querySelector("video.html5-main-video") || root?.querySelector("video");
    if (!video || (video.paused && !video.currentSrc && !video.srcObject && !video.readyState)) return null;
    const heading = shorts ? root.querySelector("h2") : document.querySelector("ytd-watch-metadata h1, #title h1");
    const title = heading?.textContent?.trim() || document.title.replace(/ - YouTube$/, "").trim() || "YouTube";
    const next = shorts ? null : root.querySelector(".ytp-next-button:not([aria-disabled=true]):not([disabled])");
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
  if (youtube && location.href !== lastUrl) {
    lastUrl = location.href;
    hasPlayed = false;
  }
  const media = player();
  if (media?.playing) hasPlayed = true;
  const show = media && (hasPlayed || !document.hidden);
  const state = show ? {
    token, site: youtube ? "YouTube" : "VK", title: media.title.slice(0, 170),
    playing: media.playing, next: Boolean(media.next)
  } : null;
  const json = JSON.stringify(state);
  if (last !== json || force) {
    last = json;
    chrome.runtime.sendMessage({ browser, state }).catch(() => {});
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

let update;
for (const event of ["play", "playing", "loadedmetadata", "pause", "ended", "visibilitychange", "yt-navigate-finish", "yt-player-updated", "pageshow"]) {
  document.addEventListener(event, () => {
    clearTimeout(update);
    update = setTimeout(() => publish(true), 140);
  }, true);
}
setInterval(() => {
  if (!document.hidden || hasPlayed || youtube && document.querySelector("#movie_player video")?.paused === false) publish(true);
}, 5000);
publish();
