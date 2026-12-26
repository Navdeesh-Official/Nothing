"use strict";
// Custom controls. Playback comes first: the aura samples the film six times a second into a
// tiny canvas, and the ribbon is painted at a low resolution. Neither uses a CSS filter.
{
const aura = find("#aura");
const light = aura.getContext("2d");
const seek = find("#seek");
const volume = find("#volume");
const box = find("#player");
const clock = (t) => Math.floor(t / 60) + ":" + String(Math.floor(t % 60)).padStart(2, "0");
let idle = 0;
let frame = 0;
let dragging = false;

function wake() {
  dialog.classList.remove("idle");
  clearTimeout(idle);
  idle = setTimeout(() => {
    if (!video.paused && !box.querySelector(":focus-visible")) dialog.classList.add("idle");
  }, 2400);
}
function toggle() {
  if (video.paused) video.play().catch(() => {});
  else video.pause();
}
function paint() {
  const length = video.duration || 0;
  if (!dragging) seek.value = length ? (video.currentTime / length) * 1000 : 0;
  const share = seek.value / 10;
  dialog.style.setProperty("--played", share);
  const now = dragging ? (seek.value / 1000) * length : video.currentTime;
  find("#time").textContent = clock(now) + " / " + clock(length);
  seek.setAttribute("aria-valuetext", clock(now) + " of " + clock(length));
}
function draw(source) {
  try {
    light.globalAlpha = 0.3;
    light.filter = "blur(3px)";
    light.drawImage(source, 6, 4, aura.width - 12, aura.height - 8);
  } catch { /* The first frame has not arrived. */ }
}

const ribbon = find("#infinity");
const ink = ribbon.getContext("2d");
const loopPath = Array.from({ length: 241 }, (_, i) => {
  const a = (i / 240) * Math.PI * 2;
  const d = 1 + Math.sin(a) ** 2;
  return [480 + (455 * Math.cos(a)) / d, 270 + (640 * Math.sin(a) * Math.cos(a)) / d];
});
function strand(from, to, width, color) {
  ink.beginPath();
  for (let i = from; i <= to; i++) ink.lineTo(...loopPath[((i % 240) + 240) % 240]);
  ink.lineWidth = width;
  ink.strokeStyle = color;
  ink.stroke();
}
function paintRibbon(time) {
  ink.clearRect(0, 0, 960, 540);
  ink.lineCap = ink.lineJoin = "round";
  strand(0, 240, 1, "#ffffff2b");
  const head = Math.round((time / (video.loop ? 4200 : 8000)) * 240);
  for (const [offset, color] of [[0, "#7d8cff"], [120, "#ff79d6"]]) {
    for (let k = 0; k < 6; k++) {
      const start = head + offset + k * 6;
      ink.globalAlpha = (k + 1) / 6;
      strand(start, start + 6, 10, color + "38");
      strand(start, start + 6, 2.4, k > 3 ? "#ffffff" : color);
    }
    ink.globalAlpha = 1;
  }
}
let painted = 0;
let sampled = 0;
let opened = 0;
// 1 is full effect. Each second with dropped frames halves the effect rate, down to a still ribbon.
let ease = 1;
let checked = 0;
let last = { droppedVideoFrames: 0, totalVideoFrames: 0 };
function protect(time) {
  if (time - checked < 1000 || video.paused || !video.getVideoPlaybackQuality) return;
  checked = time;
  const now = video.getVideoPlaybackQuality();
  const total = now.totalVideoFrames - last.totalVideoFrames;
  const dropped = now.droppedVideoFrames - last.droppedVideoFrames;
  last = now;
  if (total > 15 && dropped / total > 0.12) ease = Math.min(16, ease * 2);
}
function tick(time) {
  if (!dialog.open) return;
  frame = requestAnimationFrame(tick);
  if (video.hidden || document.hidden) return;
  opened ||= time;
  protect(time);
  if (time - sampled > 160 * Math.min(ease, 4) && video.readyState > 1) {
    sampled = time;
    if (!document.fullscreenElement) draw(video);
    paint();
  }
  // The ribbon runs in front while the film opens and after it ends, then clears out of the way.
  const front = time - opened < 2300 || video.ended;
  dialog.classList.toggle("front", front);
  if (animated && !document.fullscreenElement && ease < 16 && time - painted > (front ? 30 : 60) * ease) {
    painted = time;
    paintRibbon(time);
  }
}
new MutationObserver(() => {
  cancelAnimationFrame(frame);
  if (!dialog.open) return;
  light.clearRect(0, 0, aura.width, aura.height);
  if (video.hidden) {
    light.globalAlpha = 1;
    photo.decode().then(() => { light.globalAlpha = 1; light.filter = "blur(3px)"; light.drawImage(photo, 6, 4, aura.width - 12, aura.height - 8); }).catch(() => {});
  }
  opened = 0;
  sync();
  wake();
  if (!animated) paintRibbon(0);
  frame = requestAnimationFrame(tick);
}).observe(dialog, { attributeFilter: ["open"] });

function sync() {
  dialog.classList.toggle("playing", !video.paused);
  dialog.classList.toggle("ended", video.ended);
  const label = video.paused ? "Play" : "Pause";
  find("#toggle").ariaLabel = find("#bigplay").ariaLabel = label;
  find("#mute").ariaPressed = String(video.muted || !video.volume);
  volume.value = video.muted ? 0 : video.volume * 100;
  volume.style.setProperty("--v", volume.value + "%");
  wake();
}
for (const event of ["play", "pause", "ended", "seeking", "volumechange", "loadedmetadata"]) video.addEventListener(event, sync);
video.onclick = find("#toggle").onclick = find("#bigplay").onclick = toggle;
video.ondblclick = fullscreen;
seek.oninput = () => {
  dragging = true;
  if (video.duration) video.currentTime = (seek.value / 1000) * video.duration;
  paint();
};
seek.onchange = () => (dragging = false);
volume.oninput = () => {
  video.muted = false;
  video.volume = volume.value / 100;
};
find("#mute").onclick = () => {
  video.muted = !video.muted;
  if (!video.muted && !video.volume) video.volume = 1;
};
find("#loop").onclick = () => {
  video.loop = !video.loop;
  find("#loop").ariaPressed = String(video.loop);
  dialog.classList.toggle("endless", video.loop);
  if (video.loop && video.ended) video.play();
};
function fullscreen() {
  if (document.fullscreenElement) document.exitFullscreen();
  else if (box.requestFullscreen) box.requestFullscreen().catch(() => {});
  else video.webkitEnterFullscreen?.();
}
find("#full").onclick = fullscreen;
dialog.addEventListener("pointermove", wake);
dialog.addEventListener("keydown", (e) => {
  wake();
  if (video.hidden || e.ctrlKey || e.metaKey || e.altKey) return;
  const range = e.target.type === "range";
  const button = e.target.closest("button");
  const actions = {
    " ": () => !button && toggle(),
    k: toggle,
    m: () => find("#mute").click(),
    f: fullscreen,
    l: () => find("#loop").click(),
    ArrowRight: () => !range && (video.currentTime += 5),
    ArrowLeft: () => !range && (video.currentTime -= 5),
    ArrowUp: () => !range && (video.muted = false, video.volume = Math.min(1, video.volume + 0.1)),
    ArrowDown: () => !range && (video.volume = Math.max(0, video.volume - 0.1)),
  };
  const key = e.key.length === 1 ? e.key.toLowerCase() : e.key;
  if (!actions[key] || (range && key.startsWith("Arrow")) || (button && key === " ")) return;
  e.preventDefault();
  actions[key]();
});
}
