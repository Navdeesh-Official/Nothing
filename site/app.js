const select = (selector) => document.querySelector(selector);
const header = select("header");
const menu = select("#menu");
const overview = select("#overview");
const chapters = [...document.querySelectorAll(".tour article")];
const motion = select("#motion");
const preference = matchMedia("(prefers-reduced-motion: reduce)");
let reduced = preference.matches;
let animations;
let current = 0;

menu.onclick = () =>
  menu.setAttribute(
    "aria-expanded",
    menu.getAttribute("aria-expanded") !== "true",
  );
header.addEventListener("click", (event) => {
  if (event.target.closest("a")) menu.setAttribute("aria-expanded", false);
});
document.addEventListener("keydown", (event) => {
  if (event.key === "Escape") menu.setAttribute("aria-expanded", false);
});

// Keep native scroll restoration instant when measuring the sticky scene.
document.querySelectorAll('a[href^="#"]').forEach((link) => {
  link.onclick = (event) => {
    if (
      reduced ||
      event.metaKey ||
      event.ctrlKey ||
      event.shiftKey ||
      event.altKey
    )
      return;
    event.preventDefault();
    if (location.hash !== link.hash) history.pushState(null, "", link.hash);
    select(link.hash).scrollIntoView({ behavior: "smooth" });
  };
});

function updateHeader() {
  header.classList.toggle("scrolled", window.scrollY > 30);
}
window.addEventListener("scroll", updateHeader, { passive: true });
updateHeader();

function tourDistance() {
  return overview.offsetHeight - select(".stage").offsetHeight;
}

function goToChapter(number) {
  if (reduced || number > chapters.length) {
    select(reduced ? ".tour" : "#features").scrollIntoView({
      behavior: reduced ? "instant" : "smooth",
    });
    return;
  }
  window.scrollTo({
    top: (tourDistance() * number) / (chapters.length + 0.25),
    behavior: "smooth",
  });
}

const steps = chapters.map((article, index) => {
  const step = document.createElement("button");
  step.ariaLabel = article.querySelector("h2").textContent;
  step.onclick = () => goToChapter(index + 1);
  select("#steps").append(step);
  return step;
});
select("#next").onclick = () => goToChapter(current + 1);

function setChapter(number) {
  current = number;
  select("#next span").textContent = number
    ? number === chapters.length
      ? "Features"
      : "Next"
    : "Scroll to explore";
  chapters.forEach((article, index) => {
    const active = number === index + 1;
    article.inert = !active;
    article.querySelector("button").classList.toggle("active", active);
    steps[index].setAttribute("aria-current", active);
  });
  select(".intro").inert = number !== 0;
}

function buildTour() {
  const timeline = gsap.timeline({
    defaults: { ease: "power2.inOut" },
    scrollTrigger: {
      trigger: overview,
      start: 0,
      end: tourDistance,
      scrub: 0.45,
    },
    onUpdate() {
      const nearest = Math.round(this.time());
      if (nearest !== current) setChapter(nearest);
    },
  });
  timeline
    .to(".intro", { yPercent: -35, autoAlpha: 0, duration: 0.55 }, 0)
    .to(".land", { scale: 1.35, autoAlpha: 0.12, duration: 1 }, 0)
    .to(
      ".tile",
      { rotationY: -95, rotationX: 16, z: 580, autoAlpha: 0, duration: 0.82 },
      0,
    )
    .to("#next", { color: "white", duration: 0.35 }, 0.36)
    .to("#steps", { autoAlpha: 1, duration: 0.25 }, 0.6);

  // Move through a stack of windows. The next two planes sit behind the focused one.
  chapters.forEach((article, index) => {
    const copy = article.firstElementChild;
    const windowPlane = article.lastElementChild;
    const arrival = index + 1;
    article.style.zIndex = chapters.length - index;
    const side = index % 2 ? -1 : 1;
    gsap.set(windowPlane, {
      xPercent: -50,
      yPercent: -50,
      x: 0,
      y: 0,
      rotationY: side * 50,
      z: -1350,
      autoAlpha: 0,
    });
    timeline
      .to(
        windowPlane,
        {
          autoAlpha: 0.62,
          rotationY: side * 38,
          yPercent: -88,
          xPercent: -32,
          z: -550,
          duration: Math.min(arrival, 2) - 0.68,
        },
        Math.max(0, arrival - 2),
      )
      .to(
        windowPlane,
        {
          autoAlpha: 1,
          xPercent: -50,
          yPercent: -50,
          z: 0,
          rotationY: 0,
          duration: 0.68,
        },
        arrival - 0.68,
      )
      .fromTo(
        copy,
        { autoAlpha: 0, y: 45 },
        { autoAlpha: 1, y: 0, duration: 0.48 },
        arrival - 0.68,
      );
    if (arrival < chapters.length) {
      timeline
        .to(copy, { autoAlpha: 0, y: -45, duration: 0.37 }, arrival + 0.08)
        .to(
          windowPlane,
          {
            autoAlpha: 0,
            z: 700,
            xPercent: side * 48 - 50,
            yPercent: 10,
            rotationY: side * -48,
            duration: 0.72,
          },
          arrival + 0.08,
        );
    }
  });
  timeline.to({}, { duration: 0.25 }, chapters.length);
}

function configureMotion() {
  const visibleChapter = current;
  const belowTour = overview.getBoundingClientRect().bottom <= 0;
  const previousHeight = overview.offsetHeight;
  animations?.revert();
  animations = null;
  document.body.classList.toggle("still", reduced);
  motion.ariaLabel = reduced ? "Enable motion" : "Pause motion";
  motion
    .querySelector("path")
    .setAttribute("d", reduced ? "M6 3v18l15-9z" : "M6 4h4v16H6zm8 0h4v16h-4z");
  setChapter(0);
  if (reduced) {
    chapters.forEach((article) => (article.inert = false));
    if (visibleChapter && !belowTour) {
      chapters[visibleChapter - 1].scrollIntoView({
        block: "center",
        behavior: "instant",
      });
    }
    if (belowTour)
      window.scrollBy({
        top: overview.offsetHeight - previousHeight,
        behavior: "instant",
      });
    return;
  }
  if (belowTour)
    window.scrollBy({
      top: overview.offsetHeight - previousHeight,
      behavior: "instant",
    });
  animations = gsap.context(() => {
    buildTour();
    gsap.utils.toArray(".reveal").forEach((element) => {
      gsap.from(element, {
        scrollTrigger: { trigger: element, start: "top 94%", once: true },
        opacity: 0,
        y: 45,
        duration: 0.9,
        ease: "power3.out",
      });
    });
  });
}
motion.onclick = () => {
  reduced = !reduced;
  configureMotion();
};
preference.onchange = (event) => {
  reduced = event.matches;
  configureMotion();
};
overview.onpointermove = (event) => {
  if (current || reduced || event.pointerType !== "mouse") return;
  gsap.to(".visual img", {
    rotationY: (event.clientX / innerWidth - 0.5) * 24,
    rotationX: (0.5 - event.clientY / innerHeight) * 20,
    duration: 1.1,
    ease: "power3.out",
  });
};

const viewer = select("dialog");
const film = select("dialog video");
const still = select("#still");
const player = select("#demos video");
const { clips, hardware } = window.NOTHING_DEMOS;
const demoButtons = [];

function play(video, clip) {
  video.poster = clip.poster;
  video.src = clip.src;
  video.ariaLabel = clip.title;
  video.play().catch(() => {
    // Native controls remain available if autoplay is blocked.
  });
}

function openViewer(images, autoplay = false) {
  player.pause();
  still.replaceChildren(...images);
  film.hidden = images.length > 0;
  viewer.showModal();
  if (!film.hidden) {
    film.muted = autoplay;
    play(film, clips[0]);
  }
}

select(".film").onclick = () => openViewer([]);
chapters.forEach((article) => {
  article.querySelector("button").onclick = () => {
    const plane = article.querySelector(".plane");
    const images = plane.dataset.originals.split(" ").map((source) => {
      const image = new Image();
      image.src = source;
      image.alt = plane.querySelector("img").alt;
      return image;
    });
    openViewer(images);
  };
});
select("#close").onclick = () => viewer.close();
viewer.onclick = (event) => {
  if (event.target === viewer) viewer.close();
};
viewer.onclose = () => {
  film.pause();
  film.removeAttribute("src");
  film.load();
};

function chooseDemo(index, autoplay) {
  demoButtons.forEach((button, i) =>
    button.setAttribute("aria-pressed", i === index),
  );
  const clip = clips[index];
  if (autoplay) play(player, clip);
  else {
    player.src = clip.src;
    player.poster = clip.poster;
    player.ariaLabel = clip.title;
  }
}

const titles = [
  "Launch film",
  "Fill a web form",
  "Update a task board",
  "Write in Notepad",
  "Set a focus timer",
];
clips.forEach((clip, index) => {
  const button = document.createElement("button");
  const time = document.createElement("span");
  time.textContent = clip.runtime;
  const preview = new Image();
  preview.alt = "";
  preview.src = clip.poster;
  preview.loading = "lazy";
  button.append(preview, titles[index], time);
  button.onclick = () => (index ? chooseDemo(index, true) : openViewer([]));
  demoButtons.push(button);
  select("#playlist").append(button);
});

const labels = [
  "Laptop",
  "Processor",
  "Graphics",
  "Memory",
  "Storage",
  "Display",
  "Windows",
  "Local model",
];
Object.values(hardware).forEach((value, index) => {
  const label = document.createElement("dt");
  const data = document.createElement("dd");
  label.textContent = labels[index];
  data.textContent = value;
  select("dl").append(label, data);
});

const examples = [...document.querySelectorAll("figure")];
document.querySelectorAll(".choices details").forEach((choice, index) => {
  choice.ontoggle = () => {
    if (!choice.open) return;
    examples.forEach((example, i) => (example.hidden = i !== index));
  };
  choice.querySelector("summary").onclick = (event) => {
    if (choice.open) event.preventDefault();
  };
});

const requested = new URLSearchParams(location.search).get("play");
const clipIndex = clips.findIndex((clip) => clip.id === requested);
chooseDemo(Math.max(clipIndex, 1), clipIndex > 0);
if (clipIndex === 0) openViewer([], true);
gsap.registerPlugin(ScrollTrigger);
configureMotion();
