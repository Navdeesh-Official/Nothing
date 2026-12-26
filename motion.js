"use strict";
// Loading, scroll choreography and pointer effects. app.js holds the page's behaviour.
{
const motionButton = find("#motion");
motionButton.textContent = animated ? "Motion: on" : "Motion: off";
motionButton.ariaPressed = String(animated);
motionButton.onclick = () => {
  try { localStorage.nothingMotion = animated ? "off" : "on"; } catch { return; }
  scrollTo(0, 0);
  location.reload();
};

// Split into words that slide up from behind a mask. Screen readers get the plain text.
function split(element) {
  const words = element.textContent.trim().split(/\s+/);
  element.ariaLabel = words.join(" ");
  element.innerHTML = words.map((w) => '<span class="mask" aria-hidden="true"><span>' + w + "</span></span>").join(" ");
  return element.querySelectorAll(".mask > span");
}

const combos = [
  ["Overlay", "Open the overlay.", ["Ctrl", "Space"], "overlay"],
  ["Full chat", "Open the full chat.", ["Ctrl", "I"], "chat"],
  ["Computer Use", "Hand over the screen.", ["Alt", "Space"], "hud"],
  ["Live Call", "Start talking.", ["Ctrl", "Alt", "V"], "voice"],
];
const opened = find(".opened");
const comboButtons = combos.map(([label], index) => {
  const button = document.createElement("button");
  button.textContent = label;
  button.onclick = () => {
    clearInterval(cycle);
    cycle = -1;
    showCombo(index);
  };
  find(".combos").append(button);
  return button;
});
const voice = '<svg class="voice" viewBox="-300 -100 600 200">' + Array.from({ length: 33 }, (_, i) => '<rect x="' + (i * 18 - 291) + '" y="-3" width="6" height="6" rx="3" style="--i:' + i + ";--h:" + (4 + 22 * Math.exp(-(((i - 16) / 8) ** 2))).toFixed(1) + '"/>').join("") + "</svg>";
let combo = -1;
let scene;
let cycle = 0;
// Keys go down one after another and stay down together, as a real shortcut does.
function showCombo(index) {
  const [, title, keys, result] = combos[index];
  if (index === combo) return press(0);
  combo = index;
  comboButtons.forEach((button, i) => (button.ariaPressed = String(i === index)));
  scene?.kill();
  const swap = () => {
    find("#keyname").textContent = title;
    opened.innerHTML = result === "voice" ? voice : '<img data-shot="' + result + '" src="' + shot(result) + '" alt="">';
    find(".combo").innerHTML = keys.map((key) => '<span class="cap' + (key === "Space" ? " wide" : "") + '" data-key="' + key.toLowerCase() + '"><b></b><i>' + key + "</i></span>").join('<em>+</em>');
  };
  if (!animated || !find(".cap")) {
    swap();
    if (animated) press(0);
    else all(".cap").forEach((cap) => cap.classList.add("down"));
    return;
  }
  scene = gsap.timeline()
    .to(opened.firstElementChild, { y: -70, z: -260, opacity: 0, duration: 0.28, ease: "power2.in" }, 0)
    .to("#keyname .mask > span, #keyname:not(:has(.mask))", { yPercent: -115, duration: 0.28, stagger: 0.02, ease: "power2.in" }, 0)
    .add(() => all(".cap").forEach((cap) => cap.classList.remove("down")), 0)
    .to(".cap, .combo em", { y: 46, opacity: 0, duration: 0.24, stagger: 0.025, ease: "power2.in" }, 0.08)
    .add(() => {
      gsap.set("#keyname", { clearProps: "transform" });
      swap();
      press(0.32);
    });
}
function press(arrive) {
  scene?.kill();
  const caps = all(".cap");
  const target = opened.firstElementChild;
  caps.forEach((cap) => cap.classList.remove("down"));
  gsap.set(target, { opacity: 0 });
  const words = split(find("#keyname"));
  scene = gsap.timeline();
  if (arrive) scene.fromTo(".cap, .combo em", { y: 60, rotationX: -50, opacity: 0 }, { y: 0, rotationX: 0, opacity: 1, duration: 0.55, stagger: 0.05, ease: "back.out(1.6)" }, 0);
  const first = arrive ? 0.62 : 0.15;
  caps.forEach((cap, i) => scene.add(() => {
    cap.classList.add("down");
    if (i < caps.length - 1) return;
    const box = cap.getBoundingClientRect();
    if (box.top < innerHeight && box.bottom > 0) silk.ripple?.(box.left + box.width / 2, box.top + box.height / 2);
  }, first + i * 0.24));
  const fire = first + (caps.length - 1) * 0.24 + 0.09;
  scene
    .fromTo(".combo", { "--pulse": 0 }, { "--pulse": 1, duration: 1.2, ease: "expo.out" }, fire)
    .fromTo(target, { y: 210, z: -500, rotationX: -58, scale: 0.45, opacity: 0 }, { y: 0, z: 0, rotationX: 0, scale: 1, opacity: 1, duration: 1.05, ease: "expo.out" }, fire)
    .fromTo(words, { yPercent: 115, rotation: 5 }, { yPercent: 0, rotation: 0, duration: 0.85, stagger: 0.05, ease: "expo.out" }, fire + 0.05)
    .add(() => caps.forEach((cap) => cap.classList.remove("down")), fire + 1.35);
}
// Pressing the same keys on a real keyboard moves the ones on screen.
for (const type of ["keydown", "keyup"]) {
  addEventListener(type, (e) => {
    const key = { Control: "ctrl", Alt: "alt", " ": "space" }[e.key] || e.key.toLowerCase();
    find('.cap[data-key="' + CSS.escape(key) + '"]')?.classList.toggle("down", type === "keydown");
  });
}

const shots = ["conversation", "settings", "chat", "settings", "keys", "cloud", "overlay", "chat", "hud"];
find(".plane").innerHTML = [0, 1, 2, 3].map((c) => '<div class="column">' + [0, 1, 2, 3, 4].map((r) => {
  const n = (c * 2 + r * 5) % 9;
  return '<img loading="lazy" data-shot="' + shots[n] + '"' + (n === 3 || n === 7 ? " data-flip" : "") + ' src="media/app/chat-white.webp" alt="">';
}).join("") + "</div>").join("");
showCombo(0);
dress();
if (theme.accent !== "White") setTheme({});

function start() {
  const wide = matchMedia("(min-width: 801px)").matches;
  const fine = matchMedia("(hover: hover) and (pointer: fine)").matches;
  history.scrollRestoration = "manual";
  lenis = new Lenis({ lerp: 0.085, wheelMultiplier: 0.95 });
  lenis.on("scroll", ScrollTrigger.update);
  gsap.ticker.add((time) => {
    lenis.raf(time * 1000);
    const wind = gsap.utils.clamp(-1, 1, lenis.velocity / 70);
    silk.wind += (wind - silk.wind) * 0.08;
  });
  gsap.ticker.lagSmoothing(0);
  all('a[href^="#"]').forEach((link) =>
    link.addEventListener("click", (event) => {
      event.preventDefault();
      const target = find(link.hash);
      const top = target.getBoundingClientRect().top + scrollY;
      glide(target === tour ? top + innerHeight * 0.5 : link.hash === "#overview" ? 0 : top - 40);
      history.replaceState(null, "", link.hash);
    }),
  );

  // Header leaves on the way down and returns on the way up.
  ScrollTrigger.create({
    start: 0,
    end: "max",
    onUpdate: (self) => {
      document.body.classList.toggle("down", self.direction > 0 && self.scroll() > innerHeight * 0.6);
    },
  });
  find("header").addEventListener("focusin", () => document.body.classList.remove("down"));

  const rail = find("#rail");
  const thumb = rail.firstElementChild;
  const reach = () => document.documentElement.scrollHeight - innerHeight;
  let grip = null;
  const place = () => {
    const height = Math.max(56, (innerHeight / document.documentElement.scrollHeight) * innerHeight * 2);
    thumb.style.height = height + "px";
    thumb.style.transform = "translateY(" + (scrollY / Math.max(1, reach())) * (innerHeight - 20 - height) + "px)";
  };
  const drag = (e) => lenis.scrollTo(((e.clientY - 10 - grip) / (innerHeight - 20 - thumb.offsetHeight)) * reach(), { lerp: 0.22 });
  rail.addEventListener("pointerdown", (e) => {
    e.preventDefault();
    const box = thumb.getBoundingClientRect();
    grip = e.clientY >= box.top && e.clientY <= box.bottom ? e.clientY - box.top : box.height / 2;
    rail.setPointerCapture(e.pointerId);
    rail.classList.add("held");
    drag(e);
  });
  rail.addEventListener("pointermove", (e) => grip !== null && drag(e));
  for (const event of ["pointerup", "pointercancel"]) rail.addEventListener(event, () => { grip = null; rail.classList.remove("held"); });
  lenis.on("scroll", place);
  addEventListener("resize", place);
  ScrollTrigger.addEventListener("refresh", place);
  place();

  // Hero: the wordmark opens and the camera travels through the overlay window.
  const title = find("h1");
  title.ariaLabel = "Nothing";
  title.innerHTML = [..."Nothing"].map((c) => '<span class="mask" aria-hidden="true"><span>' + c + "</span></span>").join("");
  gsap.timeline({ scrollTrigger: { trigger: "#overview", start: "top top", end: "bottom bottom", scrub: 0.6 } })
    .to("h1 .mask", { x: (i) => (i - 3) * innerWidth * 0.13, z: 300, rotationY: (i) => (i - 3) * -16, filter: "blur(14px)", opacity: 0, duration: 0.55, ease: "power2.in" }, 0)
    .to(".intro p, .actions, .scroll", { y: -110, opacity: 0, duration: 0.26, stagger: 0.03, ease: "power1.in" }, 0)
    .to(".actions", { visibility: "hidden", duration: 0.01 }, 0.32)
    .to(".float", { y: () => -innerHeight * 0.24, scale: 1.55, duration: 0.55, ease: "power2.inOut" }, 0)
    .to(silk, { zoom: 2.1, rise: -0.12, duration: 0.95, ease: "power1.in" }, 0)
    .to(silk, { level: 0.2, duration: 0.3 }, 0.65);

  // The overlay flies past the camera on the way down. On the way up it skips the oversized
  // part and settles straight back to its normal size.
  const fly = { shown: 0 };
  const overlay = find(".float > img");
  const setFly = () => gsap.set(overlay, { scale: 1 + fly.shown ** 3 * 3.6, opacity: 1 - gsap.utils.clamp(0, 1, fly.shown * 1.15 - 0.15) ** 2 });
  ScrollTrigger.create({
    trigger: "#overview",
    start: "top top",
    end: "bottom bottom",
    onUpdate: (self) => {
      const target = gsap.utils.clamp(0, 1, (self.progress - 0.55) / 0.4);
      if (self.direction > 0) {
        gsap.to(fly, { shown: target, duration: 0.25, overwrite: true, onUpdate: setFly });
      } else {
        gsap.killTweensOf(fly);
        fly.shown = 0;
        // Fade in at normal size only once the tour has cleared.
        gsap.to(overlay, { scale: 1, opacity: self.progress < 0.8 ? 1 : 0, duration: 0.28, ease: "power3.out", overwrite: "auto" });
      }
    },
  });

  // Tour: panels answer the pointer.
  if (fine) {
    const turnX = gsap.quickTo(".depth-wrap", "rotationY", { duration: 0.9, ease: "power3" });
    const turnY = gsap.quickTo(".depth-wrap", "rotationX", { duration: 0.9, ease: "power3" });
    const heroX = gsap.quickTo(".float img", "rotationY", { duration: 0.9, ease: "power3" });
    const heroY = gsap.quickTo(".float img", "rotationX", { duration: 0.9, ease: "power3" });
    const glowX = gsap.quickTo("#glow", "x", { duration: 0.6, ease: "power3" });
    const glowY = gsap.quickTo("#glow", "y", { duration: 0.6, ease: "power3" });
    addEventListener("pointermove", (e) => {
      const x = e.clientX / innerWidth - 0.5, y = e.clientY / innerHeight - 0.5;
      turnX(x * 13); turnY(-y * 10); heroX(x * 26 - 4); heroY(8 - y * 20);
      glowX(e.clientX); glowY(e.clientY);
    }, { passive: true });
    for (const item of all(".primary, .get, .actions button")) {
      item.addEventListener("pointermove", (e) => {
        const box = item.getBoundingClientRect();
        gsap.to(item, { x: (e.clientX - box.left - box.width / 2) * 0.28, y: (e.clientY - box.top - box.height / 2) * 0.4, duration: 0.4 });
      });
      item.addEventListener("pointerleave", () => gsap.to(item, { x: 0, y: 0, duration: 0.9, ease: "elastic.out(1,.4)" }));
    }
    for (const item of [preview, poster]) {
      item.addEventListener("pointermove", (e) => {
        const box = item.getBoundingClientRect();
        gsap.to(item.firstElementChild, { rotationY: ((e.clientX - box.left) / box.width - 0.5) * 16, rotationX: (0.5 - (e.clientY - box.top) / box.height) * 13, scale: 1.025, transformPerspective: 1100, duration: 0.6 });
      });
      item.addEventListener("pointerleave", () => gsap.to(item.firstElementChild, { rotationY: 0, rotationX: 0, scale: 1, duration: 1.1, ease: "expo.out" }));
    }
    // The selected recording plays inside its frame while hovered.
    const live = document.createElement("video");
    Object.assign(live, { muted: true, loop: true, playsInline: true, preload: "none" });
    poster.append(live);
    let source = clips.find((c) => c.id === "form").src;
    poster.addEventListener("clip", (e) => { source = e.detail.src; live.classList.remove("on"); live.pause(); });
    poster.addEventListener("pointerenter", () => {
      if (!live.src.endsWith(source)) live.src = source;
      live.play().then(() => live.classList.add("on")).catch(() => {});
    });
    poster.addEventListener("pointerleave", () => { live.classList.remove("on"); live.pause(); });
  }

  // Shortcut stage
  gsap.timeline({ scrollTrigger: { trigger: "#keys", start: "top 85%", end: "top top", scrub: 0.6 } })
    .from(".keystage", { scale: 0.72, rotationX: 34, opacity: 0, transformPerspective: 1200 })
    .fromTo(silk, { level: 0.2, zoom: 2.1, rise: -0.12 }, { level: 0.62, zoom: 1.35, rise: 0.3, immediateRender: false }, 0);
  ScrollTrigger.create({
    trigger: "#keys",
    start: "top 45%",
    end: "bottom 45%",
    onToggle: ({ isActive }) => {
      if (cycle === -1) return;
      clearInterval(cycle);
      if (isActive) {
        press(0);
        cycle = setInterval(() => showCombo((combo + 1) % combos.length), 4600);
      }
    },
  });
  gsap.fromTo(silk, { level: 0.62, zoom: 1.35, rise: 0.3 }, { level: 0.1, zoom: 1.8, rise: -0.2, immediateRender: false, scrollTrigger: { trigger: "#features", start: "top bottom", end: "top 25%", scrub: 0.6 } });

  // Sections
  for (const section of all("#features, #demos")) {
    const reveal = { trigger: section, start: "top 72%" };
    gsap.from(split(section.querySelector("h2")), { yPercent: 118, rotation: 7, duration: 1.3, stagger: 0.075, ease: "expo.out", scrollTrigger: reveal });
    gsap.from(section.querySelector("small"), { letterSpacing: "0.7em", opacity: 0, duration: 1.4, ease: "expo.out", scrollTrigger: reveal });
    gsap.fromTo(section, { "--rule": 0 }, { "--rule": 1, duration: 1.6, ease: "expo.inOut", scrollTrigger: { trigger: section, start: "top 88%" } });
  }
  gsap.from(".library details", { x: -90, opacity: 0, duration: 1.1, stagger: 0.08, ease: "expo.out", scrollTrigger: { trigger: ".library", start: "top 76%" } });
  gsap.from("#demos > p, #playlist", { y: 60, opacity: 0, duration: 1.1, stagger: 0.09, ease: "expo.out", scrollTrigger: { trigger: "#demos", start: "top 55%" } });
  gsap.fromTo("#preview", { rotationY: wide ? -42 : 0, rotationX: 22, scale: 0.72, opacity: 0, transformPerspective: 1300 }, { rotationY: 0, rotationX: 0, scale: 1, opacity: 1, ease: "power2.out", scrollTrigger: { trigger: ".library", start: "top 92%", end: "top 32%", scrub: 0.7 } });
  gsap.fromTo("#poster", { rotationX: 48, scale: 0.7, y: 120, transformPerspective: 1200 }, { rotationX: 0, scale: 1, y: 0, ease: "power2.out", scrollTrigger: { trigger: ".screen", start: "top 100%", end: "top 35%", scrub: 0.7 } });
  for (const detail of all(".library details")) {
    detail.addEventListener("toggle", () => {
      if (detail.open) gsap.from(detail.querySelector("p"), { height: 0, marginBottom: 0, opacity: 0, y: -14, duration: 0.6, ease: "expo.out", clearProps: "all", onComplete: () => ScrollTrigger.refresh() });
    });
  }

  // Wall: start with one screen filling the view, then pull back.
  gsap.timeline({ scrollTrigger: { trigger: "#wall", start: "top bottom", end: "bottom bottom", scrub: 0.6 } })
    .fromTo(".plane", { rotationX: 52, rotationZ: -24, z: 700, y: 300, opacity: 0 }, { rotationX: 30, rotationZ: -12, z: wide ? -700 : -350, y: -60, opacity: 1, duration: 0.7, ease: "power2.out" }, 0)
    .fromTo(".column:nth-child(odd)", { y: -320 }, { y: 200, duration: 1, ease: "none" }, 0)
    .fromTo(".column:nth-child(even)", { y: 320 }, { y: -200, duration: 1, ease: "none" }, 0)
    .to(".plane", { opacity: 0.16, z: -1500, filter: "blur(5px)", duration: 0.35, ease: "power2.in" }, 0.62)
    .from(split(find(".walltext")), { yPercent: 118, duration: 0.2, stagger: 0.035, ease: "power3.out" }, 0.7);
  gsap.fromTo(silk, { level: 0.1, zoom: 1.8, rise: -0.2 }, { level: 0.85, zoom: 1.05, rise: 0.33, immediateRender: false, scrollTrigger: { trigger: "#install", start: "top 90%", end: "top 20%", scrub: 0.6 } });
  gsap.timeline({ scrollTrigger: { trigger: "#install", start: "top 58%" } })
    .from(".seal .tl", { x: -26, y: -22, opacity: 0, duration: 1.3, ease: "expo.out" }, 0)
    .from(".seal .br", { x: 26, y: 22, opacity: 0, duration: 1.3, ease: "expo.out" }, 0)
    .from(".seal circle", { scale: 0, transformOrigin: "50% 50%", duration: 0.7, ease: "back.out(3)" }, 0.45)
    .from(split(find("#install h2")), { yPercent: 118, duration: 1.2, stagger: 0.07, ease: "expo.out" }, 0.2)
    .from("#install > p, #install .primary", { y: 40, opacity: 0, duration: 1, stagger: 0.1, ease: "expo.out" }, 0.55);

  load(Boolean(requested));
  document.fonts.ready.then(() => ScrollTrigger.refresh());
  addEventListener("load", () => ScrollTrigger.refresh());
}

function load(skip) {
  const root = document.documentElement;
  const intro = gsap.timeline({ paused: true })
    .from("h1 .mask > span", { yPercent: 112, rotation: 9, duration: 1.5, stagger: 0.055, ease: "expo.out" }, 0)
    .from(".intro p, .actions", { y: 44, opacity: 0, duration: 1.2, stagger: 0.1, ease: "expo.out" }, 0.35)
    .from(".float img", { y: 420, z: -700, rotationX: 70, opacity: 0, duration: 1.8, ease: "expo.out" }, 0.25)
    .from("header", { yPercent: -110, duration: 1.1, ease: "expo.out", clearProps: "transform" }, 0.5)
    .from(".scroll", { opacity: 0, duration: 1 }, 1.1);
  if (skip) {
    root.classList.remove("loading");
    find("#loader").remove();
    intro.progress(1);
    return;
  }
  scrollTo(0, 0);
  const files = ["current.webp", "live-form.jpg", ...["overlay", "chat", "conversation", "settings", "hud"].map((name) => shot(name).slice(6))];
  let done = 0;
  const state = { shown: 0 };
  const count = find("#loader b");
  const ready = Promise.all(files.map((file) => new Promise((resolve) => {
    const image = new Image();
    image.onload = image.onerror = () => {
      done++;
      gsap.to(state, { shown: (done / files.length) * 100, duration: 0.9, ease: "power2.out", overwrite: true, onUpdate: () => (count.textContent = Math.round(state.shown)) });
      resolve();
    };
    image.src = "media/" + file;
  })));
  const wait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
  gsap.from("#loader path", { strokeDashoffset: 60, duration: 1.1, ease: "expo.inOut" });
  gsap.from("#loader circle", { scale: 0, transformOrigin: "50% 50%", duration: 0.6, delay: 0.55, ease: "back.out(3)" });
  silk.zoom = 2.6;
  silk.level = 0;
  // A slow connection never holds the page for more than five seconds.
  Promise.race([Promise.all([ready, wait(1500)]), wait(5000)]).then(() => {
    root.classList.remove("loading");
    gsap.timeline({ onComplete: () => find("#loader").remove() })
      .to("#loader b", { opacity: 0, duration: 0.25 }, 0)
      .to("#loader .tl", { x: -90, y: -70, opacity: 0, duration: 1, ease: "expo.in" }, 0.1)
      .to("#loader .br", { x: 90, y: 70, opacity: 0, duration: 1, ease: "expo.in" }, 0.1)
      .to("#loader circle", { scale: 60, opacity: 0, transformOrigin: "50% 50%", duration: 1, ease: "expo.in" }, 0.15)
      .to("#loader", { opacity: 0, duration: 0.45 }, 0.95)
      .to(silk, { zoom: 1, level: 1, duration: 2.2, ease: "expo.out" }, 0.75)
      .add(() => intro.play(), 0.85);
  });
}
if (animated) start();
}
