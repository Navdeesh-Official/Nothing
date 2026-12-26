// One choice recolors the light and every app screenshot. All screenshots are renders of the real app.
const accents = { White: "#ffffff", Iris: "#c5b7ff", Ocean: "#84cdff", Mint: "#79e1b9", Amber: "#ffcc80", Rose: "#ffa2c1" };
const theme = { accent: "White", light: false };
try {
  const saved = JSON.parse(localStorage.nothingTheme || "{}");
  if (accents[saved.accent]) theme.accent = saved.accent;
  theme.light = saved.light === true;
} catch { /* Keep the default theme. */ }

function shot(name, flip = false) {
  return "media/app/" + name + "-" + (theme.light !== flip ? "light-" : "") + theme.accent.toLowerCase() + ".webp";
}
const flipped = (image) => image.dataset.flip !== undefined;
function dress() {
  for (const image of all("img[data-shot]")) image.src = shot(image.dataset.shot, flipped(image));
  for (const button of all(".accents button")) button.ariaPressed = String(button.title === theme.accent);
  find("#mode").ariaPressed = String(theme.light);
  document.documentElement.style.setProperty("--accent", theme.accent === "White" ? "#bcafff" : accents[theme.accent]);
}
let change = 0;
async function setTheme(next, origin) {
  Object.assign(theme, next);
  const turn = ++change;
  try { localStorage.nothingTheme = JSON.stringify(theme); } catch { /* Not saved. */ }
  // Load what is on screen first, so the sweep never uncovers an empty frame.
  const visible = all("img[data-shot]").filter((image) => {
    const box = image.getBoundingClientRect();
    return box.width && box.bottom > 0 && box.top < innerHeight;
  });
  await Promise.race([
    Promise.all(visible.map((image) => {
      const copy = new Image();
      copy.src = shot(image.dataset.shot, flipped(image));
      return copy.decode().catch(() => {});
    })),
    new Promise((resolve) => setTimeout(resolve, 2500)),
  ]);
  if (turn !== change) return;
  if (window.silk?.tint) {
    const [r, g, b] = gsap.utils.splitColor(accents[theme.accent]).map((v) => v / 255);
    gsap.to(silk, { mix: theme.accent === "White" ? 0 : 0.82, duration: animated ? 1.1 : 0 });
    gsap.to(silk.tint, { 0: r, 1: g, 2: b, duration: animated ? 1.1 : 0 });
  }
  if (!animated || !document.startViewTransition || !origin) return dress();
  const box = origin.getBoundingClientRect();
  const x = box.left + box.width / 2, y = box.top + box.height / 2;
  const size = Math.hypot(Math.max(x, innerWidth - x), Math.max(y, innerHeight - y));
  const view = document.startViewTransition(async () => {
    dress();
    await Promise.all(visible.map((image) => image.decode().catch(() => {})));
  });
  view.ready.then(() => document.documentElement.animate(
    { clipPath: ["circle(0 at " + x + "px " + y + "px)", "circle(" + size + "px at " + x + "px " + y + "px)"] },
    { duration: 900, easing: "cubic-bezier(.3,0,.1,1)", pseudoElement: "::view-transition-new(root)" },
  )).catch(() => {});
}
for (const [name, color] of Object.entries(accents)) {
  const button = document.createElement("button");
  button.ariaLabel = name;
  button.title = name;
  button.style.setProperty("--c", color);
  button.onclick = () => setTheme({ accent: name }, button);
  find(".accents").append(button);
}
find("#mode").onclick = () => setTheme({ light: !theme.light }, find("#mode"));
