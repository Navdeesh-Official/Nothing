const find = (selector) => document.querySelector(selector);
const all = (selector) => [...document.querySelectorAll(selector)];
const reduced = matchMedia("(prefers-reduced-motion: reduce)");
const tour = find("#tour");
const articles = all("article");
const panels = all(".depth img");
const steps = articles.map((article, index) => {
  const button = document.createElement("button");
  button.ariaLabel = article.querySelector("small").textContent;
  button.onclick = () => {
    const distance = tour.offsetHeight - find(".stage").offsetHeight;
    window.scrollTo({
      top: tour.offsetTop + (distance * (index + 0.5)) / articles.length,
      behavior: reduced.matches ? "instant" : "smooth",
    });
  };
  find(".steps").append(button);
  return button;
});

gsap.registerPlugin(ScrollTrigger);
gsap.matchMedia().add("(prefers-reduced-motion: no-preference)", () => {
  gsap.from(".intro > *", {
    y: 24,
    opacity: 0,
    duration: 0.85,
    stagger: 0.1,
    ease: "power3.out",
  });
  gsap.to(".silk", {
    scale: 1.24,
    yPercent: 12,
    scrollTrigger: {
      trigger: "#overview",
      start: "top top",
      end: "bottom top",
      scrub: true,
    },
  });
  gsap.to(".float", {
    rotationX: 48,
    yPercent: -90,
    scale: 1.3,
    opacity: 0,
    scrollTrigger: {
      trigger: "#overview",
      start: "top top",
      end: "65% top",
      scrub: true,
    },
  });
  for (const heading of all(".section h2")) {
    gsap.from(heading, {
      y: 42,
      opacity: 0,
      duration: 0.8,
      scrollTrigger: { trigger: heading, start: "top 92%" },
    });
  }
});

function renderTour(progress) {
  const position = progress * articles.length;
  const current = Math.min(articles.length - 1, Math.floor(position));
  articles.forEach((article, index) => {
    const distance = index + 0.5 - position;
    const active = index === current;
    const tilt = reduced.matches ? 0 : Math.max(-1, Math.min(1, distance));
    const opacity = reduced.matches
      ? Number(active)
      : gsap.utils.clamp(0, 1, (0.62 - Math.abs(distance)) * 4.5);
    gsap.set(panels[index], {
      autoAlpha: opacity,
      rotationY: -tilt * 44,
      rotationX: tilt * 13,
      z: -Math.abs(tilt) * 380,
      xPercent: tilt * 22,
      yPercent: -50 + tilt * 16,
    });
    gsap.set(article, { autoAlpha: Number(active), yPercent: -50, y: tilt * 60 });
    steps[index].ariaCurrent = String(active);
  });
}
const trigger = ScrollTrigger.create({
  trigger: tour,
  start: "top top",
  end: "bottom bottom",
  onUpdate: (self) => renderTour(self.progress),
  onRefresh: (self) => renderTour(self.progress),
});
reduced.addEventListener("change", () => renderTour(trigger.progress));

const preview = find("#preview");
let still = "conversation";
for (const detail of all("details[data-image]")) {
  detail.name = "features";
  detail.ontoggle = () => {
    if (detail.open) {
      still = detail.dataset.image;
      preview.firstElementChild.src = "media/" + still + ".png";
      preview.firstElementChild.alt =
        detail.querySelector("summary").textContent;
      if (!reduced.matches)
        preview.animate(
          [
            { opacity: 0.35, transform: "translateY(15px)" },
            { opacity: 1, transform: "none" },
          ],
          350,
        );
    }
    ScrollTrigger.refresh();
  };
}

const { clips, vm, hardware } = window.NOTHING_DEMOS;
const dialog = find("dialog");
const video = find("video");
const photo = find("dialog img");
function show(title, isVideo) {
  find("#caption").textContent = title;
  video.hidden = !isVideo;
  photo.hidden = isVideo;
  dialog.showModal();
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
function enlarge(name) {
  photo.src = "media/" + name + ".png";
  photo.alt =
    name === "keys" ? "Keyboard shortcuts" : preview.firstElementChild.alt;
  show(photo.alt, false);
}
find("#close").onclick = () => dialog.close();
dialog.onclick = (e) => {
  if (e.target === dialog) dialog.close();
};
dialog.onclose = () => {
  video.pause();
  video.removeAttribute("src");
  video.load();
  const url = new URL(location);
  url.searchParams.delete("play");
  history.replaceState(null, "", url);
};
preview.onclick = () => enlarge(still);
all("[data-still]").forEach(
  (button) => (button.onclick = () => enlarge(button.dataset.still)),
);
all("[data-play]").forEach(
  (button) => (button.onclick = () => play(button.dataset.play)),
);

const switches = all(".switch button");
const poster = find("#poster");
function playlist(laptop) {
  switches.forEach(
    (button, i) => (button.ariaPressed = String(i === Number(laptop))),
  );
  find("#machine").textContent = laptop
    ? "HP Victus · GTX 1650 with 4 GB VRAM · Local Fast with Qwen and Vocaela"
    : "Windows Server 2022 · 8 Xeon vCPUs · Saved routines replay locally without model planning.";
  const specs = find("dl");
  specs.replaceChildren();
  for (const [key, value] of Object.entries(laptop ? hardware : vm)) {
    const label = document.createElement("dt");
    const description = document.createElement("dd");
    label.textContent = key;
    description.textContent = value;
    specs.append(label, description);
  }
  const list = find("#playlist");
  list.replaceChildren();
  const titles = [
    "Create a guest pass",
    "Update a task board",
    "Write in Notepad",
    "Start a rehearsal",
  ];
  const ids = laptop
    ? ["cu-onboarding", "cu-tasks", "cu-notepad", "cu-workspace"]
    : ["form", "tasks", "note", "focus"];
  ids.forEach((id, i) => {
    const clip = clips.find((item) => item.id === id);
    const item = document.createElement("button");
    item.textContent = laptop
      ? [
          "Fill a web form",
          "Triage tasks",
          "Write in Notepad",
          "Set a focus timer",
        ][i]
      : titles[i];
    function select() {
      all("#playlist button").forEach(
        (button) => (button.ariaCurrent = String(button === item)),
      );
      poster.firstElementChild.src = clip.poster;
      poster.ariaLabel = "Play " + item.textContent;
      poster.onclick = () => play(id);
    }
    list.append(item);
    item.onfocus = item.onmouseenter = select;
    item.onclick = () => {
      select();
      play(id);
    };
    if (i === 0) select();
  });
}
switches.forEach((button, i) => (button.onclick = () => playlist(i === 1)));
const requested = new URLSearchParams(location.search).get("play");
playlist(requested?.startsWith("cu-") ?? false);
if (requested) play(requested);
