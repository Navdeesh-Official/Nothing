// Custom controls. The aura is the current frame, drawn tiny and blurred behind the player.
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
    light.globalAlpha = animated ? 0.14 : 1;
    light.drawImage(source, 0, 0, aura.width, aura.height);
  } catch { /* The first frame has not arrived. */ }
}
function tick() {
  if (!dialog.open) return;
  if (!video.hidden) {
    if (video.readyState > 1) draw(video);
    paint();
  }
  frame = requestAnimationFrame(tick);
}
new MutationObserver(() => {
  cancelAnimationFrame(frame);
  if (!dialog.open) return;
  light.clearRect(0, 0, aura.width, aura.height);
  if (video.hidden) {
    light.globalAlpha = 1;
    photo.decode().then(() => { light.globalAlpha = 1; light.drawImage(photo, 0, 0, aura.width, aura.height); }).catch(() => {});
  }
  sync();
  wake();
  tick();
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
dialog.addEventListener("pointermove", (e) => {
  wake();
  if (!animated || document.fullscreenElement) return;
  gsap.to(box, { rotationY: (e.clientX / innerWidth - 0.5) * 5, rotationX: (0.5 - e.clientY / innerHeight) * 4, transformPerspective: 1600, duration: 0.8 });
});
document.addEventListener("fullscreenchange", () => gsap.set(box, { clearProps: "transform" }));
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
