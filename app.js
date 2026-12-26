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
  size.widths = panels.map((panel) => panel.offsetWidth);
}

const seam = document.createElement("div");
seam.className = "seam";
seam.append(document.createElement("i"));
panels.at(-1).before(seam);

// position 0..4 runs through the chapters; below 0 the first one is still arriving.
// The panels share one pose, so they move as a single screen: it rests in the middle, drifts to
// the side and back. While it is out there, a line of light crosses it and leaves the next image.
function renderTour(position) {
  const last = articles.length - 1;
  const current = gsap.utils.clamp(0, last, Math.floor(position));
  const boundary = gsap.utils.clamp(1, last, Math.round(position));
  const swept = animated ? ease((position - boundary + 0.2) / 0.4) : Number(position >= boundary);
  const lead = boundary % 2 ? 1 : -1;

  let offset = current + 0.5 - position;
  if (current === 0 && offset > 0) offset *= 0.3;
  if (current === last && offset < 0) offset *= 0.5;
  const exit = current % 2 ? 1 : -1;
  const side = offset > 0 ? -exit : exit;
  const away = ease(Math.abs(offset) * 2);
  const pose = animated
    ? { x: side * away * size.depth * 0.11, z: -130 * away, rotationY: -side * away * 8 }
    : { x: 0, z: 0, rotationY: 0 };
  const line = lead * (swept - 0.5) * size.depth * 1.08;

  articles.forEach((article, index) => {
    const active = index === current;
    const leaving = index === boundary - 1;
    const shown = (leaving && swept < 1) || (index === boundary && swept > 0);
    const half = size.widths[index] / 2;
    // The image being left keeps the part ahead of the light, the next one the part behind it.
    const cut = shown && swept > 0 && swept < 1 ? half + (leaving === lead > 0 ? line : -line) : -200;
    const inset = leaving === lead > 0 ? `-200px -200px -200px ${cut}px` : `-200px ${cut}px -200px -200px`;
    gsap.set(panels[index], { ...pose, autoAlpha: Number(shown), yPercent: -50, clipPath: `inset(${inset})` });

    const distance = index + 0.5 - position;
    const turn = Math.abs(distance) * (index === 0 && distance > 0 ? 0.6 : index === last && distance < 0 ? 1 : 2);
    gsap.set(article, {
      autoAlpha: animated ? ease((0.62 - turn) / 0.3) : Number(active),
      yPercent: -50,
      y: animated ? Math.sign(distance) * ease(turn) * 44 : 0,
    });
    article.style.pointerEvents = active ? "auto" : "none";
    steps[index].ariaCurrent = String(active);
    steps[index].style.setProperty("--fill", gsap.utils.clamp(0, 1, position - index));
  });
  const height = size.panels[boundary - 1] + (size.panels[boundary] - size.panels[boundary - 1]) * swept;
  gsap.set(seam, { ...pose, z: pose.z + 4, height, yPercent: -50, autoAlpha: animated ? Math.sin(Math.PI * swept) ** 0.7 : 0 });
  gsap.set(seam.firstChild, { x: line });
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
