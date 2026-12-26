// Central catalog of playable demo videos for the instant-play theater.
// Every clip accepts `?play=<id>` URL deep links from the GitHub README so clicking plays immediately.
// All 4 Computer Use clips are genuine, unedited 1x wall-clock recordings running Local Fast mode.
window.NOTHING_DEMOS = {
  hardware: {
    machine: "Victus by HP Gaming Laptop 15-fb0xxx",
    cpu: "AMD Ryzen 5 5600H (6C / 12T, 3.30 GHz base)",
    gpu: "NVIDIA GeForce GTX 1650 (4 GB VRAM) + AMD Radeon Graphics (512 MB)",
    ram: "16 GB DDR4 (15.3 GB usable)",
    storage: "1 TB WD Green SN3000 NVMe SSD",
    display: "1920 × 1080 @ 144 Hz (125% DPI)",
    os: "Windows 11 Home (Build 26300)",
    profile:
      "Local · Fast Mode (Qwen3.8-4B-Distill Q4_K_M + Vocaela-500M visual sidecar)",
  },
  clips: [
    {
      id: "archive",
      title: "v2.3.0 Product Launch Film",
      tag: "46 s · 1080p · Original score",
      speed: "Product overview + 1× cut-in",
      runtime: "0:46",
      src: "media/nothing-launch.mp4",
      poster: "media/launch-poster.jpg",
      hasAudio: true,
      available: true,
      summary:
        "46-second 1080p film featuring the desktop overlay, document chat, editable slides, local image generation, voice, local and cloud settings, and a complete 1× task board run on a GTX 1650.",
    },
    {
      id: "cu-onboarding",
      title: "Multi-Field Web Form Fill (1×)",
      tag: "1× Real-Time · Local Fast",
      speed: "1× unedited speed",
      runtime: "0:22",
      src: "media/cu-onboarding-1x.mp4",
      poster: "media/cu-onboarding-poster.jpg",
      hasAudio: false,
      available: true,
      summary:
        "Fills 6 onboarding fields in Microsoft Edge (name, role, email, team dropdown, priority dropdown, setup notes), clicks Submit request exactly once (Submitted #1), and verifies the green confirmation banner in 22 s including local model load on GTX 1650 4 GB.",
    },
    {
      id: "cu-tasks",
      title: "Task Board Triage & Row Disambiguation (1×)",
      tag: "1× Real-Time · Local Fast",
      speed: "1× unedited speed",
      runtime: "0:13",
      src: "media/cu-tasks-1x.mp4",
      poster: "media/cu-tasks-poster.jpg",
      hasAudio: false,
      available: true,
      summary:
        '100% offline on Qwen3.8-4B-Distill: adds "Ship 1x demo recordings", disambiguates repeated "Mark done" row buttons to mark the exact "Review privacy redaction checks" row Done, and exports the summary (VOC+UIA3 3.7 s, ~10 s to Done).',
    },
    {
      id: "cu-notepad",
      title: "Windows Notepad Release Checklist (1×)",
      tag: "1× Real-Time · Local Fast",
      speed: "1× unedited speed",
      runtime: "0:10",
      src: "media/cu-notepad-1x.mp4",
      poster: "media/cu-notepad-poster.jpg",
      hasAudio: false,
      available: true,
      summary:
        "Types a crisp 3-line Windows release checklist straight into Notepad with zero overlay hijack, zero duplicate fill retries, and zero voice-mic takeover — completed in ~8 s locally on GTX 1650 4 GB.",
    },
    {
      id: "cu-workspace",
      title: "Live Focus Timer & Interactive Checklist (1×)",
      tag: "1× Real-Time · Local Fast",
      speed: "1× unedited speed",
      runtime: "0:12",
      src: "media/cu-workspace-1x.mp4",
      poster: "media/cu-workspace-poster.jpg",
      hasAudio: false,
      available: true,
      summary:
        'Creates a live ticking "Demo Sprint" 5-minute countdown timer and an interactive "Ship v2.3.0" checklist (Build, Test, Deploy) floating cleanly over the desktop in ~8 s (VOC+UIA3 2.2 s) without touching the background Notepad window.',
    },
  ],
};

window.NOTHING_DEMOS.vm = {
  machine: "Windows VM · cloud-hypervisor",
  cpu: "Intel Xeon Platinum 8559C · 8 logical processors",
  gpu: "Virtual display · no dedicated GPU detected",
  ram: "32 GB",
  storage: "Red Hat VirtIO disk",
  display: "IddSampleDriver · 1600 × 1200 · capture at 30 fps",
  os: "Windows Server 2022",
  profile: "Local saved routines · deterministic replay without model planning",
};
window.NOTHING_DEMOS.clips.push(
  {
    id: "launch",
    title: "Nothing for Windows · 1 minute",
    src: "media/studio.mp4",
    poster: "media/studio.jpg",
  },
  ...[
    ["form", "Create a guest pass"],
    ["tasks", "Update a task board"],
    ["note", "Write in Notepad"],
    ["focus", "Start a rehearsal"],
  ].map(([id, title]) => ({
    id,
    title,
    src: "media/live-" + id + ".mp4",
    poster: "media/live-" + id + ".jpg",
  })),
);
