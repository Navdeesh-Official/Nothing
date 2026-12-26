const find = (selector) => document.querySelector(selector);
const all = (selector) => [...document.querySelectorAll(selector)];
const animated = document.documentElement.classList.contains("motion");
const reduced = { matches: !animated };
let lenis;
function glide(top) {
  if (lenis) lenis.scrollTo(top, { duration: 1.5 });
  else window.scrollTo({ top, behavior: "instant" });
}
const tour = find("#tour");
const articles = all("article");
const panels = all(".depth > *");
const steps = articles.map((article, index) => {
  const button = document.createElement("button");
  button.ariaLabel = article.querySelector("small").textContent;
  button.onclick = () => {
    const distance = tour.offsetHeight - find(".stage").offsetHeight;
    glide(tour.offsetTop + (distance * (index + 0.5)) / articles.length);
  };
  find(".steps").append(button);
  return button;
});

gsap.registerPlugin(ScrollTrigger);

const stage = find(".stage");
const depth = find(".depth");
const ease = (value) => {
  const t = gsap.utils.clamp(0, 1, value);
  return t * t * (3 - 2 * t);
};
const size = {};
function measureTour() {
  size.stage = stage.offsetHeight;
  size.tour = tour.offsetHeight;
  size.depth = depth.offsetWidth;
  size.panels = panels.map((panel) => panel.offsetHeight || 1);
}

// position 0..4 runs through the chapters; below 0 the first one is still arriving.
// The panels are faces of one card. It rests in the middle, slows to a stop at the side and
// turns over there, so the next image comes up in exactly the place the last one left.
function renderTour(position) {
  const last = articles.length - 1;
  const current = gsap.utils.clamp(0, last, Math.floor(position));
  articles.forEach((article, index) => {
    const active = index === current;
    let distance = index + 0.5 - position;
    if (index === 0 && distance > 0) distance *= 0.3;
    if (index === last && distance < 0) distance *= 0.5;
    const turn = Math.min(2, Math.abs(distance) * 2);
    const fold = turn > 1 ? 2 - turn : turn;
    const away = ease(fold);
    const exit = index % 2 ? 1 : -1;
    const side = distance > 0 ? -exit : exit;
    const angle = 90 * fold ** 1.7;
    const beside = size.panels[index + (distance > 0 ? -1 : 1)] ?? size.panels[index];
    gsap.set(panels[index], {
      autoAlpha: animated ? Number(turn < 2) : Number(active),
      rotationY: animated ? -side * (turn > 1 ? 180 - angle : angle) : 0,
      rotationX: animated ? 7 * Math.sin(Math.PI * turn) : 0,
      rotationZ: animated ? side * away * 4 : 0,
      z: animated ? away * 150 : 0,
      x: animated ? side * away * size.depth * 0.3 : 0,
      yPercent: -50,
      scale: animated ? 1 + (Math.sqrt(beside / size.panels[index]) - 1) * away : 1,
    });
    gsap.set(article, {
      autoAlpha: animated ? ease((0.58 - turn) / 0.3) : Number(active),
      yPercent: -50,
      y: animated ? Math.sign(distance) * ease(turn) * 70 : 0,
    });
    article.style.pointerEvents = active ? "auto" : "none";
    steps[index].ariaCurrent = String(active);
    steps[index].style.setProperty("--fill", gsap.utils.clamp(0, 1, position - index));
  });
}
function updateTour() {
  const top = tour.getBoundingClientRect().top;
  const arriving = Math.max(0, top) / size.stage;
  if (animated) {
    gsap.set(".depth-wrap,.captions-wrap,.steps", { y: -Math.min(Math.max(0, top), size.stage) });
    gsap.set(stage, { opacity: gsap.utils.clamp(0, 1, 1.35 - arriving * 2) });
  }
  const progress = gsap.utils.clamp(0, 1, -top / (size.tour - size.stage));
  renderTour(arriving > 0 ? -arriving * 0.75 : progress * articles.length);
}
function refreshTour() {
  measureTour();
  updateTour();
}
measureTour();
ScrollTrigger.create({
  trigger: tour,
  start: "top bottom",
  end: "bottom top",
  onUpdate: updateTour,
  onRefresh: refreshTour,
});
refreshTour();

const preview = find("#preview");
let still = preview.firstElementChild;
for (const detail of all("details[data-image]")) {
  detail.name = "features";
  detail.ontoggle = () => {
    if (detail.open) {
      still.dataset.shot = detail.dataset.image;
      if (detail.dataset.flip === undefined) delete still.dataset.flip;
      else still.dataset.flip = "";
      still.src = shot(still.dataset.shot, flipped(still));
      preview.firstElementChild.alt =
        detail.querySelector("summary").textContent;
      if (animated)
        preview.animate(
          [
            { clipPath: "inset(0 0 100% 0)", transform: "translateY(60px) scale(1.12) rotateX(-18deg)" },
            { clipPath: "inset(0 0 0% 0)", transform: "none" },
          ],
          { duration: 850, easing: "cubic-bezier(.16,1,.3,1)" },
        );
    }
    ScrollTrigger.refresh();
  };
}

const { clips, machine } = window.NOTHING_DEMOS;
const dialog = find("dialog");
const video = find("dialog video");
const photo = find("dialog img");
function show(title, isVideo) {
  find("#caption").textContent = title;
  video.hidden = !isVideo;
  photo.hidden = isVideo;
  dialog.classList.toggle("film", isVideo);
  dialog.showModal();
  lenis?.stop();
}
function play(id) {
  const clip = clips.find((item) => item.id === id);
  if (!clip) return;
  video.poster = clip.poster;
  video.src = clip.src;
  show(clip.title, true);
  video.play().catch(() => {
    /* Native controls remain available when autoplay is blocked. */
  });
}
function enlarge(name, flip, title) {
  photo.src = shot(name, flip);
  photo.alt = title;
  show(title, false);
}
find("#close").onclick = () => dialog.close();
dialog.onclick = (e) => {
  if (e.target === dialog) dialog.close();
};
dialog.onclose = () => {
  lenis?.start();
  video.pause();
  video.removeAttribute("src");
  video.load();
  const url = new URL(location);
  url.searchParams.delete("play");
  history.replaceState(null, "", url);
};
preview.onclick = () => enlarge(still.dataset.shot, flipped(still), still.alt);
all("[data-still]").forEach(
  (button) => (button.onclick = () => enlarge(button.dataset.still, false, "Keyboard shortcuts")),
);
all("[data-play]").forEach(
  (button) => (button.onclick = () => play(button.dataset.play)),
);

const poster = find("#poster");
for (const [key, value] of Object.entries(machine)) {
  const label = document.createElement("dt");
  const description = document.createElement("dd");
  label.textContent = key;
  description.textContent = value;
  find("dl").append(label, description);
}
clips.slice(1).forEach((clip, i) => {
  const item = document.createElement("button");
  item.textContent = clip.title;
  function select() {
    all("#playlist button").forEach(
      (button) => (button.ariaCurrent = String(button === item)),
    );
    poster.firstElementChild.src = clip.poster;
    poster.dispatchEvent(new CustomEvent("clip", { detail: clip }));
    poster.ariaLabel = "Play " + clip.title;
    poster.onclick = () => play(clip.id);
  }
  find("#playlist").append(item);
  item.onfocus = item.onmouseenter = select;
  item.onclick = () => {
    select();
    play(clip.id);
  };
  if (i === 0) select();
});
const requested = new URLSearchParams(location.search).get("play");
if (requested) addEventListener("DOMContentLoaded", () => play(requested));
